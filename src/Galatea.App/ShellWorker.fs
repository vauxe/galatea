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
    let tryRun = ShellWorkerProcess.tryRun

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

        if length = 0 then
            [||]
        else
            use stream =
                new FileStream(outputPath directory, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)

            if stream.Length < endOffset then
                invalidOp "shell output is shorter than its durable state"

            stream.Position <- startOffset
            let bytes = Array.zeroCreate<byte> length
            stream.ReadExactly bytes
            bytes

    let private observationFor limits directory actionId (state: WorkerState) =
        let operationId = ActionId.toText actionId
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

        { sessionValue = Path.GetFileName directory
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

    let private reconcileConsumption limits (contentLimits: ContentLimits) (agent: Agent) directory =
        let mutable consumed = readConsumed directory

        let observations =
            Directory.EnumerateFiles(observationDirectory directory, "*.json")
            |> Seq.truncate (int (ShellWorkerLimits.maximumRequests limits) + 1)
            |> Seq.map readObservation
            |> Seq.sortBy (fun value -> value.startOffset, value.endOffset, ActionId.toText value.actionId)
            |> List.ofSeq

        let mutable advancing = true

        while advancing do
            let next =
                observations
                |> List.filter (fun value -> value.startOffset <= consumed && value.endOffset > consumed)
                |> List.choose (fun value ->
                    match Operations.openState contentLimits agent value.actionId with
                    | Ok actionState when ActionState.invocation actionState = Some InvocationOutcome.Returned ->
                        Some value.endOffset
                    | Ok _ -> None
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
            | "uncertain" -> ShellOperationState.Uncertain(ack.reason |> Option.defaultValue "operation uncertain")
            | _ -> invalidOp "stored shell acknowledgement is invalid"
        elif existingRequest directory operationId |> Option.isSome then
            ShellOperationState.Queued
        else
            ShellOperationState.Absent

    type Backend
        (
            root: string,
            program: string,
            arguments: string list,
            limits: ShellWorkerLimits,
            contentLimits: ContentLimits,
            agent: Agent
        ) =

        let root = Path.GetFullPath root

        let requireSession (session: string) =
            if not (validSession session) then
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
            (actionId: ActionId)
            (waitMs: int)
            (waitForOutput: bool)
            =
            task {
                use! _sessionLock = acquireClientLock cancellation directory
                reconcileConsumption limits contentLimits agent directory
                let before = refreshState directory

                let predicate (state: WorkerState) =
                    state.status <> "starting" && state.status <> "running"
                    || (waitForOutput && state.capturedBytes > before.capturedBytes)

                let! state = waitUntil cancellation waitMs predicate directory
                return observationFor limits directory actionId state
            }

        member _.StartAsync
            (actionId: ActionId, workingDirectory: string, command: string, waitMs: int, cancellation: CancellationToken) =
            task {
                let session = deriveSession actionId
                let directory = sessionPath root session
                let mutable workerStarted = false

                if int64 (Utf8.byteCount command) > ShellWorkerLimits.maximumCommandUtf8Bytes limits then
                    return Error(ShellBackendFailure.Refused "shell command exceeds the configured bound")
                elif waitMs < 0 || waitMs > ShellWorkerLimits.maximumWaitMilliseconds limits then
                    return Error(ShellBackendFailure.Refused "shell wait exceeds the configured bound")
                elif Directory.Exists directory then
                    return Error(ShellBackendFailure.Uncertain "the stable shell session already exists")
                elif
                    Directory.Exists root
                    && (Directory.EnumerateDirectories(root, "session_*")
                        |> Seq.truncate (ShellWorkerLimits.maximumSessions limits)
                        |> Seq.length)
                       >= ShellWorkerLimits.maximumSessions limits
                then
                    return Error(ShellBackendFailure.Refused "shell session limit reached")
                else
                    try
                        Durable.ensureDirectory root
                        Durable.ensureDirectory directory
                        Durable.ensureDirectory (requestDirectory directory)
                        Durable.ensureDirectory (acknowledgementDirectory directory)
                        Durable.ensureDirectory (observationDirectory directory)

                        let createOutput () =
                            use output =
                                new FileStream(
                                    outputPath directory,
                                    FileMode.CreateNew,
                                    FileAccess.Write,
                                    FileShare.Read
                                )

                            output.Flush true

                        createOutput ()

                        let launch =
                            { session = session
                              actionId = actionId
                              program = program
                              arguments = arguments @ [ command ]
                              workingDirectory = workingDirectory
                              maximumOutputBytes = ShellWorkerLimits.maximumRetainedOutputBytes limits
                              maximumInputBytes = ShellWorkerLimits.maximumInputUtf8Bytes limits
                              maximumSessionMilliseconds = ShellWorkerLimits.maximumSessionMilliseconds limits
                              maximumRequests = ShellWorkerLimits.maximumRequests limits }

                        launchJson launch |> Durable.writeJsonNew (launchPath directory)
                        initialState () |> writeState directory
                        controlJson 1L |> Durable.writeJsonNew (controlPath directory)
                        consumerJson 0L |> Durable.writeJsonNew (consumerPath directory)

                        use worker = new Process(StartInfo = workerProcessStartInfo directory)

                        if not (worker.Start()) then
                            setLost directory "shell supervisor did not start"
                            return Error(ShellBackendFailure.Refused "shell supervisor did not start")
                        else
                            workerStarted <- true
                            worker.StandardInput.Dispose()
                            worker.StandardOutput.Dispose()
                            worker.StandardError.Dispose()
                            let! observed = snapshot cancellation directory actionId waitMs false
                            return Ok observed
                    with failure ->
                        if File.Exists(statePath directory) then
                            if not workerStarted then
                                try
                                    setLost directory ("shell launch failed: " + failure.Message)
                                with _ ->
                                    ()

                            return Error(ShellBackendFailure.Uncertain("shell launch failed: " + failure.Message))
                        else
                            return Error(ShellBackendFailure.Refused("shell launch failed: " + failure.Message))
            }

        member _.InteractAsync
            (
                actionId: ActionId,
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
                            reconcileConsumption limits contentLimits agent directory
                            let state = refreshState directory
                            let operationId = ActionId.toText actionId

                            let! operationResult =
                                task {
                                    if not (input.IsSome || eof) then
                                        return Ok()
                                    elif state.status <> "running" || state.inputClosed then
                                        return Error(ShellBackendFailure.Refused "shell session input is closed")
                                    else
                                        enqueue directory operationId "interact" input eof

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
                                            | ShellOperationState.Uncertain reason ->
                                                Error(ShellBackendFailure.Uncertain reason)
                                            | ShellOperationState.Absent
                                            | ShellOperationState.SessionMissing
                                            | ShellOperationState.Queued ->
                                                Error(
                                                    ShellBackendFailure.Uncertain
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
                        with failure ->
                            return Error(ShellBackendFailure.Uncertain failure.Message)
            }

        member _.TerminateAsync(actionId: ActionId, session: string, waitMs: int, cancellation: CancellationToken) =
            task {
                match requireSession session with
                | Error failure -> return Error failure
                | Ok directory ->
                    if waitMs < 0 || waitMs > ShellWorkerLimits.maximumWaitMilliseconds limits then
                        return Error(ShellBackendFailure.Refused "shell wait exceeds the configured bound")
                    else
                        try
                            use! _sessionLock = acquireClientLock cancellation directory
                            reconcileConsumption limits contentLimits agent directory
                            let state = refreshState directory
                            let operationId = ActionId.toText actionId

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
                                            | ShellOperationState.Uncertain reason ->
                                                Error(ShellBackendFailure.Uncertain reason)
                                            | ShellOperationState.Absent
                                            | ShellOperationState.SessionMissing
                                            | ShellOperationState.Queued ->
                                                Error(
                                                    ShellBackendFailure.Uncertain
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

                                return Ok(observationFor limits directory actionId observed)
                        with failure ->
                            return Error(ShellBackendFailure.Uncertain failure.Message)
            }

        member _.Inspect(session: string) =
            match requireSession session with
            | Error failure -> Error failure
            | Ok directory ->
                try
                    let state = refreshState directory
                    Ok(commandState state, captureState state, state.ownershipComplete)
                with failure ->
                    Error(ShellBackendFailure.Uncertain failure.Message)

        member _.LaunchAction(session: string) =
            match requireSession session with
            | Error failure -> Error failure
            | Ok directory ->
                try
                    Ok((readLaunch directory).actionId)
                with failure ->
                    Error(ShellBackendFailure.Uncertain failure.Message)

        member _.SessionExists(session: string) =
            let directory = sessionPath root session

            validSession session
            && Directory.Exists directory
            && File.Exists(statePath directory)

        member _.OperationState(session: string, actionId: ActionId) =
            if not (validSession session) then
                ShellOperationState.Refused "invalid shell session identity"
            else
                let directory = sessionPath root session

                if Directory.Exists directory && File.Exists(statePath directory) then
                    operationState directory (ActionId.toText actionId)
                else
                    ShellOperationState.SessionMissing

        member _.SnapshotAsync(actionId: ActionId, session: string, waitMs: int, cancellation: CancellationToken) =
            task {
                match requireSession session with
                | Error failure -> return Error failure
                | Ok directory ->
                    try
                        let! observed = snapshot cancellation directory actionId waitMs true
                        return Ok observed
                    with failure ->
                        return Error(ShellBackendFailure.Uncertain failure.Message)
            }

        member _.SessionRoot = root
