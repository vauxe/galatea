namespace Galatea.App

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

// `run` executes UNCONFINED: the program has this process's full privileges. The owner opts into that authority explicitly.
module Exec =

    // Resolve which shell `run` executes a command line with. `run`'s contract is "interpret a shell command"
    // (pipes, &&, redirection, globs), so it needs a shell — but WHICH one is the owner's environment, not a
    // derived constant. An explicit config value wins; otherwise the platform default: the user's $SHELL (else bash,
    // found on PATH) with -lc on Unix; COMSPEC (else cmd.exe) with /c on Windows. Idempotent on an already-resolved
    // (non-empty) shell. The command strings the model writes are POSIX/bash-shaped, so a non-POSIX $SHELL (e.g. fish)
    // or Windows cmd has different semantics — the owner overrides `shell`/`shellArgs` on the tool access entry when
    // their host needs it.
    let resolveShell (shell: string) (shellArgs: string list) : string * string list =
        let isWindows = RuntimeInformation.IsOSPlatform OSPlatform.Windows

        let envOr name dflt =
            match Environment.GetEnvironmentVariable name with
            | null
            | "" -> dflt
            | v -> v

        let prog =
            if shell <> "" then shell
            elif isWindows then envOr "COMSPEC" "cmd.exe"
            else envOr "SHELL" "bash"

        let argv =
            if not (List.isEmpty shellArgs) then shellArgs
            elif isWindows then [ "/c" ]
            else [ "-lc" ]

        prog, argv

    let internal processStartInfo (program: string) (argv: string list) (cwd: string) =
        let utf8 = UTF8Encoding(false, true)

        let startInfo =
            ProcessStartInfo(
                program,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            )

        startInfo.StandardInputEncoding <- utf8

        if cwd <> "" then
            startInfo.WorkingDirectory <- cwd

        for argument in argv do
            startInfo.ArgumentList.Add argument

        startInfo

