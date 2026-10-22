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

let private owner =
    { principal = "owner"
      channel = "test"
      origin = InputOrigin.Principal }

let private delegateDeclaration =
    { name = "delegate"
      description = "delegate"
      inputSchema = exact "{}"
      contractKey = "delegate" }

let private claimOwnerTurn (store: Store) session tools =
    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch, None) |> ok
    | None -> ()

    let current = store.Session session |> ok |> Option.get
    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    store.ClaimTurn(
        { session = session
          purpose = ModelPurpose.Respond
          binding = current.binding
          prefix = body "test"
          prefixDigest = "test"
          tools = tools
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes
          inputs = inputs |> List.map _.id },
        "fixture",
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
      turn: Attempt }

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
                  source = owner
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
            if Directory.Exists sessions then
                for directory in Directory.EnumerateDirectories sessions do
                    let state = ShellWorkerStore.readState directory

                    // Kill the fixture's process group even if the test deliberately lost its worker.
                    state.childPid
                    |> Option.iter (fun pid -> ShellWorkerProcess.signalGroup pid 9 |> ignore)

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
            (fun _ _ -> Ok("delegate", ReplayPolicy.Repeatable, None)),
            now ()
        )
        |> ok

    let call = calls |> List.exactlyOne
    let _, attempt = fixture.store.ClaimCall(limits, call.id, now ()) |> ok

    let child =
        fixture.store.StartChild(
            limits,
            call.id,
            { objective = exact "Run a command."
              inputs = body "Selected context."
              binding = call.binding
              requiredChecks = Set.empty
              goal = false
              deadline = None }
        )
        |> ok

    fixture.store.CompleteCall(
        limits,
        attempt.id,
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
                        worker.StandardInput.Dispose()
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
                            startWorker fixture "dd bs=1 count=1 of=received status=none; exec sleep 60"

                        let action, bytes = fillInput backend session
                        let requests = ShellWorkerStore.requestDirectory (Path.Combine(sessions, session))
                        let requestCount = Directory.GetFiles(requests).Length
                        let state = ShellWorkerStore.readState (Path.Combine(sessions, session))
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
                            "recovery does not enqueue the operation again")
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
                                    (fixture.store.AdvanceChildren(limits, now (), (fun _ _ -> Error "No checks"))
                                     |> ok)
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
                testCase "root cancellation and closing the Store leave an open owner running"
                <| fun () ->
                    withWorker (fun fixture ->
                        let session = startWorker fixture "exec sleep 60"
                        awaitWorkerRunning fixture session
                        settleOwnerTurn fixture
                        applyOwnerControl fixture fixture.ownerSession "cancel-root" SessionControl.Cancel
                        Expect.isFalse (fixture.store.Controls fixture.ownerSession |> ok).ended "root remains open"
                        (fixture.store :> IDisposable).Dispose()
                        let directory = Path.Combine(fixture.sessions, session)

                        Expect.isFalse
                            (SpinWait.SpinUntil(
                                (fun () ->
                                    let state = ShellWorkerStore.readState directory
                                    state.status <> "running" || not (ShellWorkerProcess.workerAlive state)),
                                2200
                            ))
                            "the independent owner reader survives backend Store disposal and root cancel")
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
              [ testCase "a new runtime reconnects and sends each interaction once"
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

                        let adapter =
                            Shell.create workerLimits FileTools.limits limits authority store |> ok |> fst

                        let receipt =
                            store.AdmitMessage(
                                limits,
                                { requestId = requestId
                                  selector = "main"
                                  requestedWorkdir = None
                                  source =
                                    { principal = "owner"
                                      channel = "test"
                                      origin = InputOrigin.Principal }
                                  binding = binding
                                  content = body "continue" }
                            )
                            |> ok

                        let mutable turns = 0

                        let model =
                            { adapter = "shell-fixture"
                              turn =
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
                                  compactionModel = None
                                  tools = [ adapter ]
                                  toolPublication = BuiltinTools.publication
                                  prefix = (fun _ -> body "test")
                                  presentation = fun _ -> None
                                  reply = (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                  notify = ignore
                                  clock = now
                                  attemptTimeout = TimeSpan.FromSeconds 10.0
                                  inlineResultBytes = 8192L
                                  resultWindow = TimeSpan.FromSeconds 5.0
                                  limits = ExecutionLimits.defaults }
                            )

                        execution.Recover()
                        execution.RunUntilIdle(receipt.session, deadline.Token).GetAwaiter().GetResult()

                        let result =
                            store.Attempts()
                            |> ok
                            |> List.choose (fun attempt ->
                                match attempt.outcome with
                                | Some(CallOutcome.Returned(AttemptOutput.Content(Some content))) -> Some content
                                | _ -> None)
                            |> List.last

                        let metadata =
                            AgentContent.parts result
                            |> List.head
                            |> function
                                | ContentPart.Text text -> ExactText.value text
                                | _ -> failtest "missing shell metadata"

                        use parsed = JsonDocument.Parse metadata

                        parsed.RootElement.GetProperty("session").GetString()
                        |> Option.ofObj
                        |> Option.get

                    try
                        let started =
                            run
                                "start"
                                (JsonSerializer.Serialize
                                    {| operation = "run"
                                       command =
                                        "printf 'launched\\n' >> launches; while IFS= read -r line; do printf '%s\\n' \"$line\" >> inputs; printf '%s\\n' \"$line\"; done"
                                       wait_ms = 200 |})

                        handle <- Some started

                        let continued =
                            run
                                "interact"
                                (JsonSerializer.Serialize
                                    {| operation = "interact"
                                       session = started
                                       input = "once\n"
                                       wait_ms = 1000 |})

                        Expect.equal continued started "restart reconnects to the original process"

                        Expect.equal
                            (File.ReadAllLines(Path.Combine(work, "launches")))
                            [| "launched" |]
                            "command launches exactly once"

                        Expect.equal
                            (File.ReadAllLines(Path.Combine(work, "inputs")))
                            [| "once" |]
                            "interaction is delivered once"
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

                        Directory.Delete(root, true)
                testCase "portable backup refuses an uncommitted zero-output effect and paused restore never repeats it"
                <| fun () ->
                    if not (OperatingSystem.IsLinux()) then
                        skiptest "Linux shell worker test"

                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-shell-backup-" + Guid.NewGuid().ToString("N"))

                    try
                        let source = Path.Combine(root, "source")
                        let work = Path.Combine(root, "work")
                        Directory.CreateDirectory work |> ignore
                        AgentDirectory.installDefaults source
                        Directory.CreateDirectory(Path.Combine(source, "notes")) |> ignore
                        let data = Path.Combine(source, "store")
                        let local = LocalAuthority.tryCreate work [] |> ok
                        let authority = ShellAuthority.createHostForTests "/bin/sh" [ "-c" ] local

                        let create store =
                            Shell.create workerLimits FileTools.limits limits authority store |> ok |> fst

                        let binding =
                            { model = "fixture"
                              dialect = "test"
                              reasoningEffort = None
                              workingDirectory = work
                              tools = set [ "shell" ]
                              readScope = [ work ]
                              writeScope = [ work ] }

                        let context (call: Call) (attempt: Attempt) =
                            { session = call.session
                              binding = call.binding
                              callId = call.id
                              attemptId = attempt.id
                              kind = attempt.kind
                              deadline = Instant Int64.MaxValue
                              stream = ignore
                              observeUsage = ignore }

                        let request =
                            { name = "shell"
                              providerCallId = "once"
                              arguments =
                                exact """{"operation":"run","command":"printf x >> launches","wait_ms":5000}""" }

                        let archive = Path.Combine(root, "runtime-snapshot")

                        let call =
                            use store = Store.openDirectory data |> ok
                            let adapter = create store

                            let admitted =
                                store.AdmitMessage(
                                    limits,
                                    { requestId = "start"
                                      selector = "main"
                                      requestedWorkdir = None
                                      source =
                                        { principal = "owner"
                                          channel = "test"
                                          origin = InputOrigin.Principal }
                                      binding = binding
                                      content = body "Run once." }
                                )
                                |> ok

                            let inputs = store.PendingInputs admitted.session |> ok

                            let turn: TurnRequest =
                                { session = admitted.session
                                  purpose = ModelPurpose.Respond
                                  binding = binding
                                  prefix = body "test"
                                  prefixDigest = "test"
                                  tools = [ adapter.declaration ]
                                  conversation = Transcript.appendInputs [] inputs
                                  envelopes = []
                                  inputs = inputs |> List.map _.id }

                            let _, attempt = store.ClaimTurn(turn, "fixture", now ()) |> ok

                            let _, calls, _ =
                                store.CommitTurn(
                                    limits,
                                    attempt.id,
                                    response [ ModelItem.ToolCall request ],
                                    adapter.bind,
                                    now ()
                                )
                                |> ok

                            let call = calls |> List.exactlyOne
                            let _, attempt = store.ClaimCall(limits, call.id, now ()) |> ok

                            let outcome =
                                adapter.execute
                                    (context call attempt)
                                    (ToolRequest.ofNative request)
                                    CancellationToken.None
                                |> fun running -> running.GetAwaiter().GetResult()

                            match outcome with
                            | CallOutcome.Returned _ -> ()
                            | other -> failtestf "Initial execution failed: %A" other

                            let shellDirectory =
                                Path.Combine(data, "shell-sessions", ShellWorker.deriveSession call.id)

                            let state = ShellWorkerStore.readState shellDirectory
                            Expect.equal state.status "exited" "external command has finished"
                            Expect.isTrue state.ownershipComplete "worker has completed process ownership"
                            Expect.equal state.capturedBytes 0L "no output can mask the uncommitted effect"

                            // Simulate interruption after external completion but before its Attempt commits.
                            // The low-level Runtime snapshot has no App shell preflight or worker records.
                            Backup.create store (Path.Combine(source, "notes")) archive |> ok
                            call

                        let marker = Path.Combine(work, "launches")
                        Expect.equal (File.ReadAllText marker) "x" "initial launch runs once"

                        Expect.isError
                            (Maintenance.backup source (Path.Combine(root, "unconfirmed-backup")))
                            "portable backup requires the Runtime outcome even with no output"

                        do
                            use store = Store.openDirectory data |> ok
                            store.AbandonRunning(limits, now ()) |> ok

                            store.ApplyControl(
                                limits,
                                call.session,
                                "narrow-before-reconcile",
                                { principal = "owner"
                                  channel = "test"
                                  origin = InputOrigin.Principal },
                                SessionControl.Bind
                                    { BindingChange.empty with
                                        writeScope = Some [] },
                                now ()
                            )
                            |> ok
                            |> ignore

                            Expect.isEmpty
                                (store.Session call.session |> ok |> Option.get).binding.writeScope
                                "the current Session no longer permits shell execution"

                        Expect.isError
                            (Maintenance.backup source (Path.Combine(root, "blocked-backup")))
                            "blocked effects also prevent a portable backup"

                        do
                            use store = Store.openDirectory data |> ok
                            let adapter = create store

                            let _, attempt =
                                store.ClaimReconciliation(call.id, call.adapterFingerprint, now ()) |> ok

                            let outcome =
                                adapter.reconcile.Value
                                    (context call attempt)
                                    (ToolRequest.ofNative request)
                                    CancellationToken.None
                                |> fun running -> running.GetAwaiter().GetResult()

                            match outcome with
                            | CallOutcome.Returned _ -> ()
                            | other ->
                                failtestf "The original shell result must reconcile after scope narrows: %A" other

                            store.CompleteCall(limits, attempt.id, outcome, now ()) |> ok |> ignore

                        Maintenance.backup source (Path.Combine(root, "confirmed-backup")) |> ok
                        let destination = Path.Combine(root, "restored")
                        Backup.restore limits archive destination |> ok

                        use restored = Store.openDirectory (Path.Combine(destination, "store")) |> ok
                        let adapter = create restored
                        Expect.isTrue (restored.Controls call.session |> ok).paused "restore starts paused"

                        let model =
                            { adapter = "fixture"
                              turn = fun _ _ _ -> failtest "Paused recovery must not request a model turn." }

                        let execution =
                            new Execution(
                                restored,
                                { context = ContextPolicy.defaults
                                  contentLimits = limits
                                  model = fun _ -> model
                                  compactionModel = None
                                  tools = [ adapter ]
                                  toolPublication = BuiltinTools.publication
                                  prefix = fun _ -> body "test"
                                  presentation = fun _ -> None
                                  reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
                                  notify = ignore
                                  clock = now
                                  attemptTimeout = TimeSpan.FromSeconds 10.
                                  inlineResultBytes = 8192L
                                  resultWindow = TimeSpan.Zero
                                  limits = ExecutionLimits.defaults }
                            )

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                        execution.Recover()
                        execution.RunUntilIdle(call.session, timeout.Token).GetAwaiter().GetResult()

                        Expect.equal
                            (File.ReadAllText marker)
                            "x"
                            "missing worker evidence never authorizes another launch"

                        Expect.equal (restored.CallState call.id |> ok) "blocked" "unknown result requires evidence"

                        Expect.isFalse
                            (Directory.Exists(
                                Path.Combine(destination, "store", "shell-sessions", ShellWorker.deriveSession call.id)
                            ))
                            "reconciliation does not recreate a missing worker"
                    finally
                        if Directory.Exists root then
                            Directory.Delete(root, true) ] ]
