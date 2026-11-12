namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open System.Collections.Generic
open Galatea.Core

/// A session handle derives from the launching Call, so a retry of that Call finds the same handle.
module internal ShellHandle =
    let valid (value: string) =
        value.Length = 72
        && value.StartsWith("session_", StringComparison.Ordinal)
        && (value.Substring(8)
            |> Seq.forall (fun character ->
                character >= '0' && character <= '9' || character >= 'a' && character <= 'f'))

    let derive actionId =
        CallId.toText actionId
        |> Utf8.encode
        |> ContentDigest.compute
        |> ContentDigest.toText
        |> fun digest -> "session_" + digest

/// A started command process. Linux uses the process owner; other platforms use a plain process.
type internal LaunchedCommand =
    { stdin: Stream
      stdout: Stream
      stderr: Stream
      stop: unit -> unit
      exited: unit -> bool
      completion: Task<Result<int, string>>
      release: unit -> unit }

module internal ShellProcess =
    let private linux = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()

    let private startInfo (plan: CommandPlan) =
        let info = ProcessStartInfo()

        if OperatingSystem.IsWindows() then
            info.FileName <- plan.program
        else
            if linux then
                info.FileName <- "/usr/bin/setsid"
                info.ArgumentList.Add "/bin/sh"
            else
                info.FileName <- "/bin/sh"

            info.ArgumentList.Add "-c"
            info.ArgumentList.Add "exec \"$@\" 2>&1"
            info.ArgumentList.Add "galatea-shell"
            info.ArgumentList.Add plan.program

        plan.arguments |> List.iter info.ArgumentList.Add
        info.WorkingDirectory <- plan.hostWorkingDirectory
        info.UseShellExecute <- false
        info.CreateNoWindow <- true
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true
        info

    let launch (plan: CommandPlan) : LaunchedCommand =
        let info = startInfo plan

        if linux then
            let owner = OwnedProcess.start info

            let completion =
                task {
                    try
                        let! code = owner.completion
                        return Ok code
                    // The completion task carries any wait failure as its error value.
                    with failure ->
                        return Error failure.Message
                }

            { stdin = owner.child.StandardInput.BaseStream
              stdout = owner.child.StandardOutput.BaseStream
              stderr = owner.child.StandardError.BaseStream
              stop = owner.stop
              exited = fun () -> completion.IsCompleted
              completion = completion
              release = owner.close }
        else
            let child = new Process(StartInfo = info)

            try
                if not (child.Start()) then
                    invalidOp "shell command did not start"
            with _ ->
                child.Dispose()
                reraise ()

            let completion =
                task {
                    try
                        do! child.WaitForExitAsync()
                        return Ok child.ExitCode
                    // The completion task carries any wait failure as its error value.
                    with failure ->
                        return Error failure.Message
                }

            { stdin = child.StandardInput.BaseStream
              stdout = child.StandardOutput.BaseStream
              stderr = child.StandardError.BaseStream
              stop =
                fun () ->
                    try
                        child.Kill true
                    with
                    | :? InvalidOperationException
                    | :? NotSupportedException -> ()
              exited =
                fun () ->
                    try
                        child.HasExited
                    with :? InvalidOperationException ->
                        false
              completion = completion
              release = child.Dispose }

type internal TerminationRequest =
    { reason: string
      exitedBeforeRequest: bool }

[<RequireQualifiedAccess>]
type internal WaitCondition =
    | Stopped
    | StoppedOrOutputBeyond of captured: int64

