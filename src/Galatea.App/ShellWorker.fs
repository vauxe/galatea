namespace Galatea.App

open System
open System.Diagnostics
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal ShellWorker =

    open ShellWorkerStore
    open ShellWorkerProcess

    let deriveSession = ShellWorkerStore.deriveSession

    let private commandState (state: WorkerState) =
        match state.status, state.exitCode, state.reason with
        | "starting", _, _
        | "running", _, _ -> ShellCommandState.Running
        | "exited", Some code, _ -> ShellCommandState.Exited code
        | "terminated", code, _ -> ShellCommandState.Terminated code
        | "lost", _, Some reason -> ShellCommandState.Lost reason
        | "lost", _, None -> ShellCommandState.Lost "shell worker was lost"
        | _ -> invalidOp "stored shell state is invalid"

    let private captureState (state: WorkerState) =
        match state.firstMissingByte, state.captureReason with
        | None, None -> ShellCaptureState.Complete
        | Some offset, Some reason -> ShellCaptureState.Incomplete(offset, reason)
        | _ -> invalidOp "stored shell capture state is invalid"

    let private readOutputSlice directory startOffset endOffset =
        if endOffset < startOffset || startOffset < 0L || endOffset > int64 Array.MaxLength then
            invalidOp "shell output slice is invalid"

        let length = int (endOffset - startOffset)

        let bytes = Array.zeroCreate<byte> length
        let mutable copiedThrough = startOffset

        for segmentStart, path, segmentLength in outputSegments directory do
            let segmentEnd = segmentStart + segmentLength

            if segmentEnd > copiedThrough && segmentStart < endOffset then
                if segmentStart > copiedThrough then
                    invalidOp "shell output has a missing durable segment"

                let copyStart = max copiedThrough segmentStart
                let copyEnd = min endOffset segmentEnd
                let count = int (copyEnd - copyStart)

                if count > 0 then
                    use stream =
                        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)

                    stream.Position <- copyStart - segmentStart
                    stream.ReadExactly(bytes.AsSpan(int (copyStart - startOffset), count))
                    copiedThrough <- copyEnd

        if copiedThrough <> endOffset then
            invalidOp "shell output is shorter than its durable state"

        bytes

    let private observationFor limits directory actionId (state: WorkerState) =
        let operationId = CallId.toText actionId
        let path = observationPath directory operationId

        let observation =
            if File.Exists path then
                readObservation path
            else
                let startOffset = readConsumed directory

                let endOffset =
                    min state.capturedBytes (startOffset + int64 (ShellWorkerLimits.maximumObservationBytes limits))

                let created =
                    { actionId = actionId
                      startOffset = startOffset
                      endOffset = endOffset }

                observationJson created |> Durable.writeJsonNew path
                created

        if observation.actionId <> actionId then
            invalidOp "shell observation identity changed"

        { sessionValue =
            Path.GetFileName directory
            |> Option.ofObj
            |> Option.defaultWith (fun () -> invalidOp ("shell session path has no file name: " + directory))
          commandStateValue = commandState state
          captureStateValue = captureState state
          inputClosedValue = state.inputClosed
          outputStartValue = observation.startOffset
          outputEndValue = observation.endOffset
          outputValue = readOutputSlice directory observation.startOffset observation.endOffset
          moreOutputValue = observation.endOffset < state.capturedBytes
          ownershipCompleteValue = state.ownershipComplete }

    let private refreshState directory =
        let state = readState directory
        let launchAge = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - state.startedAt

        if state.status = "starting" && state.workerPid = 0 && launchAge < 5000L then
            state
        elif
            (state.status = "starting" || state.status = "running")
            && not (workerAlive state)
        then
            setLost directory "the recorded shell supervisor is unavailable; process state is unknown"
            readState directory
        else
            state

    let private activeSessionCount root maximum =
        if Directory.Exists root then
            Directory.EnumerateDirectories(root, "session_*")
            |> Seq.filter (fun directory ->
                if File.Exists(statePath directory) then
                    let state = refreshState directory
                    state.status = "starting" || state.status = "running"
                else
                    false)
            |> Seq.truncate maximum
            |> Seq.length
        else
            0

    let private waitUntil
        (cancellation: CancellationToken)
        (maximumWait: int)
        (predicate: WorkerState -> bool)
        (directory: string)
        =
        task {
            let elapsed = Stopwatch.StartNew()
            let mutable state = refreshState directory
            let mutable waiting = maximumWait > 0 && not (predicate state)

            while waiting do
                cancellation.ThrowIfCancellationRequested()
                let remaining = maximumWait - int elapsed.ElapsedMilliseconds

                if remaining <= 0 then
                    waiting <- false
                else
                    do! Task.Delay(min 20 remaining, cancellation)
                    state <- refreshState directory
                    waiting <- not (predicate state)

            return state
        }

    let private acquireClientLock (cancellation: CancellationToken) (directory: string) =
        task {
            let elapsed = Stopwatch.StartNew()
            let mutable acquired = None

            while acquired.IsNone && elapsed.Elapsed < TimeSpan.FromSeconds 5.0 do
                cancellation.ThrowIfCancellationRequested()

                try
                    acquired <-
                        Some(
                            new FileStream(
                                clientLockPath directory,
                                FileMode.OpenOrCreate,
                                FileAccess.ReadWrite,
                                FileShare.None
                            )
                        )
                with :? IOException ->
                    do! Task.Delay(20, cancellation)

            return
                acquired
                |> Option.defaultWith (fun () -> raise (TimeoutException "shell session is busy"))
        }

    let reconcileConsumption (store: Store) directory =
        let mutable consumed = readConsumed directory

        let observations =
            Directory.EnumerateFiles(observationDirectory directory, "*.json")
            |> Seq.map readObservation
            |> Seq.sortBy (fun value -> value.startOffset, value.endOffset, CallId.toText value.actionId)
            |> List.ofSeq

        let mutable advancing = true

        while advancing do
            let next =
                observations
                |> List.filter (fun value -> value.startOffset <= consumed && value.endOffset > consumed)
                |> List.choose (fun value ->
                    match store.HasReturnedObservation value.actionId with
                    | Ok true -> Some value.endOffset
                    | Ok false -> None
                    | Error failure -> invalidOp (sprintf "could not reconcile shell output consumption: %A" failure))
                |> List.sortDescending
                |> List.tryHead

            match next with
            | Some endOffset -> consumed <- endOffset
            | None -> advancing <- false

        if consumed <> readConsumed directory then
            consumerJson consumed |> Durable.writeJsonReplacing (consumerPath directory)

    let private existingRequest directory operationId =
        Directory.EnumerateFiles(requestDirectory directory, requestPattern operationId)
        |> Seq.tryHead

    let private enqueue directory operationId operation input eof =
        let ackPath = acknowledgementPath directory operationId

        if File.Exists ackPath || existingRequest directory operationId |> Option.isSome then
            ()
        else
            let sequence = readNextSequence directory

            if sequence = Int64.MaxValue then
                invalidOp "shell request identity is exhausted"

            controlJson (sequence + 1L)
            |> Durable.writeJsonReplacing (controlPath directory)

            let request =
                { sequence = sequence
                  operationId = operationId
                  operation = operation
                  input = input
                  eof = eof }

            let path =
                Path.Combine(
                    requestDirectory directory,
                    sequence.ToString("D20", CultureInfo.InvariantCulture)
                    + "-"
                    + operationId
                    + ".json"
                )

            requestJson request |> Durable.writeJsonNew path

    let private operationState directory operationId =
        let ackPath = acknowledgementPath directory operationId

        if File.Exists ackPath then
            let ack = readAcknowledgement ackPath

            match ack.status with
            | "applied" -> ShellOperationState.Applied
            | "refused" -> ShellOperationState.Refused(ack.reason |> Option.defaultValue "operation refused")
            | "indeterminate" ->
                ShellOperationState.Indeterminate(ack.reason |> Option.defaultValue "operation is indeterminate")
            | _ -> invalidOp "stored shell acknowledgement is invalid"
        elif existingRequest directory operationId |> Option.isSome then
            ShellOperationState.Queued
        else
            ShellOperationState.Absent

    let closeChild (store: Store) root (session: SessionId) (cancellation: CancellationToken) =
        task {
            cancellation.ThrowIfCancellationRequested()
            // Look up retained invocation identities once. Cleanup I/O does not use the host Store afterward.
            let handles =
                store.CallIds session
                |> Failures.require
                |> List.choose (fun call ->
                    let handle = deriveSession call
                    let directory = sessionPath root handle

                    if File.Exists(launchPath directory) then
                        Some(call, handle, directory)
                    else
                        None)

            use stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            stop.CancelAfter ResourceCleanup.timeout

            let jobs =
                handles
                |> List.map (fun (call, handle, directory) ->
                    let work: Task<string option> =
                        Task.Run<string option>(fun () ->
                            task {
                                try
                                    let launch = readLaunch directory

                                    if launch.actionId <> call || launch.session <> handle then
                                        invalidOp "shell ownership record does not match its invocation"

                                    let operation =
                                        CallId.derive [ "child-cleanup"; SessionId.toText session; handle ]
                                        |> Failures.require
                                        |> CallId.toText

                                    do!
                                        task {
                                            use! _sessionLock = acquireClientLock stop.Token directory
                                            let state = refreshState directory

                                            if state.status = "starting" || state.status = "running" then
                                                enqueue directory operation "close-owner" None false
                                        }

                                    let! state =
                                        waitUntil
                                            stop.Token
                                            (int ResourceCleanup.timeout.TotalMilliseconds)
                                            (fun current ->
                                                current.status <> "starting" && current.status <> "running")
                                            directory

                                    // The final command record can precede the helper's process exit.
                                    // Join the local owner even when external command effects stay unknown.
                                    while workerAlive state do
                                        do! Task.Delay(20, stop.Token)

                                    if not state.ownershipComplete then
                                        return
                                            Some(
                                                handle
                                                + ": "
                                                + Option.defaultValue "command termination is unknown" state.reason
                                            )
                                    else
                                        return None
                                with failure ->
                                    return Some(handle + ": cleanup could not be confirmed: " + failure.Message)
                            })

                    handle, work)

            let joined = jobs |> List.map snd |> Task.WhenAll

            try
                let! _ = joined.WaitAsync(ResourceCleanup.timeout, cancellation)
                ()
            with
            | :? TimeoutException
            | :? OperationCanceledException -> do! stop.CancelAsync()

            let failures =
                jobs
                |> List.choose (fun (handle, work) ->
                    if work.IsCompletedSuccessfully then
                        work.Result
                    else
                        Some(handle + ": cleanup wait ended; command state is unknown"))

            return
                if failures.IsEmpty then
                    Ok()
                else
                    let shown =
                        failures |> List.truncate 32 |> List.map (UnicodeText.prefixUtf8Bytes 1024L)

                    let extra =
                        if failures.Length > 32 then
                            [ "Additional unresolved shell handles are retained in worker records." ]
                        else
                            []

                    Error(String.concat "\n" (shown @ extra))
        }


    type Backend
        (
            root: string,
            planCommand: string -> string -> Result<ShellCommandPlan, string>,
            limits: ShellWorkerLimits,
            store: Store
        ) =

        let root = Path.GetFullPath root
        let startGate = obj ()
        let workers = ResizeArray<Process>()
        let mutable closed = false

        let cleanup =
            lazy
                (let owned =
                    lock startGate (fun () ->
                        closed <- true
                        let owned = List.ofSeq workers
                        workers.Clear()
                        owned)

                 let resources =
                     owned
                     |> List.map (fun worker ->
                         "shell worker " + worker.Id.ToString(CultureInfo.InvariantCulture),
                         (fun () ->
                             try
                                 worker.StandardInput.Dispose()
                                 worker.WaitForExit()
                             finally
                                 worker.Dispose()))

                 let failures =
                     ResourceCleanup.close ResourceCleanup.timeout resources
                     |> fun work -> work.GetAwaiter().GetResult()

                 if not failures.IsEmpty then
                     invalidOp (String.concat "\n" failures))

        let requireSession (session: string) =
            if Volatile.Read(&closed) then
                Error(ShellBackendFailure.Refused "shell backend is closed")
            elif not (validSession session) then
                Error(ShellBackendFailure.Refused "invalid shell session identity")
            else
                let directory = sessionPath root session

                if Directory.Exists directory && File.Exists(statePath directory) then
                    Ok directory
                else
                    Error(ShellBackendFailure.Refused "shell session does not exist")

        let snapshot
            (cancellation: CancellationToken)
            (directory: string)
            (actionId: CallId)
            (waitMs: int)
            (waitForOutput: bool)
            =
            task {
                use! _sessionLock = acquireClientLock cancellation directory
                reconcileConsumption store directory
                let before = refreshState directory

                let predicate (state: WorkerState) =
                    state.status <> "starting" && state.status <> "running"
                    || (waitForOutput && state.capturedBytes > before.capturedBytes)

                let! state = waitUntil cancellation waitMs predicate directory
                return observationFor limits directory actionId state
            }

        new(root: string, program: string, arguments: string list, limits: ShellWorkerLimits, store: Store) =
            Backend(
                root,
                (fun workingDirectory command ->
                    Ok
                        { program = program
                          arguments = arguments @ [ command ]
                          hostWorkingDirectory = workingDirectory
                          terminationIsConclusive = true }),
                limits,
                store
            )

        member _.Close() = cleanup.Value

        member _.LaunchCall(session: string) =
            if not (validSession session) then
                None
            else
                let path = launchPath (sessionPath root session)

                if File.Exists path then
                    Some((readLaunch (sessionPath root session)).actionId)
                else
                    None

        member _.StartAsync
            (actionId: CallId, workingDirectory: string, command: string, waitMs: int, cancellation: CancellationToken)
            =
            task {
                cancellation.ThrowIfCancellationRequested()
                let session = deriveSession actionId
                let directory = sessionPath root session
                let mutable workerStarted = false

                if int64 (Utf8.byteCount command) > ShellWorkerLimits.maximumCommandUtf8Bytes limits then
                    return Error(ShellBackendFailure.Refused "shell command exceeds the configured bound")
                elif waitMs < 0 || waitMs > ShellWorkerLimits.maximumWaitMilliseconds limits then
                    return Error(ShellBackendFailure.Refused "shell wait exceeds the configured bound")
                else
                    let admitted =
                        lock startGate (fun () ->
                            if closed then
                                Error(ShellBackendFailure.Refused "shell backend is closed")
                            elif Directory.Exists directory then
                                Error(ShellBackendFailure.Indeterminate "the stable shell session already exists")
                            elif
                                activeSessionCount root (ShellWorkerLimits.maximumSessions limits)
                                >= ShellWorkerLimits.maximumSessions limits
                            then
                                Error(ShellBackendFailure.Refused "shell session limit reached")
                            else
                                match planCommand workingDirectory command with
                                | Error failure -> Error(ShellBackendFailure.Refused failure)
                                | Ok plan ->
                                    try
                                        Durable.ensureDirectory root
                                        Durable.ensureDirectory directory
                                        Durable.ensureDirectory (requestDirectory directory)
                                        Durable.ensureDirectory (acknowledgementDirectory directory)
                                        Durable.ensureDirectory (observationDirectory directory)
                                        Durable.ensureDirectory (outputDirectory directory)

                                        let launch =
                                            { session = session
                                              actionId = actionId
                                              program = plan.program
                                              arguments = plan.arguments
                                              workingDirectory = plan.hostWorkingDirectory
                                              terminationIsConclusive = plan.terminationIsConclusive
                                              maximumBufferedOutputBytes =
                                                ShellWorkerLimits.maximumBufferedOutputBytes limits
                                              maximumInputBytes = ShellWorkerLimits.maximumInputUtf8Bytes limits }

                                        launchJson launch |> Durable.writeJsonNew (launchPath directory)
                                        initialState () |> writeState directory
                                        controlJson 1L |> Durable.writeJsonNew (controlPath directory)
                                        consumerJson 0L |> Durable.writeJsonNew (consumerPath directory)
                                        Ok()
                                    with failure ->
                                        if File.Exists(statePath directory) then
                                            Error(
                                                ShellBackendFailure.Indeterminate(
                                                    "shell launch initialization failed: " + failure.Message
                                                )
                                            )
                                        else
                                            Error(
                                                ShellBackendFailure.Refused(
                                                    "shell launch initialization failed: " + failure.Message
                                                )
                                            ))

                    match admitted with
                    | Error failure -> return Error failure
                    | Ok() ->
                        try
                            // Close cannot miss a process between start and ownership registration.
                            lock startGate (fun () ->
                                if closed then
                                    invalidOp "shell backend is closed"

                                cancellation.ThrowIfCancellationRequested()

                                for index in [ workers.Count - 1 .. -1 .. 0 ] do
                                    if workers[index].HasExited then
                                        workers[index].Dispose()
                                        workers.RemoveAt index

                                let worker = new Process(StartInfo = workerProcessStartInfo directory)

                                try
                                    if not (worker.Start()) then
                                        invalidOp "shell supervisor did not start"

                                    workers.Add worker
                                    workerStarted <- true
                                    worker.StandardOutput.Dispose()
                                    worker.StandardError.Dispose()
                                with failure ->
                                    if not workerStarted then
                                        worker.Dispose()

                                    raise failure)

                            let! observed = snapshot cancellation directory actionId waitMs false
                            return Ok observed
                        with
                        | :? StoreFailure as failure -> return raise failure
                        | failure ->
                            if not workerStarted then
                                try
                                    setLost directory ("shell launch failed: " + failure.Message)
                                with _ ->
                                    ()

                            return Error(ShellBackendFailure.Indeterminate("shell launch failed: " + failure.Message))
            }

        member _.InteractAsync
            (
                actionId: CallId,
                session: string,
                input: byte[] option,
                eof: bool,
                waitMs: int,
                cancellation: CancellationToken
            ) =
            task {
                match requireSession session with
                | Error failure -> return Error failure
                | Ok directory ->
                    if waitMs < 0 || waitMs > ShellWorkerLimits.maximumWaitMilliseconds limits then
                        return Error(ShellBackendFailure.Refused "shell wait exceeds the configured bound")
                    elif
                        input
                        |> Option.exists (fun value ->
                            value.LongLength > ShellWorkerLimits.maximumInputUtf8Bytes limits)
                    then
                        return Error(ShellBackendFailure.Refused "shell input exceeds the configured bound")
                    else
                        try
                            use! _sessionLock = acquireClientLock cancellation directory
                            reconcileConsumption store directory
                            let state = refreshState directory
                            let operationId = CallId.toText actionId

                            let! operationResult =
                                task {
                                    if not (input.IsSome || eof) then
                                        return Ok()
                                    elif
                                        operationState directory operationId = ShellOperationState.Absent
                                        && ((state.status <> "running" && state.status <> "starting")
                                            || state.inputClosed)
                                    then
                                        return Error(ShellBackendFailure.Refused "shell session input is closed")
                                    else
                                        enqueue directory operationId "interact" input eof

                                        let! _ =
                                            waitUntil
                                                cancellation
                                                (ShellWorkerLimits.maximumWaitMilliseconds limits)
                                                (fun current ->
                                                    operationState directory operationId <> ShellOperationState.Queued
                                                    || (current.status <> "running" && current.status <> "starting"))
                                                directory

                                        return
                                            match operationState directory operationId with
                                            | ShellOperationState.Applied -> Ok()
                                            | ShellOperationState.Refused reason ->
                                                Error(ShellBackendFailure.Refused reason)
                                            | ShellOperationState.Indeterminate reason ->
                                                Error(ShellBackendFailure.Indeterminate reason)
                                            | ShellOperationState.Absent
                                            | ShellOperationState.SessionMissing
                                            | ShellOperationState.Queued ->
                                                Error(
                                                    ShellBackendFailure.Indeterminate
                                                        "shell input acknowledgement is unavailable"
                                                )
                                }

                            match operationResult with
                            | Error failure -> return Error failure
                            | Ok() ->
                                let before = refreshState directory

                                let predicate (current: WorkerState) =
                                    current.status <> "running" || current.capturedBytes > before.capturedBytes

                                let! observed = waitUntil cancellation waitMs predicate directory
                                return Ok(observationFor limits directory actionId observed)
                        with
                        | :? StoreFailure as failure -> return raise failure
                        | failure -> return Error(ShellBackendFailure.Indeterminate failure.Message)
            }

        member _.TerminateAsync(actionId: CallId, session: string, waitMs: int, cancellation: CancellationToken) =
            task {
                match requireSession session with
                | Error failure -> return Error failure
                | Ok directory ->
                    if waitMs < 0 || waitMs > ShellWorkerLimits.maximumWaitMilliseconds limits then
                        return Error(ShellBackendFailure.Refused "shell wait exceeds the configured bound")
                    else
                        try
                            use! _sessionLock = acquireClientLock cancellation directory
                            reconcileConsumption store directory
                            let state = refreshState directory
                            let operationId = CallId.toText actionId

                            let! operationResult =
                                task {
                                    if state.status <> "running" && state.status <> "starting" then
                                        return Ok()
                                    else
                                        enqueue directory operationId "terminate" None false

                                        let! _ =
                                            waitUntil
                                                cancellation
                                                (ShellWorkerLimits.maximumWaitMilliseconds limits)
                                                (fun _ ->
                                                    operationState directory operationId <> ShellOperationState.Queued)
                                                directory

                                        return
                                            match operationState directory operationId with
                                            | ShellOperationState.Applied -> Ok()
                                            | ShellOperationState.Refused reason ->
                                                Error(ShellBackendFailure.Refused reason)
                                            | ShellOperationState.Indeterminate reason ->
                                                Error(ShellBackendFailure.Indeterminate reason)
                                            | ShellOperationState.Absent
                                            | ShellOperationState.SessionMissing
                                            | ShellOperationState.Queued ->
                                                Error(
                                                    ShellBackendFailure.Indeterminate
                                                        "shell termination acknowledgement is unavailable"
                                                )
                                }

                            match operationResult with
                            | Error failure -> return Error failure
                            | Ok() ->
                                let! observed =
                                    waitUntil
                                        cancellation
                                        waitMs
                                        (fun current -> current.status <> "running" && current.status <> "starting")
                                        directory

                                let snapshot = observationFor limits directory actionId observed

                                if ShellSnapshot.ownershipComplete snapshot then
                                    return Ok snapshot
                                else
                                    return
                                        Error(
                                            ShellBackendFailure.Indeterminate
                                                "sandbox command termination could not be confirmed"
                                        )
                        with
                        | :? StoreFailure as failure -> return raise failure
                        | failure -> return Error(ShellBackendFailure.Indeterminate failure.Message)
            }

        member _.SessionExists(session: string) =
            let directory = sessionPath root session

            validSession session
            && Directory.Exists directory
            && File.Exists(statePath directory)

        member _.OperationState(session: string, actionId: CallId) =
            if not (validSession session) then
                ShellOperationState.Refused "invalid shell session identity"
            else
                let directory = sessionPath root session

                if Directory.Exists directory && File.Exists(statePath directory) then
                    operationState directory (CallId.toText actionId)
                else
                    ShellOperationState.SessionMissing

        member _.SnapshotAsync(actionId: CallId, session: string, waitMs: int, cancellation: CancellationToken) =
            task {
                match requireSession session with
                | Error failure -> return Error failure
                | Ok directory ->
                    try
                        let! observed = snapshot cancellation directory actionId waitMs true
                        return Ok observed
                    with
                    | :? StoreFailure as failure -> return raise failure
                    | failure -> return Error(ShellBackendFailure.Indeterminate failure.Message)
            }

        member _.CompletionAsync(actionId: CallId, session: string, cancellation: CancellationToken) =
            task {
                match requireSession session with
                | Error failure -> return Error failure
                | Ok directory ->
                    try
                        use! _sessionLock = acquireClientLock cancellation directory

                        if (readLaunch directory).actionId <> actionId then
                            invalidOp "Only the launch Call can collect a command check."

                        if
                            (store.HasReturnedObservation actionId
                             |> function
                                 | Ok returned -> returned
                                 | Error reason -> invalidOp reason)
                        then
                            invalidOp "A committed shell observation cannot be replaced."

                        let finished (state: WorkerState) =
                            state.status = "lost"
                            || (state.status <> "starting"
                                && state.status <> "running"
                                && state.ownershipComplete)

                        let! state =
                            waitUntil cancellation (ShellWorkerLimits.maximumWaitMilliseconds limits) finished directory

                        if not (finished state) then
                            return Ok None
                        else
                            // StartAsync's provisional slice was never returned by the checker.
                            // Freeze the full bounded capture before its single result commits.
                            let observation =
                                { actionId = actionId
                                  startOffset = 0L
                                  endOffset = state.capturedBytes }

                            observationJson observation
                            |> Durable.writeJsonReplacing (observationPath directory (CallId.toText actionId))

                            return Ok(Some(observationFor limits directory actionId state))
                    with
                    | :? StoreFailure as failure -> return raise failure
                    | failure -> return Error(ShellBackendFailure.Indeterminate failure.Message)
            }