// A pipe command owns one explicit shell command and its redirected standard streams. It is an App-local resource,
// not semantic history or durable instance state. `run` waits adaptively and yields this same resource when the command
// has not finished; `run_session` then performs pipe I/O or closes it. Disposing the Host closes all owned commands.
// Pipes deliberately provide no terminal, job-control, window-size, or signal-character semantics.
module ProcessSessions =

    [<Literal>]
    let runToolName = "run"

    [<Literal>]
    let sessionToolName = "run_session"

    [<Literal>]
    let private maxBufferedUtf8Bytes = 65536

    [<Literal>]
    let private maxRetainedCompletions = 128

    [<Literal>]
    let private maxWaitMs = 30000

    [<Literal>]
    let private defaultRunWaitMs = 10000

    [<Literal>]
    let private defaultSessionWaitMs = 1000

    type RunArgs =
        { command: string
          cwd: string
          waitMs: int }

    type Snapshot =
        { session: string option
          output: string
          exitCode: int option
          droppedUtf8Bytes: int64
          error: string option }

    let render (snapshot: Snapshot) =
        let exitCode =
            match snapshot.exitCode with
            | Some code -> Nullable code
            | None -> Nullable()

        JsonSerializer.Serialize
            {| session = Option.defaultValue null snapshot.session
               output = snapshot.output
               exitCode = exitCode
               droppedUtf8Bytes = snapshot.droppedUtf8Bytes
               error = Option.defaultValue null snapshot.error |}

    let private signal () =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let private stdinClosed id =
        { code = "stdin_closed"
          detail = sprintf "stdin for process session %s is closed" id }

    // Retain the newest complete Unicode scalars whose strict UTF-8 representation fits the byte boundary. A whole
    // scalar may leave one byte unused.
    let private trimToBudget (buffer: StringBuilder) : int =
        let text = buffer.ToString()
        let total = Utf8.byteCount text

        if total <= maxBufferedUtf8Bytes then
            0
        else
            let mutable charOffset = 0
            let mutable removedBytes = 0

            while total - removedBytes > maxBufferedUtf8Bytes do
                let scalar = Rune.GetRuneAt(text, charOffset)
                charOffset <- charOffset + scalar.Utf16SequenceLength
                removedBytes <- removedBytes + scalar.Utf8SequenceLength

            buffer.Remove(0, charOffset) |> ignore
            removedBytes

    type private CommandSession(id: string, proc: Process, writeTimeout: TimeSpan, onCompleted: Snapshot -> unit) =
        let gate = obj ()
        let stopGate = obj ()
        let finishGate = obj ()
        let operations = new SemaphoreSlim(1, 1)
        let stopSignal = new CancellationTokenSource()
        let registered = signal ()
        let buffer = StringBuilder()
        let input = proc.StandardInput
        let pipeUtf8 = UTF8Encoding(false, true)

        // Process.StandardOutput/Error enable BOM detection even when an encoding is configured. Decode their raw
        // streams explicitly so a UTF-16 BOM is invalid data, not an implicit alternate wire encoding.
        let output =
            new StreamReader(proc.StandardOutput.BaseStream, pipeUtf8, false, 4096, false)

        let error =
            new StreamReader(proc.StandardError.BaseStream, pipeUtf8, false, 4096, false)

        let mutable exitCode: int option = None
        let mutable droppedUtf8Bytes = 0L
        let mutable captureError: string option = None
        let mutable stopping = false
        let mutable readersClosing = false
        let mutable inputClosed = false
        let mutable changed = signal ()
        let mutable stopTask: Task<Snapshot> option = None
        let mutable finishTask: Task<Snapshot> option = None
        let mutable resourcesDisposed = 0

        let notifyLocked () =
            let previous = changed
            changed <- signal ()
            previous.TrySetResult() |> ignore

        let append (text: string) =
            if text <> "" then
                lock gate (fun () ->
                    let wasEmpty = buffer.Length = 0
                    buffer.Append text |> ignore
                    droppedUtf8Bytes <- droppedUtf8Bytes + int64 (trimToBudget buffer)

                    if wasEmpty then
                        notifyLocked ())

        let recordError message =
            lock gate (fun () ->
                if captureError.IsNone then
                    captureError <- Some message
                    notifyLocked ())

        let closeReaders () =
            lock gate (fun () -> readersClosing <- true)

            try
                output.Dispose()
            with _ ->
                ()

            try
                error.Dispose()
            with _ ->
                ()

        let closeInput () =
            let shouldClose =
                lock gate (fun () ->
                    if inputClosed then
                        false
                    else
                        inputClosed <- true
                        true)

            if shouldClose then
                input.Dispose()

        let takeSnapshotLocked session code =
            let unread = buffer.ToString()
            buffer.Clear() |> ignore
            let dropped = droppedUtf8Bytes
            droppedUtf8Bytes <- 0L
            let observedError = captureError
            captureError <- None

            { session = session
              output = unread
              exitCode = code
              droppedUtf8Bytes = dropped
              error = observedError }

        let takeSnapshot () =
            lock gate (fun () ->
                match exitCode with
                | Some code -> takeSnapshotLocked None (Some code)
                | None -> takeSnapshotLocked (Some id) None)

        let takeTerminalSnapshot code =
            lock gate (fun () -> takeSnapshotLocked None (Some code))

        let markCompleted code =
            lock gate (fun () ->
                if exitCode.IsNone then
                    exitCode <- Some code
                    notifyLocked ())

        let pump (reader: StreamReader) =
            task {
                let chars = Array.zeroCreate<char> 4096
                let mutable reading = true

                try
                    while reading do
                        let! count = reader.ReadAsync(chars.AsMemory())

                        if count = 0 then
                            reading <- false
                        else
                            append (String(chars, 0, count))
                with
                | :? ObjectDisposedException when lock gate (fun () -> stopping || readersClosing) -> ()
                | :? IOException when lock gate (fun () -> stopping || readersClosing) -> ()
                | :? OperationCanceledException when lock gate (fun () -> stopping || readersClosing) -> ()
                | ex -> recordError ex.Message
            }

        let outputPump = pump output
        let errorPump = pump error
        let pumps = Task.WhenAll([| outputPump :> Task; errorPump :> Task |])

        let drainPipes () =
            task {
                try
                    do! pumps.WaitAsync(TimeSpan.FromSeconds 1.0)
                with :? TimeoutException ->
                    // A detached descendant can outlive the shell while retaining inherited writers. Stop observing
                    // those pipes after a fixed grace so one command cannot make the adapter wait forever.
                    if not (lock gate (fun () -> stopping)) then
                        recordError "output pipes did not reach EOF after the command exited; output may be truncated"

                    closeReaders ()
                    do! pumps.WaitAsync(TimeSpan.FromSeconds 1.0)
            }

        let disposeLiveResources () =
            if Interlocked.Exchange(&resourcesDisposed, 1) = 0 then
                try
                    closeInput ()
                with _ ->
                    ()

                closeReaders ()
                proc.Dispose()

        let finish code =
            lock finishGate (fun () ->
                match finishTask with
                | Some existing -> existing
                | None ->
                    let started =
                        task {
                            lock gate (fun () -> stopping <- true)
                            stopSignal.Cancel()
                            do! operations.WaitAsync()

                            try
                                try
                                    closeInput ()
                                with _ ->
                                    ()

                                let terminal = takeTerminalSnapshot code
                                disposeLiveResources ()
                                onCompleted terminal
                                markCompleted code
                                return terminal
                            finally
                                operations.Release() |> ignore
                        }

                    finishTask <- Some started
                    started)

        let completion =
            task {
                do! registered.Task

                try
                    do! proc.WaitForExitAsync()
                    let code = proc.ExitCode
                    do! drainPipes ()
                    return! finish code
                with ex ->
                    // A watcher failure is not exit proof. Retain the resource so close/reconciliation can retry.
                    recordError ex.Message
                    return raise ex
            }

        let waitForOutput waitMs =
            task {
                let pending =
                    lock gate (fun () ->
                        if buffer.Length > 0 || captureError.IsSome || exitCode.IsSome || waitMs = 0 then
                            None
                        else
                            Some changed.Task)

                match pending with
                | Some pending ->
                    try
                        do! pending.WaitAsync(TimeSpan.FromMilliseconds(float waitMs))
                    with :? TimeoutException ->
                        ()
                | None -> ()

                return takeSnapshot ()
            }

        let stopCore () =
            task {
                lock gate (fun () -> stopping <- true)
                stopSignal.Cancel()
                let elapsed = Stopwatch.StartNew()
                let budget = TimeSpan.FromSeconds 5.0

                let remaining () =
                    let value = budget - elapsed.Elapsed

                    if value <= TimeSpan.Zero then
                        raise (TimeoutException("process session did not close within 5 seconds"))

                    value

                let! entered = operations.WaitAsync(remaining ())

                if not entered then
                    raise (TimeoutException("process session I/O did not stop within 5 seconds"))

                match lock finishGate (fun () -> finishTask) with
                | Some finishing ->
                    operations.Release() |> ignore
                    return! finishing.WaitAsync(remaining ())
                | None ->
                    try
                        try
                            closeInput ()
                        with _ ->
                            ()

                        try
                            if not proc.HasExited then
                                proc.Kill true
                        with :? InvalidOperationException when proc.HasExited ->
                            ()
                    finally
                        operations.Release() |> ignore

                    try
                        return! completion.WaitAsync(remaining ())
                    with _ ->
                        // If the natural watcher itself failed, close still gets one bounded chance to prove exit and
                        // publish the same one-shot terminal observation. It never starts a second command.
                        do! proc.WaitForExitAsync().WaitAsync(remaining ())
                        let code = proc.ExitCode
                        do! (drainPipes ()).WaitAsync(remaining ())
                        return! (finish code).WaitAsync(remaining ())
            }

        member _.WaitForCompletionAsync(waitMs: int) =
            task {
                let mutable terminal = None

                if waitMs > 0 then
                    try
                        let! snapshot = completion.WaitAsync(TimeSpan.FromMilliseconds(float waitMs))
                        terminal <- Some snapshot
                    with
                    | :? TimeoutException -> ()
                    | _ -> ()

                return terminal |> Option.defaultWith takeSnapshot
            }

        member _.Activate() = registered.TrySetResult() |> ignore

        member _.ExchangeAsync(value: string option, eof: bool, waitMs: int) : Task<Result<Snapshot, ToolRefusal>> =
            task {
                do! operations.WaitAsync()
                let mutable refusal: ToolRefusal option = None

                try
                    match value with
                    | Some text ->
                        let writable =
                            lock gate (fun () -> exitCode.IsNone && not stopping && not inputClosed)

                        if not writable then
                            refusal <- Some(stdinClosed id)
                        elif text <> "" then
                            use timeout = new CancellationTokenSource(writeTimeout)

                            use linked =
                                CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stopSignal.Token)

                            do! input.WriteAsync(text.AsMemory(), linked.Token)
                            do! input.FlushAsync linked.Token
                    | None -> ()

                    if refusal.IsNone && eof then
                        closeInput ()
                finally
                    operations.Release() |> ignore

                match refusal with
                | Some reason -> return Error reason
                | None ->
                    let! snapshot = waitForOutput waitMs
                    return Ok snapshot
            }

        member _.StopAsync() =
            lock stopGate (fun () ->
                match stopTask with
                | Some existing when not existing.IsFaulted && not existing.IsCanceled -> existing
                | _ ->
                    let started = stopCore ()
                    stopTask <- Some started
                    started)

        member _.DisposeResources() =
            lock gate (fun () -> stopping <- true)
            stopSignal.Cancel()
            disposeLiveResources ()

    type private SessionState =
        | Live of CommandSession
        | Completed of Snapshot * LinkedListNode<string>

    type private SessionLookup =
        | Missing
        | Busy
        | InputClosed
        | Running of CommandSession
        | Terminal of Snapshot

    let private mergeSnapshots (earlier: Snapshot) (terminal: Snapshot) =
        let combined = StringBuilder(earlier.output.Length + terminal.output.Length)
        combined.Append earlier.output |> ignore
        combined.Append terminal.output |> ignore
        let additionallyDropped = trimToBudget combined

        { terminal with
            output = combined.ToString()
            droppedUtf8Bytes = earlier.droppedUtf8Bytes + terminal.droppedUtf8Bytes + int64 additionallyDropped
            error =
                match earlier.error with
                | Some _ -> earlier.error
                | None -> terminal.error }

    // Runtime's single writer invokes session actions serially; this Host owns lifecycle and one-shot observation,
    // not a second parallel command protocol.
    type Host() =
        let gate = obj ()
        let sessions = Dictionary<string, SessionState>()
        let completionOrder = LinkedList<string>()
        let mutable stopping = false
        let mutable activeSession: string option = None

        let removeCompleted id (node: LinkedListNode<string>) =
            completionOrder.Remove node
            sessions.Remove id |> ignore

        let lookup consumeTerminal id =
            lock gate (fun () ->
                if activeSession.IsSome then
                    Busy
                else
                    match sessions.TryGetValue id with
                    | true, Completed(snapshot, node) ->
                        if consumeTerminal then
                            removeCompleted id node
                            Terminal snapshot
                        else
                            InputClosed
                    | true, Live session ->
                        activeSession <- Some id
                        Running session
                    | false, _ -> Missing)

        let release id =
            lock gate (fun () ->
                if activeSession = Some id then
                    activeSession <- None)

        let rec oldestEvictable (node: LinkedListNode<string>) =
            if isNull node then
                None
            elif activeSession = Some node.Value then
                oldestEvictable node.Next
            else
                Some node

        let publishCompleted id snapshot =
            lock gate (fun () ->
                match sessions.TryGetValue id with
                | true, Live _ ->
                    let node = completionOrder.AddLast id
                    sessions.[id] <- Completed(snapshot, node)

                    if completionOrder.Count > maxRetainedCompletions then
                        match oldestEvictable completionOrder.First with
                        | Some oldest -> removeCompleted oldest.Value oldest
                        | None -> ()
                | _ -> ())

        let missing id =
            Error
                { code = "session_missing"
                  detail = sprintf "no such process session: %s" id }

        let busy () =
            Error
                { code = "session_busy"
                  detail = "process session actions are serialized" }

        let observe id (session: CommandSession) (snapshot: Snapshot) =
            let mutable disposeFallback = false

            let observed =
                lock gate (fun () ->
                    match sessions.TryGetValue id with
                    | true, Completed(terminal, node) ->
                        removeCompleted id node

                        if snapshot.session.IsSome then
                            Ok(mergeSnapshots snapshot terminal)
                        else
                            Ok terminal
                    | true, Live current when obj.ReferenceEquals(current, session) ->
                        if snapshot.session.IsNone then
                            // Normal completion publishes Completed before returning. This fallback only handles an
                            // internal callback failure without retaining a terminal Process indefinitely.
                            sessions.Remove id |> ignore
                            disposeFallback <- true

                        Ok snapshot
                    | _ -> missing id)

            if disposeFallback then
                session.DisposeResources()

            observed

        let remove id (session: CommandSession) =
            let removed =
                lock gate (fun () ->
                    match sessions.TryGetValue id with
                    | true, Live current when obj.ReferenceEquals(current, session) -> sessions.Remove id
                    | true, Completed(_, node) ->
                        removeCompleted id node
                        true
                    | _ -> false)

            if removed then
                session.DisposeResources()

        member _.StartAsync
            (program: string, argv: string list, cwd: string, waitMs: int, writeTimeout: TimeSpan)
            : Task<Result<Snapshot, ToolRefusal>> =
            task {
                let opened =
                    lock gate (fun () ->
                        if stopping then
                            Error
                                { code = "session_unavailable"
                                  detail = "process sessions are shutting down" }
                        elif activeSession.IsSome then
                            busy ()
                        else
                            let proc = new Process(StartInfo = Exec.processStartInfo program argv cwd)
                            let mutable started = false

                            try
                                if not (proc.Start()) then
                                    proc.Dispose()

                                    Error
                                        { code = "launch_failed"
                                          detail = "the command did not start" }
                                else
                                    started <- true
                                    let id = Guid.NewGuid().ToString "N"
                                    let session = CommandSession(id, proc, writeTimeout, publishCompleted id)
                                    sessions.Add(id, Live session)
                                    activeSession <- Some id
                                    // Release the watcher only after ownership is visible, so even an immediate exit
                                    // cannot publish completion before registration.
                                    session.Activate()
                                    Ok(id, session)
                            with ex ->
                                try
                                    if started && not proc.HasExited then
                                        proc.Kill true
                                with _ ->
                                    ()

                                proc.Dispose()

                                if started then
                                    raise ex
                                else
                                    Error
                                        { code = "launch_failed"
                                          detail = ex.Message })

                match opened with
                | Error reason -> return Error reason
                | Ok(id, session) ->
                    try
                        let! snapshot = session.WaitForCompletionAsync waitMs
                        return observe id session snapshot
                    finally
                        release id
            }

        member _.ExchangeAsync(id: string, input: string option, eof: bool, waitMs: int) =
            task {
                let hasInput = input |> Option.exists (fun value -> value <> "")

                match lookup (not hasInput) id with
                | Missing -> return missing id
                | Busy -> return busy ()
                | InputClosed -> return Error(stdinClosed id)
                | Terminal snapshot -> return Ok snapshot
                | Running session ->
                    try
                        let! result = session.ExchangeAsync(input, eof, waitMs)

                        match result with
                        | Error reason -> return Error reason
                        | Ok snapshot -> return observe id session snapshot
                    finally
                        release id
            }

        member _.CloseAsync(id: string) : Task<Result<Snapshot, ToolRefusal>> =
            task {
                match lookup true id with
                | Missing -> return missing id
                | Busy -> return busy ()
                | InputClosed -> return Error(stdinClosed id)
                | Terminal snapshot -> return Ok snapshot
                | Running session ->
                    try
                        let! snapshot = session.StopAsync()
                        return observe id session snapshot
                    finally
                        release id
            }

        member this.ReconcileSessionAsync(id: string) : Task<EffectReconciliation> =
            task {
                try
                    match! this.CloseAsync id with
                    // Session operations cannot outlive their process-local Host. A missing resource can leave the
                    // semantic result unknown, but this invocation cannot dispatch or produce another observation.
                    | Ok _ -> return InvocationStopped
                    | Error reason when reason.code = "session_missing" -> return InvocationStopped
                    | Error reason -> return StillUnknown reason.detail
                with ex ->
                    return StillUnknown ex.Message
            }

        member _.Dispose() =
            let owned =
                lock gate (fun () ->
                    stopping <- true

                    let live =
                        sessions
                        |> Seq.choose (fun entry ->
                            match entry.Value with
                            | Live session -> Some(entry.Key, session)
                            | Completed _ -> None)
                        |> Seq.toArray

                    let completedIds =
                        sessions
                        |> Seq.choose (fun entry ->
                            match entry.Value with
                            | Completed _ -> Some entry.Key
                            | Live _ -> None)
                        |> Seq.toArray

                    for id in completedIds do
                        sessions.Remove id |> ignore

                    completionOrder.Clear()

                    live)

            // Start every stop before waiting for one, so all owned process trees receive termination promptly.
            let stops =
                owned |> Array.map (fun (id, session) -> id, session, session.StopAsync())

            let failures = ResizeArray<exn>()

            for id, session, stop in stops do
                try
                    stop.GetAwaiter().GetResult() |> ignore
                    remove id session
                with ex ->
                    // Retain failed ownership; clearing it would hide a process that may still be running.
                    failures.Add ex

            if failures.Count > 0 then
                raise (AggregateException("one or more process sessions did not close", failures))

        interface IDisposable with
            member this.Dispose() = this.Dispose()

    type private IoArgs =
        { session: string
          input: string option
          eof: bool
          waitMs: int }

    type private SessionRequest =
        | Io of IoArgs
        | Close of string

    let private parseObject invalid (ToolArgs raw) =
        match MachineJson.parseObject "process tool arguments" raw with
        | Error _ -> Error invalid
        | Ok root ->
            root.EnumerateObject()
            |> Seq.map (fun property -> property.Name, property.Value)
            |> Map.ofSeq
            |> Ok

    let private containsOnly (allowed: Set<string>) (values: Map<string, JsonElement>) =
        values |> Map.forall (fun name _ -> Set.contains name allowed)

    let private optionalString (name: string) (values: Map<string, JsonElement>) =
        match Map.tryFind name values with
        | None -> Ok None
        | Some value when value.ValueKind = JsonValueKind.String -> Ok(Some(value.GetString()))
        | Some _ -> Error()

    let private requiredString name values =
        match optionalString name values with
        | Ok(Some value) when not (String.IsNullOrWhiteSpace value) -> Ok value
        | _ -> Error()

    let private optionalWait defaultValue (values: Map<string, JsonElement>) =
        match Map.tryFind "waitMs" values with
        | None -> Ok defaultValue
        | Some value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, waitMs when waitMs >= 0 && waitMs <= maxWaitMs -> Ok waitMs
            | _ -> Error()
        | Some _ -> Error()

    let private optionalBool name (values: Map<string, JsonElement>) =
        match Map.tryFind name values with
        | None -> Ok false
        | Some value when value.ValueKind = JsonValueKind.True -> Ok true
        | Some value when value.ValueKind = JsonValueKind.False -> Ok false
        | Some _ -> Error()

    let private parseRun (baseDirectory: string) args : Result<RunArgs, string> =
        let invalid =
            sprintf "expected exactly {command, cwd?, waitMs?}; waitMs must be 0..%d" maxWaitMs

        match parseObject invalid args with
        | Ok values when containsOnly (set [ "command"; "cwd"; "waitMs" ]) values ->
            match
                requiredString "command" values, optionalString "cwd" values, optionalWait defaultRunWaitMs values
            with
            | Ok command, Ok cwd, Ok waitMs ->
                try
                    let requested = Option.defaultValue "" cwd

                    let workingDirectory =
                        if String.IsNullOrWhiteSpace requested then
                            baseDirectory
                        else
                            Path.GetFullPath(requested, baseDirectory)

                    Ok
                        { command = command
                          cwd = workingDirectory
                          waitMs = waitMs }
                with
                | :? ArgumentException
                | :? NotSupportedException
                | :? PathTooLongException -> Error invalid
            | _ -> Error invalid
        | _ -> Error invalid

    let private parseSession args =
        let invalid =
            "expected action io {action, session, input?, eof?, waitMs?} or close {action, session}"

        match parseObject invalid args with
        | Ok values ->
            match requiredString "action" values with
            | Ok "io" when containsOnly (set [ "action"; "session"; "input"; "eof"; "waitMs" ]) values ->
                match
                    requiredString "session" values,
                    optionalString "input" values,
                    optionalBool "eof" values,
                    optionalWait defaultSessionWaitMs values
                with
                | Ok session, Ok input, Ok eof, Ok waitMs ->
                    Ok(
                        Io
                            { session = session
                              input = input
                              eof = eof
                              waitMs = waitMs }
                    )
                | _ -> Error invalid
            | Ok "close" when values.Count = 2 && Map.containsKey "session" values ->
                match requiredString "session" values with
                | Ok session -> Ok(Close session)
                | Error _ -> Error invalid
            | _ -> Error invalid
        | _ -> Error invalid

    let private outcome (result: Result<Snapshot, ToolRefusal>) =
        match result with
        | Ok snapshot -> ToolOutcome.returned [ Text(render snapshot) ]
        | Error reason -> ToolOutcome.refused reason.code reason.detail

    let private observed handler request (_: EffectAttempt) =
        task {
            let! result = handler request

            // A successful start creates an explicitly owned resource; the invocation itself can no longer dispatch.
            return ProvenStopped result
        }

    let private preflight parser handler args : Result<PreparedEffectInvocation, ToolRefusal> =
        match parser args with
        | Error detail ->
            Error
                { code = "invalid_args"
                  detail = detail }
        | Ok request -> Ok(observed handler request)

    let private reconcileRun baseDirectory (attempt: EffectAttempt) =
        match parseRun baseDirectory attempt.call.args with
        | Error _ -> Task.FromResult InvocationStopped
        | Ok _ -> Task.FromResult(StillUnknown "process sessions are process-local and are not recovered after a crash")

    let private reconcileSession (host: Host) (attempt: EffectAttempt) =
        match parseSession attempt.call.args with
        | Error _ -> Task.FromResult InvocationStopped
        | Ok(Io request) -> host.ReconcileSessionAsync request.session
        | Ok(Close session) -> host.ReconcileSessionAsync session

    let entries
        (host: Host)
        (program: string)
        (argv: string list)
        (baseDirectory: string)
        (writeTimeout: TimeSpan)
        : (string * ToolRegistry.Entry) list =
        let entry name description schema toolPreflight reconciler =
            let definition =
                { tool = ToolName name
                  description = description
                  schema = Some schema }

            name, ToolRegistry.effectfulWith ("external/" + name + ":v1") definition toolPreflight reconciler

        let runHandler (request: RunArgs) =
            task {
                let configuredWait =
                    int (min (float maxWaitMs) (max 0. writeTimeout.TotalMilliseconds))

                let waitMs = min request.waitMs configuredWait

                let! result = host.StartAsync(program, argv @ [ request.command ], request.cwd, waitMs, writeTimeout)

                return outcome result
            }

        let sessionHandler (request: SessionRequest) =
            task {
                match request with
                | Close session ->
                    let! result = host.CloseAsync session
                    return outcome result
                | Io request ->
                    try
                        let! result = host.ExchangeAsync(request.session, request.input, request.eof, request.waitMs)
                        return outcome result
                    with ex ->
                        // Input may have been partly written. Stop the resource before clearing the ordering barrier.
                        let! closed = host.CloseAsync request.session

                        match closed with
                        | Error _ -> return raise ex
                        | Ok _ ->
                            return
                                Uncertain
                                    { stage =
                                        if Option.isSome request.input || request.eof then
                                            Dispatched
                                        else
                                            ResponseReceived
                                      code =
                                        if ex :? OperationCanceledException then
                                            "run_session_io_timeout"
                                        else
                                            "run_session_io_failed"
                                      detail = "process I/O failed and the session was closed: " + ex.Message
                                      evidence = None }
            }

        let runDescription =
            sprintf
                "Run one shell command through redirected UTF-8 pipes (UNCONFINED). cwd defaults to the selected project and relative cwd values resolve against it. Waits up to waitMs (default %d) for completion, capped by owner configuration; otherwise returns a process-local session for run_session. stdin remains open while a session exists. Output is bounded to the newest %d unread UTF-8 bytes without splitting a Unicode scalar, and truncation is explicit. Do not daemonize: only processes that remain observable through the command can be cleaned up."
                defaultRunWaitMs
                maxBufferedUtf8Bytes

        let runSchema =
            sprintf
                """{"type":"object","properties":{"command":{"type":"string","pattern":"\\S","description":"one non-blank shell command"},"cwd":{"type":"string","description":"working directory; defaults to the selected project and relative values resolve against it"},"waitMs":{"type":"integer","minimum":0,"maximum":%d,"description":"maximum time to wait for completion before yielding a session; default %d"}},"required":["command"],"additionalProperties":false}"""
                maxWaitMs
                defaultRunWaitMs

        let sessionDescription =
            sprintf
                "Operate on a process-local pipe session. action=io writes exact input (no newline is added), optionally closes stdin with eof=true, and pulls unread output; omit input to wait or poll for waitMs (default %d). action=close stops and releases the command. Natural completion immediately releases live process resources; up to %d recent bounded final observations remain for one-shot consumption, with the oldest discarded on overflow. Non-empty input after completion is refused without consuming that observation. This is not a terminal: control characters are ordinary input and cross-stream order is not guaranteed."
                defaultSessionWaitMs
                maxRetainedCompletions

        let sessionSchema =
            sprintf
                """{"oneOf":[{"type":"object","properties":{"action":{"const":"io"},"session":{"type":"string","pattern":"\\S"},"input":{"type":"string","description":"exact text to write; no newline is added"},"eof":{"type":"boolean","description":"close stdin after optional input"},"waitMs":{"type":"integer","minimum":0,"maximum":%d,"description":"maximum wait when no output is ready; default %d"}},"required":["action","session"],"additionalProperties":false},{"type":"object","properties":{"action":{"const":"close"},"session":{"type":"string","pattern":"\\S"}},"required":["action","session"],"additionalProperties":false}]}"""
                maxWaitMs
                defaultSessionWaitMs

        [ entry
              runToolName
              runDescription
              runSchema
              (preflight (parseRun baseDirectory) runHandler)
              (reconcileRun baseDirectory)
          entry
              sessionToolName
              sessionDescription
              sessionSchema
              (preflight parseSession sessionHandler)
              (reconcileSession host) ]