/// One running command. A single lock owns its mutable state; the supervisor task is the only writer of the final state.
type internal ShellCommand
    (
        owner: SessionId,
        launchCall: CallId,
        handle: string,
        plan: CommandPlan,
        launched: LaunchedCommand,
        limits: ShellLimits
    ) =
    let gate = obj ()

    let mutable signal =
        TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

    // Unread output occupies data[head .. head + length).
    let mutable data: byte[] = Array.empty
    let mutable head = 0
    let mutable length = 0
    let mutable consumed = 0L
    let mutable reserved = 0L
    let mutable state = ShellCommandState.Running
    let mutable capture = ShellCaptureState.Complete
    let mutable inputClosed = false
    let mutable ownershipComplete = false
    let mutable termination: TerminationRequest option = None
    let mutable blockedPumps = 0
    let mutable cleanupUnconfirmed = false
    let inputCancellation = new CancellationTokenSource()
    let pumpCancellation = new CancellationTokenSource()
    let inputGate = new SemaphoreSlim 1

    let finished =
        TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

    let linux = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()

    let notify () =
        let previous =
            lock gate (fun () ->
                let current = signal
                signal <- TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                current)

        previous.TrySetResult true |> ignore

    let captured () = consumed + int64 length

    let markCaptureLoss reason =
        lock gate (fun () ->
            match capture with
            | ShellCaptureState.Complete -> capture <- ShellCaptureState.Incomplete(captured (), reason)
            | ShellCaptureState.Incomplete _ -> ())

        notify ()

    let closeInput () =
        let first =
            lock gate (fun () ->
                if inputClosed then
                    false
                else
                    inputClosed <- true
                    true)

        if first then
            inputCancellation.Cancel()

            try
                launched.stdin.Dispose()
            // Best-effort disposal of a stream that may already be closed.
            with _ ->
                ()

            notify ()

    // A pipe reader holds its reservation while its read waits. On Linux the process owner keeps the
    // stderr pipe open while the command writes nothing to it, so a reader may hold at most half the
    // buffer and the other pipe always keeps room to make progress.
    let share = max 1L (limits.bufferedOutputBytes / 2L)

    let reserve (maximum: int) =
        lock gate (fun () ->
            let available = limits.bufferedOutputBytes - int64 length - reserved
            let granted = int (min (min (int64 maximum) share) (max 0L available))
            reserved <- reserved + int64 granted
            granted)

    let release (held: int) =
        lock gate (fun () -> reserved <- reserved - int64 held)

    let append (buffer: byte[]) (count: int) =
        lock gate (fun () ->
            if count > 0 then
                if head + length + count > data.Length then
                    if length + count <= data.Length then
                        Buffer.BlockCopy(data, head, data, 0, length)
                    else
                        let cap = int (min limits.bufferedOutputBytes (int64 Array.MaxLength))

                        let next =
                            Array.zeroCreate<byte> (max (length + count) (min (max 8192 (data.Length * 2)) cap))

                        Buffer.BlockCopy(data, head, next, 0, length)
                        data <- next

                    head <- 0

                Buffer.BlockCopy(buffer, 0, data, head + length, count)
                length <- length + count)

        notify ()

    /// Reads one pipe into the shared buffer. Returns true when termination stopped it at the buffer limit.
    let pump (stream: Stream) =
        task {
            let buffer = Array.zeroCreate<byte> 8192
            let mutable reading = true
            let mutable stoppedForTermination = false
            let mutable reservation = 0

            try
                try
                    while reading do
                        while reading && reservation = 0 do
                            let wake = lock gate (fun () -> signal.Task)
                            reservation <- reserve buffer.Length

                            if reservation = 0 then
                                if lock gate (fun () -> termination.IsSome) then
                                    stoppedForTermination <- true
                                    reading <- false
                                else
                                    lock gate (fun () -> blockedPumps <- blockedPumps + 1)

                                    try
                                        let! _ = wake.WaitAsync pumpCancellation.Token
                                        ()
                                    finally
                                        lock gate (fun () -> blockedPumps <- blockedPumps - 1)

                        if reading then
                            let held = reservation
                            let! count = stream.ReadAsync(buffer.AsMemory(0, held), pumpCancellation.Token)
                            release held
                            reservation <- 0
                            append buffer count

                            if count = 0 then
                                reading <- false
                // Capture boundary: an unexpected pump failure is recorded as capture loss for the observation.
                with failure when
                    not (
                        pumpCancellation.IsCancellationRequested
                        || lock gate (fun () -> termination.IsSome)
                    ) ->
                    markCaptureLoss ("output capture failed: " + failure.Message)
            finally
                if reservation > 0 then
                    release reservation

            return stoppedForTermination
        }

    let disposeStreams () =
        for stream in [ launched.stdout; launched.stderr ] do
            try
                stream.Dispose()
            // Best-effort disposal of a stream that may already be closed.
            with _ ->
                ()

    let abandonPumps () =
        pumpCancellation.Cancel()
        disposeStreams ()

    let finish next complete =
        closeInput ()

        lock gate (fun () ->
            state <- next
            ownershipComplete <- complete

            if length = 0 then
                data <- Array.empty
                head <- 0)

        notify ()
        finished.TrySetResult true |> ignore

    let awaitPumps (pumps: Task<bool[]>) =
        task {
            if linux then
                // The process owner ends every descendant, so the pipes reach end of file.
                let! _ = pumps
                ()
            else
                // Without descendant containment, a background process can keep the pipes open.
                let exitedAt = Stopwatch.StartNew()
                let mutable draining = true

                while draining do
                    if pumps.IsCompleted then
                        draining <- false
                    elif
                        exitedAt.Elapsed > TimeSpan.FromSeconds 2.
                        && lock gate (fun () -> blockedPumps = 0)
                    then
                        abandonPumps ()
                        markCaptureLoss "output pipe stayed open after the command exited"
                        draining <- false
                    else
                        let! _ = Task.WhenAny(pumps, Task.Delay 50)
                        ()
        }

    let supervise (pumps: Task<bool[]>) =
        task {
            try
                let! result = launched.completion

                match result with
                | Error message ->
                    lock gate (fun () -> cleanupUnconfirmed <- true)

                    if not pumps.IsCompleted then
                        markCaptureLoss "output capture stopped before the pipes closed"

                    abandonPumps ()
                    finish (ShellCommandState.Lost message) false
                | Ok code ->
                    do! awaitPumps pumps

                    if pumps.IsCompletedSuccessfully && Array.exists id pumps.Result then
                        markCaptureLoss "termination stopped output capture at the unread buffer limit"

                    disposeStreams ()
                    let request = lock gate (fun () -> termination)
                    let natural = request |> Option.forall _.exitedBeforeRequest
                    let complete = natural || plan.terminationIsConclusive

                    if not complete then
                        let reason =
                            request |> Option.map _.reason |> Option.defaultValue "termination requested"

                        finish
                            (ShellCommandState.Lost("sandbox command termination could not be confirmed: " + reason))
                            false
                    elif natural then
                        finish (ShellCommandState.Exited code) true
                    else
                        finish (ShellCommandState.Terminated(Some code)) true
            // Supervision boundary: any failure marks the command Lost instead of crashing the backend.
            with failure ->
                abandonPumps ()
                lock gate (fun () -> cleanupUnconfirmed <- true)
                finish (ShellCommandState.Lost("shell supervision failed: " + failure.Message)) false

            try
                launched.release ()
            // Best-effort cleanup: the command has already ended.
            with _ ->
                ()
        }

    member _.Owner = owner
    member _.LaunchCall = launchCall
    member _.Handle = handle
    member _.Finished: Task = finished.Task

    member _.Captured = lock gate captured

    member _.OwnershipComplete = lock gate (fun () -> ownershipComplete)
    member _.CleanupUnconfirmed = lock gate (fun () -> cleanupUnconfirmed)

    member _.StateReason =
        lock gate (fun () ->
            match state with
            | ShellCommandState.Lost reason -> reason
            | _ -> "command termination is unknown")

    /// True while the command runs and nobody has asked it to stop.
    member _.CanRecheck =
        lock gate (fun () -> state = ShellCommandState.Running && termination.IsNone)

    member _.IsRunning = lock gate (fun () -> state = ShellCommandState.Running)

    member _.Run() =
        let pumps = Task.WhenAll [| pump launched.stdout; pump launched.stderr |]

        (supervise pumps)
            .ContinueWith((fun (work: Task) -> work.Exception |> ignore), TaskContinuationOptions.OnlyOnFaulted)
        |> ignore

    member _.RequestTermination(reason: string) =
        let request =
            lock gate (fun () ->
                if termination.IsSome || state <> ShellCommandState.Running then
                    None
                else
                    let request =
                        { reason = reason
                          exitedBeforeRequest = launched.exited () }

                    termination <- Some request
                    Some request)

        match request with
        | None -> ()
        | Some request ->
            try
                closeInput ()
            // Best-effort cleanup: the command is already being stopped.
            with _ ->
                ()

            if not request.exitedBeforeRequest then
                try
                    launched.stop ()
                // Best-effort cleanup: the command is already being stopped.
                with _ ->
                    ()

            notify ()

    member _.WaitUntil(condition: WaitCondition, waitMs: int, cancellation: CancellationToken) =
        task {
            let elapsed = Stopwatch.StartNew()
            let mutable waiting = true

            while waiting do
                cancellation.ThrowIfCancellationRequested()

                let wake, satisfied =
                    lock gate (fun () ->
                        signal.Task,
                        state <> ShellCommandState.Running
                        || (match condition with
                            | WaitCondition.Stopped -> false
                            | WaitCondition.StoppedOrOutputBeyond before -> captured () > before))

                let remaining = waitMs - int elapsed.ElapsedMilliseconds

                if satisfied || remaining <= 0 then
                    waiting <- false
                else
                    try
                        let! _ = wake.WaitAsync(TimeSpan.FromMilliseconds(float remaining), cancellation)
                        ()
                    with :? TimeoutException ->
                        ()
        }

    member _.WriteInput(input: byte[] option, eof: bool, cancellation: CancellationToken) =
        task {
            let closed () =
                lock gate (fun () -> inputClosed || state <> ShellCommandState.Running)

            if closed () then
                return Error(CommandFailure.Refused "shell session input is closed")
            else
                do! inputGate.WaitAsync cancellation

                try
                    if closed () then
                        return Error(CommandFailure.Refused "shell session input is closed")
                    else
                        try
                            match input with
                            | Some bytes ->
                                use linked =
                                    CancellationTokenSource.CreateLinkedTokenSource(
                                        inputCancellation.Token,
                                        cancellation
                                    )

                                do! launched.stdin.WriteAsync(bytes.AsMemory(), linked.Token)
                                do! launched.stdin.FlushAsync linked.Token
                            | None -> ()

                            if eof then
                                closeInput ()

                            return Ok()
                        with
                        | :? IOException
                        | :? ObjectDisposedException
                        | :? NotSupportedException
                        | :? OperationCanceledException as failure ->
                            cancellation.ThrowIfCancellationRequested()

                            return
                                Error(CommandFailure.Indeterminate("session input may be partial: " + failure.Message))
                finally
                    inputGate.Release() |> ignore
        }

    /// Return the next unread slice and mark it consumed.
    member _.Observe() : ShellSnapshot =
        let snapshot =
            lock gate (fun () ->
                let start = consumed
                let count = int (min (int64 length) (int64 limits.observationBytes))
                let output = Array.sub data head count
                head <- head + count
                length <- length - count
                consumed <- start + int64 count

                if length = 0 then
                    head <- 0

                    // A finished command reads no more output; free its buffer.
                    if state <> ShellCommandState.Running then
                        data <- Array.empty

                { session = handle
                  commandState = state
                  captureState = capture
                  inputClosed = inputClosed
                  outputStart = start
                  outputEnd = consumed
                  output = output
                  moreOutput = length > 0
                  ownershipComplete = ownershipComplete })

        // Consumption frees buffer space for blocked pipe readers.
        notify ()
        snapshot

