module Galatea.App.ShellTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 4096L }

let private workerLimits =
    ShellWorkerLimits.tryCreate 65_536L 65_536L 1_048_576L 65_536 5000 8 |> ok

let private now () =
    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

let private exact text = ExactText.tryCreate 65_536L text |> ok
let private body text = Content.text limits text |> ok

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let private owner = InputSource.User

let private delegateDeclaration =
    { name = "delegate"
      description = "delegate"
      inputSchema = exact "{}"
      contractKey = "delegate" }

let private claimOwnerTurn (store: Store) session tools =
    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
    | None -> ()

    let current = store.Session session |> ok |> Option.get
    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    store.BeginModelStep(
        { session = session
          purpose = ModelPurpose.Respond
          binding = current.binding
          prefix = body "test"
          prefixDigest = "test"
          tools = tools
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes
          inputs = inputs |> List.map _.id },
        now ()
    )
    |> ok

type private WorkerFixture =
    { root: string
      sessions: string
      backend: ShellWorker.Backend
      store: Store
      ownerSession: SessionId
      launch: Call
      turn: CallObservation }

let private withWorkerOptions maximumOutput terminationIsConclusive test =
    if not (OperatingSystem.IsLinux()) then
        skiptest "Linux shell worker test"

    let root =
        Path.Combine(Path.GetTempPath(), "galatea-shell-control-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore

    try
        use store = Store.openDirectory (Path.Combine(root, "store")) |> ok
        let sessions = Path.Combine(store.Directory, "shell-sessions")

        let binding =
            { model = "fixture"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = root
              tools = set [ "shell"; "delegate" ]
              readScope = [ root ]
              writeScope = [ root ] }

        let admitted =
            store.AdmitMessage(
                limits,
                { requestId = "start"
                  selector = "main"
                  requestedWorkdir = None
                  binding = binding
                  content = body "Run a command." }
            )
            |> ok

        let launch, turn = claimOwnerTurn store admitted.session [ delegateDeclaration ]

        let bounds =
            ShellWorkerLimits.tryCreate 65_536L 65_536L maximumOutput (int (min 65_536L maximumOutput)) 1000 8
            |> ok

        let backend =
            ShellWorker.Backend(
                sessions,
                (fun workingDirectory command ->
                    Ok
                        { program = "/bin/sh"
                          arguments = [ "-c"; command ]
                          hostWorkingDirectory = workingDirectory
                          terminationIsConclusive = terminationIsConclusive }),
                bounds,
                store
            )

        try
            test
                { root = root
                  sessions = sessions
                  backend = backend
                  store = store
                  ownerSession = admitted.session
                  launch = launch
                  turn = turn }
        finally
            backend.Close()

            if Directory.Exists sessions then
                for directory in Directory.EnumerateDirectories sessions do
                    let state = ShellWorkerStore.readState directory

                    if state.workerPid > 0 then
                        try
                            use worker = Process.GetProcessById state.workerPid

                            if
                                ShellWorkerProcess.processStartTicks worker = state.workerStartTicks
                                && not (worker.WaitForExit 2000)
                            then
                                worker.Kill true
                                worker.WaitForExit()
                        with
                        | :? ArgumentException
                        | :? FileNotFoundException
                        | :? DirectoryNotFoundException
                        | :? InvalidOperationException -> () // The worker can exit during cleanup.
    finally
        Directory.Delete(root, true)

let private withWorker test = withWorkerOptions 1_048_576L true test

let private startWorker fixture command =
    fixture.backend
        .StartAsync(fixture.launch.id, fixture.root, command, 200, CancellationToken.None)
        .GetAwaiter()
        .GetResult()
    |> ok
    |> ShellSnapshot.session

let private childOwner fixture =
    let _, calls, _ =
        fixture.store.CommitTurn(
            limits,
            fixture.turn.id,
            { response
                  [ ModelItem.ToolCall
                        { name = "delegate"
                          providerCallId = "child"
                          arguments = exact "{}" } ] with
                stopReason = StopReason.ToolUse },
            (fun _ _ -> Ok(CallResources.execution None)),
            now ()
        )
        |> ok

    let call = calls |> List.exactlyOne
    let _, observation = fixture.store.StartTool(call.id, now ()) |> ok

    let child =
        fixture.store.StartChild(
            limits,
            call.id,
            { definition = { objective = exact "Run a command." }
              inputs = body "Selected context."
              binding = call.binding
              goal = false }
        )
        |> ok

    fixture.store.CompleteTool(
        limits,
        observation.id,
        CallOutcome.Returned(ToolOutput.Content(Some(body "pending child"))),
        now ()
    )
    |> ok
    |> ignore

    let launch, turn = claimOwnerTurn fixture.store child []

    { fixture with
        ownerSession = child
        launch = launch
        turn = turn }

let private applyOwnerControl fixture session id control =
    fixture.store.ApplyControl(limits, session, id, owner, control, now ())
    |> ok
    |> ignore

let private awaitWorkerRunning fixture session =
    let directory = Path.Combine(fixture.sessions, session)

    Expect.isTrue
        (SpinWait.SpinUntil((fun () -> (ShellWorkerStore.readState directory).status = "running"), 2000))
        "command starts before its owner changes"

let private settleOwnerTurn fixture =
    fixture.store.CommitTurn(limits, fixture.turn.id, response [], (fun _ _ -> Error "No tools"), now ())
    |> ok
    |> ignore

    Expect.equal (fixture.store.CallState fixture.launch.id |> ok) "settled" "launch Call is already settled"

let private awaitWorkerStopped fixture session =
    let directory = Path.Combine(fixture.sessions, session)

    Expect.isTrue
        (SpinWait.SpinUntil(
            (fun () ->
                let state = ShellWorkerStore.readState directory

                state.status <> "starting"
                && state.status <> "running"
                && not (ShellWorkerProcess.workerAlive state)),
            5000
        ))
        "worker stops after its owner ends without another model input"

    ShellWorkerStore.readState directory

let private fillInput (backend: ShellWorker.Backend) session =
    let bytes = Some(Array.create 65_536 65uy)
    let mutable blocked = None
    let mutable index = 0

    while blocked.IsNone && index < 32 do
        let action = CallId.derive [ "input"; string index ] |> ok

        match
            backend.InteractAsync(action, session, bytes, false, 0, CancellationToken.None).GetAwaiter().GetResult()
        with
        | Error(ShellBackendFailure.Indeterminate _) -> blocked <- Some action
        | result -> result |> ok |> ignore

        index <- index + 1

    let action =
        blocked |> Option.defaultWith (fun () -> failtest "fixture stdin did not fill")

    Expect.equal (backend.OperationState(session, action)) ShellOperationState.Queued "input has no acknowledgement"
    action, bytes

let tests =
    testList
        "durable shell"
        [ testList
              "integration"
              [ testCase "termination closes full output pipes and preserves captured bytes"
                <| fun () ->
                    for conclusive in [ true; false ] do
                        withWorkerOptions 16L conclusive (fun fixture ->
                            let sessions, backend = fixture.sessions, fixture.backend
                            let session = startWorker fixture "printf 1234567890123456more; exec sleep 60"
                            let directory = Path.Combine(sessions, session)

                            Expect.isTrue
                                (SpinWait.SpinUntil(
                                    (fun () -> (ShellWorkerStore.readState directory).capturedBytes = 16L),
                                    2000
                                ))
                                "output reaches its configured buffer limit"

                            Expect.equal
                                (ShellWorkerStore.readState directory).status
                                "running"
                                "full output retains normal backpressure"

                            let stopped =
                                backend
                                    .TerminateAsync(
                                        CallId.derive [ "stop" ] |> ok,
                                        session,
                                        1000,
                                        CancellationToken.None
                                    )
                                    .GetAwaiter()
                                    .GetResult()

                            if conclusive then
                                stopped |> ok |> ignore
                            else
                                match stopped with
                                | Error(ShellBackendFailure.Indeterminate _) -> ()
                                | result -> failtestf "unconfirmed sandbox termination must stay unknown: %A" result

                            let snapshot =
                                backend
                                    .SnapshotAsync(
                                        CallId.derive [ "inspect" ] |> ok,
                                        session,
                                        0,
                                        CancellationToken.None
                                    )
                                    .GetAwaiter()
                                    .GetResult()
                                |> ok

                            Expect.equal
                                (Utf8.decode (ShellSnapshot.output snapshot))
                                "1234567890123456"
                                "captured output remains available"

                            Expect.equal
                                (ShellSnapshot.ownershipComplete snapshot)
                                conclusive
                                "sandbox boundary still governs ownership"

                            match ShellSnapshot.captureState snapshot with
                            | ShellCaptureState.Incomplete(16L, _) -> ()
                            | state -> failtestf "discarded pipe tail must be reported after captured bytes: %A" state

                            Expect.isTrue
                                (SpinWait.SpinUntil(
                                    (fun () ->
                                        not (ShellWorkerProcess.workerAlive (ShellWorkerStore.readState directory))),
                                    2000
                                ))
                                "worker exits without waiting for output consumption")
                testCase "owner closure preserves a natural exit while releasing full output capture"
                <| fun () ->
                    withWorkerOptions 16L false (fun fixture ->
                        let session = startWorker fixture "printf 1234567890123456more"
                        let directory = Path.Combine(fixture.sessions, session)

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () ->
                                    let state = ShellWorkerStore.readState directory

                                    state.capturedBytes = 16L
                                    && match state.childPid with
                                       | None -> false
                                       | Some pid ->
                                           try
                                               use command = Process.GetProcessById pid
                                               command.HasExited
                                           with :? ArgumentException ->
                                               true),
                                2000
                            ))
                            "the command exits naturally before its owner closes"

                        Expect.equal
                            (ShellWorkerStore.readState directory).status
                            "running"
                            "unread output still blocks capture completion"

                        applyOwnerControl fixture fixture.ownerSession "close-after-exit" SessionControl.Close
                        let state = awaitWorkerStopped fixture session
                        Expect.equal state.status "exited" "owner cleanup preserves the observed natural exit"
                        Expect.equal state.exitCode (Some 0) "the natural exit code remains available"
                        Expect.isTrue state.ownershipComplete "an observed exit retains conclusive ownership"

                        let snapshot =
                            fixture.backend
                                .SnapshotAsync(
                                    CallId.derive [ "inspect-natural-exit" ] |> ok,
                                    session,
                                    0,
                                    CancellationToken.None
                                )
                                .GetAwaiter()
                                .GetResult()
                            |> ok

                        Expect.equal
                            (Utf8.decode (ShellSnapshot.output snapshot))
                            "1234567890123456"
                            "already captured bytes remain available"

                        match ShellSnapshot.captureState snapshot with
                        | ShellCaptureState.Incomplete(16L, _) -> ()
                        | capture -> failtestf "discarded pipe tail must retain its capture boundary: %A" capture)
                testCase "input and EOF queue while the worker is starting"
                <| fun () ->
                    withWorker (fun fixture ->
                        let root, sessions, backend = fixture.root, fixture.sessions, fixture.backend
                        let launchId = fixture.launch.id
                        let session = ShellWorker.deriveSession launchId
                        let directory = Path.Combine(sessions, session)

                        // Hold supervisor startup until input has been durably queued.
                        for path in
                            [ sessions
                              directory
                              ShellWorkerStore.requestDirectory directory
                              ShellWorkerStore.acknowledgementDirectory directory
                              ShellWorkerStore.observationDirectory directory
                              ShellWorkerStore.outputDirectory directory ] do
                            ShellWorkerStore.Durable.ensureDirectory path

                        ShellWorkerStore.launchJson
                            { session = session
                              actionId = launchId
                              program = "/bin/sh"
                              arguments = [ "-c"; "cat > received" ]
                              workingDirectory = root
                              terminationIsConclusive = true
                              maximumBufferedOutputBytes = 1_048_576L
                              maximumInputBytes = 65_536L }
                        |> ShellWorkerStore.Durable.writeJsonNew (ShellWorkerStore.launchPath directory)

                        ShellWorkerStore.initialState () |> ShellWorkerStore.writeState directory

                        ShellWorkerStore.controlJson 1L
                        |> ShellWorkerStore.Durable.writeJsonNew (ShellWorkerStore.controlPath directory)

                        ShellWorkerStore.consumerJson 0L
                        |> ShellWorkerStore.Durable.writeJsonNew (ShellWorkerStore.consumerPath directory)

                        let action = CallId.derive [ "eof" ] |> ok

                        let pending =
                            backend.InteractAsync(action, session, Some [| 65uy |], true, 1000, CancellationToken.None)

                        Expect.equal
                            (backend.OperationState(session, action))
                            ShellOperationState.Queued
                            "starting accepts durable input before the supervisor opens its pipes"

                        use worker =
                            new Process(StartInfo = ShellWorkerProcess.workerProcessStartInfo directory)

                        Expect.isTrue (worker.Start()) "fixture supervisor starts"
                        worker.StandardOutput.Dispose()
                        worker.StandardError.Dispose()
                        pending.GetAwaiter().GetResult() |> ok |> ignore

                        Expect.equal (File.ReadAllText(Path.Combine(root, "received"))) "A" "queued input is delivered"

                        Expect.equal
                            (backend.OperationState(session, action))
                            ShellOperationState.Applied
                            "EOF is acknowledged")
                testCase "termination interrupts a blocked input write"
                <| fun () ->
                    withWorker (fun fixture ->
                        let root, backend = fixture.root, fixture.backend

                        let session =
                            startWorker fixture "dd bs=1 count=1 of=received status=none; exec sleep 60"

                        let action, _ = fillInput backend session
                        Expect.isTrue (File.Exists(Path.Combine(root, "received"))) "command consumed input"

                        let snapshot =
                            backend
                                .TerminateAsync(CallId.derive [ "stop" ] |> ok, session, 1000, CancellationToken.None)
                                .GetAwaiter()
                                .GetResult()
                            |> ok

                        match ShellSnapshot.commandState snapshot with
                        | ShellCommandState.Terminated _ -> ()
                        | state -> failtestf "termination must complete: %A" state

                        Expect.isTrue (ShellSnapshot.ownershipComplete snapshot) "all owned fixture processes stopped"

                        match backend.OperationState(session, action) with
                        | ShellOperationState.Indeterminate _ -> ()
                        | state -> failtestf "partially delivered input must stay indeterminate: %A" state)
                testCase "a queued input stays indeterminate after its worker is lost"
                <| fun () ->
                    withWorker (fun fixture ->
                        let sessions, backend = fixture.sessions, fixture.backend

                        let session =
                            startWorker fixture "dd bs=1 count=1 of=received status=none; exec sleep 5"

                        let action, bytes = fillInput backend session
                        let requests = ShellWorkerStore.requestDirectory (Path.Combine(sessions, session))
                        let requestCount = Directory.GetFiles(requests).Length
                        let state = ShellWorkerStore.readState (Path.Combine(sessions, session))
                        use command = Process.GetProcessById state.childPid.Value
                        use worker = Process.GetProcessById state.workerPid
                        worker.Kill()
                        worker.WaitForExit()

                        let recovered =
                            backend
                                .InteractAsync(action, session, bytes, false, 0, CancellationToken.None)
                                .GetAwaiter()
                                .GetResult()

                        match recovered with
                        | Error(ShellBackendFailure.Indeterminate _) -> ()
                        | result -> failtestf "worker loss does not prove that input was never sent: %A" result

                        Expect.equal
                            (backend.OperationState(session, action))
                            ShellOperationState.Queued
                            "original request is retained"

                        Expect.equal
                            (Directory.GetFiles(requests).Length)
                            requestCount
                            "recovery does not enqueue the operation again"

                        Expect.isTrue
                            (command.WaitForExit 7000)
                            "the crash fixture command has its own finite lifetime")
                testCase "acknowledged EOF remains applied after input closes"
                <| fun () ->
                    withWorker (fun fixture ->
                        let root, backend = fixture.root, fixture.backend
                        let session = startWorker fixture "cat > received"
                        let action = CallId.derive [ "eof" ] |> ok

                        let send () =
                            backend
                                .InteractAsync(action, session, Some [| 65uy |], true, 1000, CancellationToken.None)
                                .GetAwaiter()
                                .GetResult()
                            |> ok

                        send () |> ignore
                        send () |> ignore

                        Expect.equal
                            (File.ReadAllText(Path.Combine(root, "received")))
                            "A"
                            "recovery never repeats input"

                        Expect.equal
                            (backend.OperationState(session, action))
                            ShellOperationState.Applied
                            "original acknowledgement wins")
                testCase "ended owners stop settled shell launches without another model input"
                <| fun () ->
                    for transition in [ "child-complete"; "child-cancel"; "parent-cancel"; "root-close" ] do
                        withWorker (fun fixture ->
                            let commandOwner =
                                if transition = "root-close" then
                                    fixture
                                else
                                    childOwner fixture

                            let session = startWorker commandOwner "exec sleep 60"
                            awaitWorkerRunning commandOwner session
                            settleOwnerTurn commandOwner

                            match transition with
                            | "child-complete" ->
                                Expect.equal
                                    (fixture.store.AdvanceChildren(limits, now ()) |> ok)
                                    1
                                    "normal child completion ends its Session"
                            | "child-cancel" ->
                                applyOwnerControl
                                    commandOwner
                                    commandOwner.ownerSession
                                    transition
                                    SessionControl.Cancel
                            | "parent-cancel" ->
                                applyOwnerControl fixture fixture.ownerSession transition SessionControl.Cancel
                            | "root-close" ->
                                applyOwnerControl fixture fixture.ownerSession transition SessionControl.Close
                                (fixture.store :> IDisposable).Dispose()
                            | _ -> failtest "unknown fixture transition"

                            let state = awaitWorkerStopped commandOwner session
                            Expect.equal state.status "terminated" (transition + " terminates the host fixture")
                            Expect.isTrue state.ownershipComplete "conclusive boundary confirms termination"

                            Expect.stringContains
                                (state.reason |> Option.defaultValue "")
                                "owning Session has ended"
                                "termination records the ended owner")
                testCase "child cleanup stops its owned commands and preserves other Sessions"
                <| fun () ->
                    for conclusive in [ true; false ] do
                        withWorkerOptions 1_048_576L conclusive (fun fixture ->
                            let parentCommand = startWorker fixture "exec sleep 60"
                            awaitWorkerRunning fixture parentCommand
                            let child = childOwner fixture
                            let childCommand = startWorker child "exec sleep 60"
                            awaitWorkerRunning child childCommand
                            settleOwnerTurn child

                            let result =
                                ShellWorker.closeChild
                                    fixture.store
                                    fixture.sessions
                                    child.ownerSession
                                    CancellationToken.None
                                |> fun work -> work.GetAwaiter().GetResult()

                            let state = awaitWorkerStopped child childCommand

                            if conclusive then
                                Expect.equal result (Ok()) "local cleanup can be confirmed"
                                Expect.isTrue state.ownershipComplete "local command ownership is complete"
                            else
                                match result with
                                | Error reason ->
                                    Expect.stringContains reason childCommand "unknown cleanup retains its handle"
                                | Ok() -> failtest "remote termination cannot become successful cleanup"

                                Expect.isFalse state.ownershipComplete "remote uncertainty remains explicit"

                            Expect.isFalse
                                (fixture.store.Controls child.ownerSession |> ok).ended
                                "adapter cleanup does not close Runtime state"

                            Expect.equal
                                (ShellWorkerStore.readState (Path.Combine(fixture.sessions, parentCommand))).status
                                "running"
                                "another Session retains its command"

                            fixture.store.Transact(fun transaction ->
                                StoreRecords.execute
                                    transaction
                                    "UPDATE calls SET payload = NULL WHERE id = @id;"
                                    [ "@id", box (CallId.toText child.launch.id) ]
                                |> ignore)
                            |> ok
                            // Persisted inspection needs no configured tool or live backend registry.
                            let observed =
                                ShellWorker.closeChild
                                    fixture.store
                                    fixture.sessions
                                    child.ownerSession
                                    CancellationToken.None
                                |> fun work -> work.GetAwaiter().GetResult()

                            Expect.equal
                                (Result.isOk observed)
                                conclusive
                                "retained identities preserve unknown ownership without invocation payloads")
                testCase "Runtime completes a child task only after its actual shell cleanup is confirmed"
                <| fun () ->
                    for conclusive in [ true; false ] do
                        withWorkerOptions 1_048_576L conclusive (fun fixture ->
                            let child = childOwner fixture
                            let command = startWorker child "exec sleep 60"
                            awaitWorkerRunning child command
                            settleOwnerTurn child
                            applyOwnerControl fixture fixture.ownerSession "hold-parent" SessionControl.Pause

                            let execution =
                                Execution(
                                    fixture.store,
                                    { context = ContextPolicy.defaults
                                      contentLimits = limits
                                      model = fun _ -> { turn = fun _ _ _ -> failtest "fixture parent is paused" }
                                      tools = []
                                      toolPublication = ToolPublicationPolicy.empty
                                      prefix = fun _ -> body "test"
                                      notify = ignore
                                      clock = now
                                      operationTimeout = TimeSpan.FromSeconds 3.
                                      inlineResultBytes = 8192L
                                      limits = ExecutionLimits.defaults },
                                    closeChild = ShellWorker.closeChild fixture.store fixture.sessions
                                )

                            try
                                let finished () =
                                    execution
                                        .Step(fixture.ownerSession, CancellationToken.None)
                                        .GetAwaiter()
                                        .GetResult()
                                    |> ignore

                                    let own =
                                        fixture.store.Transact(fun transaction ->
                                            StoreRecords.controlsIn transaction child.ownerSession)
                                        |> ok

                                    (fixture.store.PendingChildren fixture.ownerSession |> ok |> List.isEmpty)
                                    || own.paused

                                Expect.isTrue
                                    (SpinWait.SpinUntil(finished, 8000))
                                    "resource cleanup reaches a recorded outcome"

                                Expect.equal
                                    (fixture.store.PendingChildren fixture.ownerSession |> ok |> List.isEmpty)
                                    conclusive
                                    "final notification requires conclusive cleanup"

                                Expect.isFalse
                                    (fixture.store.Controls child.ownerSession |> ok).ended
                                    "completion preserves the child Session"

                                let state = ShellWorkerStore.readState (Path.Combine(fixture.sessions, command))
                                Expect.equal state.ownershipComplete conclusive "Runtime preserves adapter uncertainty"

                                Expect.isFalse
                                    (ShellWorkerProcess.workerAlive state)
                                    "the local helper exited before closure"

                                if not conclusive then
                                    let notices = fixture.store.PendingInputs child.ownerSession |> ok

                                    let texts =
                                        notices
                                        |> List.collect (fun input -> AgentContent.parts input.content)
                                        |> List.choose (function
                                            | ContentPart.Text value -> Some(ExactText.value value)
                                            | _ -> None)

                                    Expect.isTrue
                                        (texts |> List.exists (fun value -> value.Contains command))
                                        "suspension retains the unresolved handle"

                                    Expect.isFalse
                                        execution.HasPendingWork
                                        "unknown cleanup does not keep script drain active"

                                    applyOwnerControl
                                        fixture
                                        fixture.ownerSession
                                        "resume-parent"
                                        SessionControl.Resume

                                    let statuses =
                                        fixture.store.Sessions()
                                        |> ok
                                        |> List.map (fun session ->
                                            fixture.store.SessionStatus session.id |> ok |> Option.get)

                                    let accepted = Set.singleton (SessionId.toText fixture.ownerSession)

                                    Expect.isTrue
                                        (AgentHost.acceptedWorkIncomplete accepted statuses)
                                        "an accepted task with suspended descendants cannot succeed at EOF"

                                    Expect.isFalse
                                        (AgentHost.acceptedWorkIncomplete (Set.singleton "unrelated") statuses)
                                        "another conversation's suspension does not change this script's result"
                            finally
                                execution.Drain().GetAwaiter().GetResult())
                testCase "root Stop remains effective after immediate Resume and Store disposal"
                <| fun () ->
                    withWorker (fun fixture ->
                        let session = startWorker fixture "exec sleep 60"
                        awaitWorkerRunning fixture session
                        settleOwnerTurn fixture
                        applyOwnerControl fixture fixture.ownerSession "cancel-root" SessionControl.Cancel
                        applyOwnerControl fixture fixture.ownerSession "resume-root" SessionControl.Resume
                        Expect.isFalse (fixture.store.Controls fixture.ownerSession |> ok).ended "root remains open"
                        (fixture.store :> IDisposable).Dispose()
                        let state = awaitWorkerStopped fixture session
                        Expect.equal state.status "terminated" "old launch remains cancelled after Resume"
                        Expect.isTrue state.ownershipComplete "local fixture termination is conclusive"

                        Expect.stringContains
                            (state.reason |> Option.defaultValue "")
                            "launch was cancelled"
                            "retained boundary controls the old command")
                testCase "Pause keeps the command and host close terminates all owned workers"
                <| fun () ->
                    withWorker (fun fixture ->
                        let first = startWorker fixture "exec sleep 60"
                        awaitWorkerRunning fixture first
                        let child = childOwner fixture
                        let second = startWorker child "exec sleep 60"
                        awaitWorkerRunning child second
                        applyOwnerControl fixture fixture.ownerSession "pause-root" SessionControl.Pause
                        let directory = Path.Combine(fixture.sessions, first)

                        Expect.isFalse
                            (SpinWait.SpinUntil(
                                (fun () -> (ShellWorkerStore.readState directory).status <> "running"),
                                2200
                            ))
                            "Pause does not cancel existing command ownership"

                        fixture.backend.Close()
                        fixture.backend.Close()

                        for owner, session in [ fixture, first; child, second ] do
                            let state = awaitWorkerStopped owner session
                            Expect.equal state.status "terminated" "host close terminates every local command"
                            Expect.isTrue state.ownershipComplete "local process cleanup is conclusive"
                            Expect.isFalse (ShellWorkerProcess.workerAlive state) "Close joins the supervisor"

                            Expect.stringContains
                                (state.reason |> Option.defaultValue "")
                                "host connection closed"
                                "termination has its actual source"

                        let rejected =
                            fixture.backend
                                .StartAsync(
                                    CallId.derive [ "after-close" ] |> ok,
                                    fixture.root,
                                    "touch unexpected",
                                    0,
                                    CancellationToken.None
                                )
                                .GetAwaiter()
                                .GetResult()

                        match rejected with
                        | Error(ShellBackendFailure.Refused reason) ->
                            Expect.stringContains reason "closed" "closed backend rejects another launch"
                        | other -> failtestf "unexpected launch after host close: %A" other

                        Expect.isFalse
                            (File.Exists(Path.Combine(fixture.root, "unexpected")))
                            "rejected launch has no external effect")
                testCase "cleanup reaps escaped descendants after a live or exited leader"
                <| fun () ->
                    for rootExits, hostClose in [ false, false; true, false; false, true; true, true ] do
                        withWorker (fun fixture ->
                            use unrelated =
                                new Process(StartInfo = ProcessStartInfo("/bin/sleep", "60", UseShellExecute = false))

                            Expect.isTrue (unrelated.Start()) "the independent process starts"

                            try
                                let command =
                                    "/usr/bin/setsid /bin/sh -c 'trap \"\" TERM; echo $$ > escaped.pid; /bin/sh -c \"echo \\$\\$ > leaf.pid; exec sleep 60\" & wait' </dev/null >/dev/null 2>&1 & "
                                    + "while [ ! -f leaf.pid ]; do sleep 0.01; done; "
                                    + (if rootExits then "exit 0" else "wait")

                                let session = startWorker fixture command
                                // The child can publish files before its supervisor saves running state.
                                awaitWorkerRunning fixture session
                                let directory = Path.Combine(fixture.sessions, session)

                                let paths =
                                    [ "escaped.pid"; "leaf.pid" ]
                                    |> List.map (fun name -> Path.Combine(fixture.root, name))

                                Expect.isTrue
                                    (SpinWait.SpinUntil(
                                        (fun () ->
                                            paths
                                            |> List.forall (fun path ->
                                                File.Exists path && File.ReadAllText(path).Trim().Length > 0)),
                                        3000
                                    ))
                                    "escaped descendants publish their identities"

                                let descendants =
                                    paths
                                    |> List.map (fun path ->
                                        Process.GetProcessById(Int32.Parse(File.ReadAllText(path).Trim())))

                                try
                                    if rootExits then
                                        let leader = (ShellWorkerStore.readState directory).childPid.Value

                                        Expect.isTrue
                                            (SpinWait.SpinUntil(
                                                (fun () -> not (Directory.Exists(sprintf "/proc/%d" leader))),
                                                3000
                                            ))
                                            "the managed leader is already reaped"

                                    Expect.equal
                                        (ShellWorkerStore.readState directory).status
                                        "running"
                                        "escaped descendants keep command ownership open"

                                    if hostClose then
                                        fixture.backend.Close()
                                    else
                                        fixture.backend
                                            .TerminateAsync(
                                                CallId.derive [ "escaped-stop" ] |> ok,
                                                session,
                                                0,
                                                CancellationToken.None
                                            )
                                            .GetAwaiter()
                                            .GetResult()
                                        |> function
                                            | Ok _ -> ()
                                            | Error(ShellBackendFailure.Indeterminate _) ->
                                                Expect.equal
                                                    (fixture.backend.OperationState(
                                                        session,
                                                        CallId.derive [ "escaped-stop" ] |> ok
                                                    ))
                                                    ShellOperationState.Applied
                                                    "zero wait retains uncertainty after acknowledged termination"
                                            | other -> failtestf "termination was not accepted: %A" other

                                    let state = awaitWorkerStopped fixture session
                                    Expect.equal state.status "terminated" "local descendants stop after termination"

                                    Expect.isTrue
                                        state.ownershipComplete
                                        "the worker confirms its local process set ended"

                                    for descendant in descendants do
                                        Expect.isTrue (descendant.WaitForExit 2000) "escaped process exits"

                                        Expect.isFalse
                                            (Directory.Exists(sprintf "/proc/%d" descendant.Id))
                                            "adopted exit is reaped before ownership completes"

                                    Expect.isFalse unrelated.HasExited "another process family remains alive"
                                finally
                                    descendants |> List.iter (fun child -> child.Dispose())
                            finally
                                if not unrelated.HasExited then
                                    unrelated.Kill()

                                unrelated.WaitForExit())
                testCase "worker failure also drains descendants adopted during cleanup"
                <| fun () ->
                    withWorker (fun fixture ->
                        let session =
                            startWorker
                                fixture
                                "/usr/bin/setsid /bin/sh -c 'echo $$ > escaped.pid; exec sleep 60' </dev/null >/dev/null 2>&1 & wait"

                        let directory = Path.Combine(fixture.sessions, session)
                        let pidPath = Path.Combine(fixture.root, "escaped.pid")

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () -> File.Exists pidPath && File.ReadAllText(pidPath).Trim().Length > 0),
                                3000
                            ))
                            "escaped process starts before the worker failure"

                        use descendant =
                            Process.GetProcessById(Int32.Parse(File.ReadAllText(pidPath).Trim()))

                        File.WriteAllText(
                            Path.Combine(ShellWorkerStore.requestDirectory directory, "broken.json"),
                            "{"
                        )

                        let state = awaitWorkerStopped fixture session
                        Expect.equal state.status "lost" "worker failure retains uncertain command outcome"
                        Expect.isFalse state.ownershipComplete "cleanup cannot invent successful command execution"
                        Expect.isTrue (descendant.WaitForExit 2000) "failure cleanup stops the escaped descendant"

                        Expect.isFalse
                            (Directory.Exists(sprintf "/proc/%d" descendant.Id))
                            "failure cleanup reaps the adopted exit")
                testCase "host close keeps sandbox termination uncertainty"
                <| fun () ->
                    withWorkerOptions 1_048_576L false (fun fixture ->
                        let session = startWorker fixture "exec sleep 60"
                        awaitWorkerRunning fixture session
                        fixture.backend.Close()
                        let state = awaitWorkerStopped fixture session
                        Expect.equal state.status "lost" "local helper exit cannot establish remote termination"
                        Expect.isFalse state.ownershipComplete "unknown execution boundary remains unknown"
                        Expect.isFalse (ShellWorkerProcess.workerAlive state) "local helper exits"

                        Expect.stringContains
                            (state.reason |> Option.defaultValue "")
                            "host connection closed"
                            "host cleanup cause is retained")
                testCase "ended owner termination remains lost at an inconclusive sandbox boundary"
                <| fun () ->
                    withWorkerOptions 1_048_576L false (fun fixture ->
                        let session = startWorker fixture "exec sleep 60"
                        awaitWorkerRunning fixture session
                        settleOwnerTurn fixture
                        applyOwnerControl fixture fixture.ownerSession "close-root" SessionControl.Close
                        let state = awaitWorkerStopped fixture session
                        Expect.equal state.status "lost" "host termination cannot prove sandbox termination"
                        Expect.isFalse state.ownershipComplete "sandbox ownership remains unknown"

                        Expect.stringContains
                            (state.reason |> Option.defaultValue "")
                            "sandbox command termination could not be confirmed"
                            "boundary uncertainty stays explicit"

                        Expect.stringContains
                            (state.reason |> Option.defaultValue "")
                            "owning Session has ended"
                            "the owner-triggered termination reason is preserved")
                testCase "an owner ended before startup cannot launch its command"
                <| fun () ->
                    withWorkerOptions 1_048_576L false (fun fixture ->
                        settleOwnerTurn fixture
                        applyOwnerControl fixture fixture.ownerSession "close-before-start" SessionControl.Close
                        let marker = Path.Combine(fixture.root, "unexpected-launch")
                        let session = startWorker fixture "printf started > unexpected-launch"
                        let state = awaitWorkerStopped fixture session
                        Expect.isFalse (File.Exists marker) "the command never executes"
                        Expect.isNone state.childPid "no command process was started"
                        Expect.equal state.status "terminated" "a prevented launch has no unknown sandbox effect"
                        Expect.isTrue state.ownershipComplete "no command ownership was acquired"

                        Expect.stringContains
                            (state.reason |> Option.defaultValue "")
                            "owning Session has ended"
                            "startup refusal names the ended owner")
                testCase "owner read failure stops a command without claiming that its Session ended"
                <| fun () ->
                    withWorker (fun fixture ->
                        let session = startWorker fixture "exec sleep 60"
                        awaitWorkerRunning fixture session
                        settleOwnerTurn fixture
                        let database = Path.Combine(fixture.store.Directory, "agent.sqlite")
                        (fixture.store :> IDisposable).Dispose()
                        File.Move(database, database + ".unavailable")
                        let state = awaitWorkerStopped fixture session
                        Expect.equal state.status "terminated" "unreadable owner evidence stops the host command"

                        Expect.stringContains
                            (state.reason |> Option.defaultValue "")
                            "cannot verify the owning Session"
                            "the read failure remains explicit"

                        Expect.isFalse
                            ((state.reason |> Option.defaultValue "").Contains("owning Session has ended"))
                            "uncertain ownership is not reported as an ended Session") ]
          testList
              "e2e"
              [ testCase "a new host inspects a stopped command without replay"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux worker ownership test"

                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-shell-new-" + Guid.NewGuid().ToString("N"))

                    let work = Path.Combine(root, "work")
                    let data = Path.Combine(root, "store")
                    Directory.CreateDirectory work |> ignore
                    let local = LocalAuthority.tryCreate work [] |> ok
                    let authority = ShellAuthority.createHostForTests "/bin/sh" [ "-c" ] local

                    let binding =
                        { model = "fixture"
                          dialect = "test"
                          reasoningEffort = None
                          workingDirectory = work
                          tools = set [ "shell" ]
                          readScope = [ work ]
                          writeScope = [ work ] }

                    let mutable handle = None

                    let run requestId arguments =
                        use store = Store.openDirectory data |> ok

                        use mount = Shell.create workerLimits FileTools.limits limits authority store |> ok
                        let adapter = mount.adapter

                        let receipt =
                            store.AdmitMessage(
                                limits,
                                { requestId = requestId
                                  selector = "main"
                                  requestedWorkdir = None
                                  binding = binding
                                  content = body "continue" }
                            )
                            |> ok

                        let mutable turns = 0

                        let model =
                            { turn =
                                fun _ _ _ ->
                                    turns <- turns + 1

                                    Task.FromResult(
                                        CallOutcome.Returned(
                                            response (
                                                if turns = 1 then
                                                    [ ModelItem.ToolCall
                                                          { providerCallId = "native-shell"
                                                            name = "shell"
                                                            arguments = exact arguments } ]
                                                else
                                                    [ ModelItem.Text(body "observed") ]
                                            )
                                        )
                                    ) }

                        use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 15.0)

                        let execution =
                            Execution(
                                store,
                                { context = ContextPolicy.defaults
                                  contentLimits = limits
                                  model = fun _ -> model

                                  tools = [ adapter ]
                                  toolPublication = ToolContracts.publication
                                  prefix = (fun _ -> body "test")

                                  notify = ignore
                                  clock = now
                                  operationTimeout = TimeSpan.FromSeconds 10.0
                                  inlineResultBytes = 8192L

                                  limits = ExecutionLimits.defaults }
                            )

                        execution.Recover()
                        execution.RunUntilIdle(receipt.session, deadline.Token).GetAwaiter().GetResult()

                        let result =
                            store.Observations()
                            |> ok
                            |> List.choose (fun observation ->
                                match observation.outcome with
                                | Some(CallOutcome.Returned(InvocationOutput.Tool(ToolOutput.Content(Some content)))) ->
                                    Some content
                                | _ -> None)
                            |> List.last

                        let metadata =
                            AgentContent.parts result
                            |> List.head
                            |> function
                                | ContentPart.Text text -> ExactText.value text
                                | _ -> failtest "missing shell metadata"

                        use parsed = JsonDocument.Parse metadata

                        (parsed.RootElement.GetProperty("session").GetString()
                         |> Option.ofObj
                         |> Option.get),
                        (parsed.RootElement.GetProperty("command_state").GetString()
                         |> Option.ofObj
                         |> Option.get)

                    try
                        let started, _ =
                            run
                                "start"
                                (JsonSerializer.Serialize
                                    {| operation = "run"
                                       command =
                                        "printf 'launched\\n' >> launches; while IFS= read -r line; do printf '%s\\n' \"$line\" >> inputs; printf '%s\\n' \"$line\"; done"
                                       wait_ms = 200 |})

                        handle <- Some started

                        let continued, state =
                            run
                                "interact"
                                (JsonSerializer.Serialize
                                    {| operation = "interact"
                                       session = started
                                       wait_ms = 1000 |})

                        Expect.equal continued started "new host inspects the original handle"
                        Expect.equal state "terminated" "host exit stopped the old command"

                        Expect.equal
                            (File.ReadAllLines(Path.Combine(work, "launches")))
                            [| "launched" |]
                            "command launches exactly once"

                        Expect.isFalse
                            (File.Exists(Path.Combine(work, "inputs")))
                            "inspection neither restarts the command nor sends input"
                    finally
                        match handle with
                        | Some session ->
                            use store = Store.openDirectory data |> ok

                            let backend =
                                ShellWorker.Backend(
                                    Path.Combine(data, "shell-sessions"),
                                    "/bin/sh",
                                    [ "-c" ],
                                    workerLimits,
                                    store
                                )

                            backend
                                .TerminateAsync(
                                    CallId.derive [ "cleanup" ] |> ok,
                                    session,
                                    3000,
                                    CancellationToken.None
                                )
                                .GetAwaiter()
                                .GetResult()
                            |> ignore
                        | None -> ()

                        Directory.Delete(root, true) ] ]