/// Host-owned command sessions for one target. Commands end with this object; nothing is stored.
type internal ShellCommands
    (
        planCommand: string -> string -> Result<CommandPlan, string>,
        limits: ShellLimits,
        ownerStopped: CallId -> Result<bool, string>
    ) =
    let gate = obj ()
    let commands = Dictionary<string, ShellCommand>()
    let mutable closed = false
    let mutable loop: Task option = None
    let loopCancellation = new CancellationTokenSource()

    let signals =
        Channel.CreateBounded<unit>(BoundedChannelOptions(1, FullMode = BoundedChannelFullMode.DropWrite))

    let ownerStopReason call =
        match ownerStopped call with
        | Ok false -> None
        | Ok true -> Some "owning Session has ended or its launch was cancelled"
        | Error reason -> Some("cannot verify the owning Session: " + reason)

    let recheck () =
        let running =
            lock gate (fun () -> commands.Values |> Seq.filter _.CanRecheck |> List.ofSeq)

        for command in running do
            ownerStopReason command.LaunchCall |> Option.iter command.RequestTermination

    let runLoop (token: CancellationToken) =
        task {
            try
                let mutable waiting = true

                while waiting do
                    let! ready = signals.Reader.WaitToReadAsync token

                    if ready then
                        signals.Reader.TryRead() |> ignore
                        recheck ()
                    else
                        waiting <- false
            with :? OperationCanceledException ->
                ()
        }

    let ensureLoop () =
        if loop.IsNone then
            let token = loopCancellation.Token
            loop <- Some(Task.Run(fun () -> runLoop token :> Task))

    let signalRecheck () = signals.Writer.TryWrite(()) |> ignore

    let find (session: string) =
        if not (ShellHandle.valid session) then
            Error(CommandFailure.Refused "invalid shell session identity")
        else
            lock gate (fun () ->
                if closed then
                    Error(CommandFailure.Refused "shell backend is closed")
                else
                    match commands.TryGetValue session with
                    | true, command -> Ok command
                    | false, _ -> Error(CommandFailure.Refused "shell session does not exist"))

    let admit (owner: SessionId) (actionId: CallId) (handle: string) workingDirectory command =
        lock gate (fun () ->
            if closed then
                Error(CommandFailure.Refused "shell backend is closed")
            elif commands.ContainsKey handle then
                Error(CommandFailure.Indeterminate "the stable shell session already exists")
            elif commands.Values |> Seq.filter _.IsRunning |> Seq.length >= limits.sessions then
                Error(CommandFailure.Refused "shell session limit reached")
            else
                match planCommand workingDirectory command with
                | Error failure -> Error(CommandFailure.Refused failure)
                | Ok plan ->
                    try
                        let launched = ShellProcess.launch plan
                        let started = ShellCommand(owner, actionId, handle, plan, launched, limits)
                        commands[handle] <- started
                        started.Run()
                        ensureLoop ()
                        Ok started
                    // Launching an external program can fail in many ways; the cause is returned as evidence.
                    with failure ->
                        Error(CommandFailure.Indeterminate("shell launch failed: " + failure.Message)))

    let waitBound waitMs =
        if waitMs < 0 || waitMs > limits.waitMilliseconds then
            Some(CommandFailure.Refused "shell wait exceeds the configured bound")
        else
            None

    /// Ask the loop to recheck owners. Safe to call inside the Store lock.
    member _.Signal() = signalRecheck ()

    member _.LaunchCall(session: string) =
        if not (ShellHandle.valid session) then
            None
        else
            lock gate (fun () ->
                match commands.TryGetValue session with
                | true, command -> Some command.LaunchCall
                | false, _ -> None)

    member _.Start
        (
            owner: SessionId,
            actionId: CallId,
            workingDirectory: string,
            command: string,
            waitMs: int,
            cancellation: CancellationToken
        ) : Task<Result<ShellSnapshot, CommandFailure>> =
        task {
            cancellation.ThrowIfCancellationRequested()

            if lock gate (fun () -> closed) then
                return Error(CommandFailure.Refused "shell backend is closed")
            elif int64 (Utf8.byteCount command) > limits.commandBytes then
                return Error(CommandFailure.Refused "shell command exceeds the configured bound")
            else
                match waitBound waitMs with
                | Some failure -> return Error failure
                | None ->
                    match ownerStopped actionId with
                    | Ok true ->
                        return Error(CommandFailure.Refused "the owning Session has ended or its launch was cancelled")
                    | Error reason ->
                        return Error(CommandFailure.Refused("cannot verify the owning Session: " + reason))
                    | Ok false ->
                        match admit owner actionId (ShellHandle.derive actionId) workingDirectory command with
                        | Error failure -> return Error failure
                        | Ok started ->
                            // A cancellation committed before registration raised its signal too early.
                            signalRecheck ()
                            do! started.WaitUntil(WaitCondition.Stopped, waitMs, cancellation)
                            return Ok(started.Observe())
        }

    member _.Interact
        (session: string, input: byte[] option, eof: bool, waitMs: int, cancellation: CancellationToken)
        : Task<Result<ShellSnapshot, CommandFailure>> =
        task {
            match find session, waitBound waitMs with
            | Error failure, _
            | _, Some failure -> return Error failure
            | Ok started, None ->
                if input |> Option.exists (fun value -> value.LongLength > limits.inputBytes) then
                    return Error(CommandFailure.Refused "shell input exceeds the configured bound")
                else
                    let before = started.Captured

                    let! applied =
                        if input.IsSome || eof then
                            started.WriteInput(input, eof, cancellation)
                        else
                            Task.FromResult(Ok())

                    match applied with
                    | Error failure -> return Error failure
                    | Ok() ->
                        do! started.WaitUntil(WaitCondition.StoppedOrOutputBeyond before, waitMs, cancellation)
                        return Ok(started.Observe())
        }

    member _.Terminate
        (session: string, waitMs: int, cancellation: CancellationToken)
        : Task<Result<ShellSnapshot, CommandFailure>> =
        task {
            match find session, waitBound waitMs with
            | Error failure, _
            | _, Some failure -> return Error failure
            | Ok started, None ->
                started.RequestTermination "termination requested"
                do! started.WaitUntil(WaitCondition.Stopped, waitMs, cancellation)
                let snapshot = started.Observe()

                if snapshot.ownershipComplete then
                    return Ok snapshot
                else
                    return Error(CommandFailure.Indeterminate "sandbox command termination could not be confirmed")
        }

    /// Terminate the commands one Session launched and confirm that each one ended.
    member _.CloseOwner(owner: SessionId, cancellation: CancellationToken) : Task<Result<unit, string>> =
        task {
            cancellation.ThrowIfCancellationRequested()

            let targets =
                lock gate (fun () -> commands.Values |> Seq.filter (fun value -> value.Owner = owner) |> List.ofSeq)

            for target in targets do
                target.RequestTermination "owning child Session is closing"

            let joined = Task.WhenAll(targets |> List.map _.Finished)

            try
                do! joined.WaitAsync(ResourceCleanup.timeout, cancellation)
            with
            | :? TimeoutException
            | :? OperationCanceledException -> ()

            let failures =
                targets
                |> List.choose (fun target ->
                    if not target.Finished.IsCompleted then
                        Some(target.Handle + ": cleanup wait ended; command state is unknown")
                    elif not target.OwnershipComplete then
                        Some(target.Handle + ": " + target.StateReason)
                    else
                        None)

            return
                if failures.IsEmpty then
                    Ok()
                else
                    let shown =
                        failures |> List.truncate 32 |> List.map (UnicodeText.prefixUtf8Bytes 1024L)

                    let extra =
                        if failures.Length > 32 then
                            [ "Additional unresolved shell handles are omitted." ]
                        else
                            []

                    Error(String.concat "\n" (shown @ extra))
        }

    /// End every command. Raises when a local process could not be confirmed stopped.
    member _.Close() =
        let targets =
            lock gate (fun () ->
                closed <- true
                List.ofSeq commands.Values)

        loopCancellation.Cancel()

        for target in targets do
            target.RequestTermination "backend is closing"

        let joined = Task.WhenAll(targets |> List.map _.Finished)

        try
            joined.WaitAsync(ResourceCleanup.timeout).GetAwaiter().GetResult()
        with :? TimeoutException ->
            ()

        let failures =
            targets
            |> List.choose (fun target ->
                if not target.Finished.IsCompleted then
                    Some(target.Handle + ": termination was not confirmed within the wait limit")
                elif target.CleanupUnconfirmed then
                    Some(target.Handle + ": " + target.StateReason)
                else
                    None)

        if not failures.IsEmpty then
            invalidOp (String.concat "\n" failures)
