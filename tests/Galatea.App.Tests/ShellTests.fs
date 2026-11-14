module Galatea.App.ShellTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.Fixtures
open Galatea.Core
open Galatea.Runtime

let private workerLimits =
    { ShellLimits.defaults with
        bufferedOutputBytes = 1_048_576L
        waitMilliseconds = 5000
        sessions = 8 }

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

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
        { facts =
            { session = session
              purpose = ModelPurpose.Respond
              imageDetailPolicy = ImageDetailPolicy.PerImage
              binding = current.binding
              prefix = body "test"
              prefixDigest = "test"
              tools = tools
              inputs = inputs |> List.map _.id }
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes },
        now ()
    )
    |> ok

type private Fixture =
    { root: string
      commands: ShellCommands
      store: Store
      ownerSession: SessionId
      launch: Call
      turn: CallObservation }

let private plan terminationIsConclusive workingDirectory command =
    Ok
        { program = "/bin/sh"
          arguments = [ "-c"; command ]
          hostWorkingDirectory = workingDirectory
          terminationIsConclusive = terminationIsConclusive }

let private withOptions maximumOutput terminationIsConclusive test =
    withDirectory "galatea-shell-control-" (fun root ->
        task {
            use store = Store.openDirectory (Path.Combine(root, "store")) |> ok

            let binding =
                { model = "fixture"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = root
                  tools = set [ "shell"; "delegate" ] }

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
                { workerLimits with
                    bufferedOutputBytes = maximumOutput
                    observationBytes = int (min 65_536L maximumOutput)
                    waitMilliseconds = 5000 }

            let commands =
                ShellCommands(plan terminationIsConclusive, bounds, store.CallOwnerStopped)

            use _changes = store.Changed.Subscribe(fun () -> commands.Signal())

            try
                return!
                    test
                        { root = root
                          commands = commands
                          store = store
                          ownerSession = admitted.session
                          launch = launch
                          turn = turn }
            finally
                try
                    commands.Close()
                with _ ->
                    () // A test can leave a deliberately unconfirmed command.
        })

let private withCommands test = withOptions 1_048_576L true test

let private shellTest name test =
    testCaseTask name (fun () -> withCommands test)

let private optionsTest maximumOutput conclusive name test =
    testCaseTask name (fun () -> withOptions maximumOutput conclusive test)

let private eachOptions items maximumOutput conclusive name test =
    testCaseTask name (fun () ->
        task {
            for item in items do
                do! withOptions maximumOutput (conclusive item) (test item)
        })

let private eachCommands items name test =
    eachOptions items 1_048_576L (fun _ -> true) name test

let private start fixture command =
    fixture.commands.Start(fixture.ownerSession, fixture.launch.id, fixture.root, command, 200, CancellationToken.None)

let private startSession fixture command =
    task {
        let! started = start fixture command
        return (ok started).session
    }

/// Start without waiting. Callers delay their command output so the first observation stays empty.
let private startQuiet fixture command =
    task {
        let! started =
            fixture.commands.Start(
                fixture.ownerSession,
                fixture.launch.id,
                fixture.root,
                command,
                0,
                CancellationToken.None
            )

        return ok started
    }

/// Poll without input or waiting. Each call consumes the next unread output.
let private poll fixture session =
    task {
        let! snapshot = fixture.commands.Interact(session, None, false, 0, CancellationToken.None)
        return ok snapshot
    }

let private terminate fixture session waitMs =
    fixture.commands.Terminate(session, waitMs, CancellationToken.None)

let private awaitStopped fixture session =
    task {
        let mutable last = None

        do!
            Galatea.TestSupport.waitUntil
                (TimeSpan.FromSeconds 8.)
                (fun () ->
                    task {
                        let! snapshot = poll fixture session
                        last <- Some snapshot
                        return snapshot.commandState <> ShellCommandState.Running
                    })
                "the command stops"

        return last.Value
    }

let private alive pid =
    try
        use candidate = Process.GetProcessById pid
        not candidate.HasExited
    with :? ArgumentException ->
        false

let private awaitPid root name =
    task {
        let path = Path.Combine(root, name)

        let! ready =
            Galatea.TestSupport.TestWait.Until(
                (fun () -> File.Exists path && File.ReadAllText(path).Trim().Length > 0),
                5000
            )

        Expect.isTrue ready "the command publishes its process identity"
        return Int32.Parse(File.ReadAllText(path).Trim())
    }

let private recordPid name command = $"echo $$ > {name}; {command}"

let private childOwner (fixture: Fixture) =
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
            { definition = exact "Run a command."
              inputs = body "Selected context."
              binding = call.binding
              goal = false }
        )
        |> ok

    fixture.store.CompleteTool(limits, observation.id, CallOutcome.Returned(Some(body "pending child")), now ())
    |> ok
    |> ignore

    let launch, turn = claimOwnerTurn fixture.store child []

    { fixture with
        ownerSession = child
        launch = launch
        turn = turn }

let private applyOwnerControl fixture session id control =
    fixture.store.ApplyControl(limits, session, id, InputSource.User, control, now ())
    |> ok
    |> ignore

let private settleOwnerTurn fixture =
    fixture.store.CommitTurn(limits, fixture.turn.id, response [], (fun _ _ -> Error "No tools"), now ())
    |> ok
    |> ignore

    Expect.equal (fixture.store.CallState fixture.launch.id |> ok) CallState.Settled "launch Call is already settled"

let private isRunning (fixture: Fixture) session =
    task {
        let! snapshot = poll fixture session
        return snapshot.commandState = ShellCommandState.Running
    }

let tests =
    testList
        "shell"
        [ testList
              "integration"
              [ eachOptions
                    [ true; false ]
                    16L
                    id
                    "termination closes full output pipes and preserves captured bytes"
                    (fun conclusive fixture ->
                        task {
                            let! started = startQuiet fixture "sleep 0.5; printf 1234567890123456more; exec sleep 60"

                            let session = started.session
                            do! Task.Delay 1500
                            let! stopped = terminate fixture session 3000

                            let! snapshot =
                                if conclusive then
                                    Task.FromResult(ok stopped)
                                else
                                    match stopped with
                                    | Error(CommandFailure.Indeterminate _) -> poll fixture session
                                    | result ->
                                        failtestf "unconfirmed sandbox termination must stay unknown: %A" result

                            if conclusive then
                                Expect.equal
                                    (Utf8.decode (Array.append started.output snapshot.output))
                                    "1234567890123456"
                                    "captured output remains available"

                            Expect.equal
                                snapshot.ownershipComplete
                                conclusive
                                "sandbox boundary still governs ownership"

                            match snapshot.captureState with
                            | ShellCaptureState.Incomplete(offset, reason) ->
                                Expect.equal offset snapshot.outputEnd "the gap starts after the captured bytes"

                                Expect.stringContains
                                    reason
                                    "unread buffer limit"
                                    "the discarded pipe tail has its reason"
                            | state -> failtestf "discarded pipe tail must be reported after captured bytes: %A" state
                        })
                optionsTest 16L true "full output keeps backpressure until it is consumed" (fun fixture ->
                    task {
                        let! started =
                            startQuiet fixture "sleep 0.5; printf 12345678901234567890123456789012; exec sleep 60"

                        let session = started.session
                        do! Task.Delay 1500
                        let output = Text.StringBuilder(Utf8.decode started.output)
                        let! first = poll fixture session
                        output.Append(Utf8.decode first.output) |> ignore
                        Expect.equal first.commandState ShellCommandState.Running "the command still runs"

                        do!
                            Galatea.TestSupport.waitUntil
                                (TimeSpan.FromSeconds 3.)
                                (fun () ->
                                    task {
                                        let! next = poll fixture session
                                        output.Append(Utf8.decode next.output) |> ignore
                                        return next.outputEnd >= 32L
                                    })
                                "consumption resumes capture"

                        Expect.equal (output.ToString()) "12345678901234567890123456789012" "no byte was dropped"
                        let! final = poll fixture session
                        Expect.equal final.captureState ShellCaptureState.Complete "capture is complete"
                        let! stopped = terminate fixture session 3000
                        ok stopped |> ignore
                    })
                optionsTest
                    16L
                    false
                    "a natural exit keeps its state while full output capture is released"
                    (fun fixture ->
                        task {
                            let! started = startQuiet fixture "sleep 0.5; printf 1234567890123456more"
                            let session = started.session
                            do! Task.Delay 2500
                            let! closed = fixture.commands.CloseOwner(fixture.ownerSession, CancellationToken.None)
                            Expect.equal closed (Ok()) "an observed natural exit retains conclusive ownership"
                            let! snapshot = poll fixture session

                            match snapshot.commandState with
                            | ShellCommandState.Exited 0 -> ()
                            | state -> failtestf "the natural exit must remain: %A" state

                            Expect.equal
                                (Utf8.decode (Array.append started.output snapshot.output))
                                "1234567890123456"
                                "captured bytes remain available"

                            Expect.isTrue snapshot.ownershipComplete "ownership is complete"

                            match snapshot.captureState with
                            | ShellCaptureState.Incomplete(offset, _) when offset = snapshot.outputEnd -> ()
                            | state -> failtestf "discarded pipe tail must retain its capture boundary: %A" state
                        })
                shellTest "termination interrupts a blocked input write" (fun fixture ->
                    task {
                        let! session = startSession fixture "dd bs=1 count=1 of=received status=none; exec sleep 60"
                        let bytes = Some(Array.create 65_536 65uy)
                        let mutable blocked = None
                        let mutable index = 0

                        while blocked.IsNone && index < 32 do
                            let pending =
                                fixture.commands.Interact(session, bytes, false, 0, CancellationToken.None)

                            let! completed = Galatea.TestSupport.TestWait.ForTask(pending, 500)

                            if not completed then
                                blocked <- Some pending

                            index <- index + 1

                        let blocked =
                            blocked |> Option.defaultWith (fun () -> failtest "fixture stdin did not fill")

                        Expect.isTrue (File.Exists(Path.Combine(fixture.root, "received"))) "command consumed input"
                        let! stopped = terminate fixture session 3000
                        let snapshot = ok stopped

                        match snapshot.commandState with
                        | ShellCommandState.Terminated _ -> ()
                        | state -> failtestf "termination must complete: %A" state

                        Expect.isTrue snapshot.ownershipComplete "all owned fixture processes stopped"
                        let! finished = Galatea.TestSupport.TestWait.ForTask(blocked, 5000)
                        Expect.isTrue finished "the blocked write ends"

                        match blocked.Result with
                        | Error(CommandFailure.Indeterminate _) -> ()
                        | result -> failtestf "partially delivered input must stay indeterminate: %A" result
                    })
                shellTest "input after EOF is refused" (fun fixture ->
                    task {
                        let! session = startSession fixture "cat > received"

                        let! first =
                            fixture.commands.Interact(session, Some [| 65uy |], true, 1000, CancellationToken.None)

                        Expect.isTrue (ok first).inputClosed "EOF closes input"

                        match!
                            fixture.commands.Interact(session, Some [| 66uy |], false, 0, CancellationToken.None)
                        with
                        | Error(CommandFailure.Refused reason) ->
                            Expect.equal reason "shell session input is closed" "closed input refuses more bytes"
                        | other -> failtestf "input after EOF must be refused: %A" other

                        let! _ = awaitStopped fixture session

                        Expect.equal
                            (File.ReadAllText(Path.Combine(fixture.root, "received")))
                            "A"
                            "only the first input arrived"
                    })
                eachCommands
                    [ "child-complete"; "child-cancel"; "parent-cancel"; "root-close" ]
                    "ended owners stop settled shell launches without another model input"
                    (fun transition fixture ->
                        task {
                            let commandOwner =
                                if transition = "root-close" then
                                    fixture
                                else
                                    childOwner fixture

                            let! session = startSession commandOwner "exec sleep 60"
                            settleOwnerTurn commandOwner
                            let! running = isRunning commandOwner session
                            Expect.isTrue running "the command runs before its owner ends"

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
                            | _ -> failtest "unknown fixture transition"

                            let! state = awaitStopped commandOwner session

                            match state.commandState with
                            | ShellCommandState.Terminated _ -> ()
                            | other -> failtestf "%s must terminate the host fixture: %A" transition other

                            Expect.isTrue state.ownershipComplete "conclusive boundary confirms termination"
                        })
                eachOptions
                    [ true; false ]
                    1_048_576L
                    id
                    "child cleanup stops its owned commands and preserves other Sessions"
                    (fun conclusive fixture ->
                        task {
                            let! parentCommand = startSession fixture "exec sleep 60"
                            let child = childOwner fixture
                            let! childCommand = startSession child "exec sleep 60"
                            settleOwnerTurn child
                            let! result = fixture.commands.CloseOwner(child.ownerSession, CancellationToken.None)
                            let! state = poll fixture childCommand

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
                                (fixture.store.Controls child.ownerSession |> ok |> ControlState.ended)
                                "adapter cleanup does not close Runtime state"

                            let! parentState = poll fixture parentCommand

                            Expect.equal
                                parentState.commandState
                                ShellCommandState.Running
                                "another Session retains its command"

                            let! again = fixture.commands.CloseOwner(child.ownerSession, CancellationToken.None)
                            Expect.equal (Result.isOk again) conclusive "a repeated cleanup reports the same state"
                        })
                eachOptions
                    [ true; false ]
                    1_048_576L
                    id
                    "Runtime completes a child task only after its actual shell cleanup is confirmed"
                    (fun conclusive fixture ->
                        task {
                            let child = childOwner fixture
                            let! command = startSession child "exec sleep 60"
                            settleOwnerTurn child
                            applyOwnerControl fixture fixture.ownerSession "hold-parent" SessionControl.Pause

                            let execution =
                                Execution(
                                    fixture.store,
                                    { context = ContextPolicy.defaults
                                      contentLimits = limits
                                      model =
                                        fun _ ->
                                            { imageDetailPolicy = ImageDetailPolicy.PerImage
                                              turn = fun _ _ _ -> failtest "fixture parent is paused" }
                                      tools = []
                                      prefix = fun _ -> Ok(body "test")
                                      notify = ignore
                                      clock = now
                                      operationTimeout = TimeSpan.FromSeconds 3.
                                      inlineResultBytes = 8192L
                                      limits = ExecutionLimits.defaults },
                                    closeChild = fun session ct -> fixture.commands.CloseOwner(session, ct)
                                )

                            return!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let finished () =
                                                task {
                                                    let! _ =
                                                        execution.Step(fixture.ownerSession, CancellationToken.None)

                                                    let own =
                                                        fixture.store.Transact(fun tx ->
                                                            StoreRecords.controlsIn tx child.ownerSession)
                                                        |> ok

                                                    return
                                                        (fixture.store.PendingChildren fixture.ownerSession
                                                         |> ok
                                                         |> List.isEmpty)
                                                        || own.paused
                                                }

                                            do!
                                                Galatea.TestSupport.waitUntil
                                                    (TimeSpan.FromSeconds 8.)
                                                    finished
                                                    "resource cleanup reaches a recorded outcome"

                                            Expect.equal
                                                (fixture.store.PendingChildren fixture.ownerSession
                                                 |> ok
                                                 |> List.isEmpty)
                                                conclusive
                                                "final notification requires conclusive cleanup"

                                            Expect.isFalse
                                                (fixture.store.Controls child.ownerSession |> ok |> ControlState.ended)
                                                "completion preserves the child Session"

                                            let! state = poll fixture command

                                            Expect.equal
                                                state.ownershipComplete
                                                conclusive
                                                "Runtime preserves adapter uncertainty"

                                            if not conclusive then
                                                let texts =
                                                    fixture.store.PendingInputs child.ownerSession
                                                    |> ok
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
                                                    |> List.map (fun s ->
                                                        fixture.store.SessionStatus s.id |> ok |> Option.get)

                                                let accepted = Set.singleton (SessionId.toText fixture.ownerSession)

                                                Expect.isTrue
                                                    (AgentHost.acceptedWorkIncomplete accepted statuses)
                                                    "an accepted task with suspended descendants cannot succeed at EOF"

                                                Expect.isFalse
                                                    (AgentHost.acceptedWorkIncomplete
                                                        (Set.singleton "unrelated")
                                                        statuses)
                                                    "another conversation's suspension does not change this script's result"
                                        })
                                    (fun () -> execution.Drain())
                        })
                shellTest "root Stop remains effective after immediate Resume" (fun fixture ->
                    task {
                        let! session = startSession fixture "exec sleep 60"
                        settleOwnerTurn fixture
                        applyOwnerControl fixture fixture.ownerSession "cancel-root" SessionControl.Cancel
                        applyOwnerControl fixture fixture.ownerSession "resume-root" SessionControl.Resume

                        Expect.isFalse
                            (fixture.store.Controls fixture.ownerSession |> ok |> ControlState.ended)
                            "root remains open"

                        let! state = awaitStopped fixture session

                        match state.commandState with
                        | ShellCommandState.Terminated _ -> ()
                        | other -> failtestf "old launch remains cancelled after Resume: %A" other

                        Expect.isTrue state.ownershipComplete "local fixture termination is conclusive"
                    })
                shellTest "Pause keeps the command and host close terminates all owned commands" (fun fixture ->
                    task {
                        let! first = startSession fixture (recordPid "first.pid" "exec sleep 60")
                        let child = childOwner fixture
                        let! second = startSession child (recordPid "second.pid" "exec sleep 60")
                        let! firstPid = awaitPid fixture.root "first.pid"
                        let! secondPid = awaitPid fixture.root "second.pid"
                        applyOwnerControl fixture fixture.ownerSession "pause-root" SessionControl.Pause
                        do! Task.Delay 500
                        let! firstRunning = isRunning fixture first
                        Expect.isTrue firstRunning "Pause does not cancel existing command ownership"
                        let! secondRunning = isRunning fixture second
                        Expect.isTrue secondRunning "Pause does not cancel a child command"
                        fixture.commands.Close()
                        fixture.commands.Close()

                        for pid in [ firstPid; secondPid ] do
                            Expect.isFalse (alive pid) "host close terminates every command process"

                        let! rejected =
                            fixture.commands.Start(
                                fixture.ownerSession,
                                CallId.derive [ "after-close" ] |> ok,
                                fixture.root,
                                "touch unexpected",
                                0,
                                CancellationToken.None
                            )

                        match rejected with
                        | Error(CommandFailure.Refused reason) ->
                            Expect.stringContains reason "closed" "closed backend rejects another launch"
                        | other -> failtestf "unexpected launch after host close: %A" other

                        Expect.isFalse
                            (File.Exists(Path.Combine(fixture.root, "unexpected")))
                            "rejected launch has no external effect"
                    })
                testCaseTask "cleanup reaps escaped descendants after a live or exited leader" (fun () ->
                    task {
                        if not (OperatingSystem.IsLinux()) then
                            skiptest "Linux process owner test"

                        for rootExits, hostClose in [ false, false; true, false; false, true ] do
                            do!
                                withCommands (fun fixture ->
                                    task {
                                        use unrelated =
                                            new Process(
                                                StartInfo =
                                                    ProcessStartInfo("/bin/sleep", "60", UseShellExecute = false)
                                            )

                                        Expect.isTrue (unrelated.Start()) "the independent process starts"

                                        do!
                                            Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let command =
                                                            "/usr/bin/setsid /bin/sh -c 'trap \"\" TERM; echo $$ > escaped.pid; /bin/sh -c \"echo \\$\\$ > leaf.pid; exec sleep 60\" & wait' </dev/null >/dev/null 2>&1 & "
                                                            + "while [ ! -f leaf.pid ]; do sleep 0.01; done; "
                                                            + (if rootExits then "exit 0" else "wait")

                                                        let! session = startSession fixture command
                                                        let! escaped = awaitPid fixture.root "escaped.pid"
                                                        let! leaf = awaitPid fixture.root "leaf.pid"

                                                        let reaped pid =
                                                            not (alive pid) && not (Directory.Exists $"/proc/{pid}")

                                                        if rootExits then
                                                            let! stopped = awaitStopped fixture session

                                                            match stopped.commandState with
                                                            | ShellCommandState.Exited 0 -> ()
                                                            | other ->
                                                                failtestf
                                                                    "the main process exit is natural: %A"
                                                                    other
                                                        elif hostClose then
                                                            fixture.commands.Close()
                                                        else
                                                            let! stopped = terminate fixture session 5000

                                                            match (ok stopped).commandState with
                                                            | ShellCommandState.Terminated _ -> ()
                                                            | other ->
                                                                failtestf "termination must complete: %A" other

                                                        for pid in [ escaped; leaf ] do
                                                            let waited = Stopwatch.StartNew()

                                                            while not (reaped pid)
                                                                  && waited.Elapsed < TimeSpan.FromSeconds 2. do
                                                                do! Task.Delay 20

                                                            Expect.isTrue
                                                                (reaped pid)
                                                                "escaped process exits and is reaped"

                                                        Expect.isFalse
                                                            unrelated.HasExited
                                                            "another process family remains alive"
                                                    })
                                                (fun () ->
                                                    task {
                                                        if not unrelated.HasExited then
                                                            unrelated.Kill()

                                                        return! Galatea.TestSupport.TestWait.Exit unrelated
                                                    })
                                    })
                    })
                optionsTest 1_048_576L false "host close keeps sandbox termination uncertainty" (fun fixture ->
                    task {
                        let! session = startSession fixture (recordPid "command.pid" "exec sleep 60")
                        let! pid = awaitPid fixture.root "command.pid"

                        let pending =
                            fixture.commands.Interact(session, None, false, 5000, CancellationToken.None)

                        let! doneEarly = Galatea.TestSupport.TestWait.ForTask(pending, 300)
                        Expect.isFalse doneEarly "the command is still running"
                        fixture.commands.Close()
                        let! result = pending
                        let state = ok result

                        match state.commandState with
                        | ShellCommandState.Lost reason ->
                            Expect.stringContains
                                reason
                                "sandbox command termination could not be confirmed"
                                "boundary uncertainty stays explicit"
                        | other -> failtestf "local exit cannot establish remote termination: %A" other

                        Expect.isFalse state.ownershipComplete "unknown execution boundary remains unknown"
                        Expect.isFalse (alive pid) "the local process exits"
                    })
                optionsTest
                    1_048_576L
                    false
                    "ended owner termination remains lost at an inconclusive sandbox boundary"
                    (fun fixture ->
                        task {
                            let! session = startSession fixture "exec sleep 60"
                            settleOwnerTurn fixture
                            applyOwnerControl fixture fixture.ownerSession "close-root" SessionControl.Close
                            let! state = awaitStopped fixture session

                            match state.commandState with
                            | ShellCommandState.Lost reason ->
                                Expect.stringContains
                                    reason
                                    "sandbox command termination could not be confirmed"
                                    "boundary uncertainty stays explicit"

                                Expect.stringContains
                                    reason
                                    "owning Session has ended"
                                    "the owner-triggered termination reason is preserved"
                            | other -> failtestf "host termination cannot prove sandbox termination: %A" other

                            Expect.isFalse state.ownershipComplete "sandbox ownership remains unknown"
                        })
                optionsTest 1_048_576L false "an owner ended before startup cannot launch its command" (fun fixture ->
                    task {
                        settleOwnerTurn fixture
                        applyOwnerControl fixture fixture.ownerSession "close-before-start" SessionControl.Close
                        let marker = Path.Combine(fixture.root, "unexpected-launch")

                        match! start fixture "printf started > unexpected-launch" with
                        | Error(CommandFailure.Refused reason) ->
                            Expect.stringContains
                                reason
                                "owning Session has ended"
                                "startup refusal names the ended owner"
                        | other -> failtestf "an ended owner must not launch: %A" other

                        do! Task.Delay 200
                        Expect.isFalse (File.Exists marker) "the command never executes"
                    })
                optionsTest
                    1_048_576L
                    false
                    "owner read failure stops a command without claiming that its Session ended"
                    (fun fixture ->
                        task {
                            let! session = startSession fixture "exec sleep 60"
                            settleOwnerTurn fixture
                            let database = Path.Combine(fixture.store.Directory, "agent.sqlite")
                            (fixture.store :> IDisposable).Dispose()
                            File.Move(database, database + ".unavailable")
                            fixture.commands.Signal()
                            let! state = awaitStopped fixture session

                            match state.commandState with
                            | ShellCommandState.Lost reason ->
                                Expect.stringContains
                                    reason
                                    "cannot verify the owning Session"
                                    "the read failure remains explicit"

                                Expect.isFalse
                                    (reason.Contains "owning Session has ended")
                                    "uncertain ownership is not reported as an ended Session"
                            | other -> failtestf "unreadable owner evidence stops the command: %A" other
                        })
                shellTest "commands report limit refusals" (fun fixture ->
                    task {
                        let refused =
                            function
                            | Error(CommandFailure.Refused _) -> ()
                            | other -> failtestf "expected a refusal: %A" other

                        let launch command waitMs =
                            fixture.commands.Start(
                                fixture.ownerSession,
                                fixture.launch.id,
                                fixture.root,
                                command,
                                waitMs,
                                CancellationToken.None
                            )

                        let! r1 = launch (String('x', 65_537)) 0
                        refused r1
                        let! r2 = launch "true" 5001
                        refused r2
                        let! session = startSession fixture "exec sleep 60"

                        let interact input waitMs =
                            fixture.commands.Interact(session, input, false, waitMs, CancellationToken.None)

                        let! r3 = interact (Some(Array.create 65_537 65uy)) 0
                        refused r3
                        let! r4 = interact None 5001
                        refused r4
                        let! r5 = fixture.commands.Interact("session_missing", None, false, 0, CancellationToken.None)
                        refused r5
                        let! stopped = terminate fixture session 3000
                        ok stopped |> ignore
                    }) ]
          testList
              "e2e"
              [ testCaseTask "a new host refuses a handle from the previous host" (fun () ->
                    withDirectory "galatea-shell-new-" (fun root ->
                        task {
                            let work = Path.Combine(root, "work")
                            let data = Path.Combine(root, "store")
                            Directory.CreateDirectory work |> ignore
                            let authority = ExecutionEnvironment.createHostForTests "/bin/sh" [ "-c" ]

                            let binding =
                                { model = "fixture"
                                  dialect = "test"
                                  reasoningEffort = None
                                  workingDirectory = work
                                  tools = set [ "shell" ] }

                            let run requestId arguments =
                                task {
                                    use store = Store.openDirectory data |> ok
                                    use mount = Shell.create workerLimits limits authority store |> ok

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
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                                              tools = [ mount.adapter ]
                                              prefix = fun _ -> Ok(body "test")
                                              notify = ignore
                                              clock = now
                                              operationTimeout = TimeSpan.FromSeconds 10.0
                                              inlineResultBytes = 8192L
                                              limits = ExecutionLimits.defaults }
                                        )

                                    execution.Recover()
                                    do! execution.RunUntilIdle(receipt.session, deadline.Token)

                                    return
                                        store.Observations()
                                        |> ok
                                        |> List.choose _.outcome
                                        |> List.filter (function
                                            | CallOutcome.Returned(InvocationOutput.Tool _)
                                            | CallOutcome.Refused _ -> true
                                            | _ -> false)
                                        |> List.last
                                }

                            let! started =
                                run
                                    "start"
                                    (json
                                        {| operation = "run"
                                           command = "printf 'launched\\n' >> launches; exec sleep 60"
                                           wait_ms = 200 |})

                            let handle =
                                match started with
                                | CallOutcome.Returned(InvocationOutput.Tool(Some content)) ->
                                    match AgentContent.parts content |> List.head with
                                    | ContentPart.Text text ->
                                        use parsed = JsonDocument.Parse(ExactText.value text)

                                        parsed.RootElement.GetProperty("session").GetString()
                                        |> Option.ofObj
                                        |> Option.get
                                    | _ -> failtest "missing shell metadata"
                                | other -> failtestf "the first host must start the command: %A" other

                            let! continued =
                                run
                                    "interact"
                                    (json
                                        {| operation = "interact"
                                           session = handle
                                           wait_ms = 1000 |})

                            match continued with
                            | CallOutcome.Refused problem ->
                                Expect.stringContains
                                    (sprintf "%A" (Content.preview problem.detail))
                                    "Shell session is unavailable"
                                    "the new host refuses the old handle"
                            | other -> failtestf "a new host must not resume a command: %A" other

                            Expect.equal
                                (File.ReadAllLines(Path.Combine(work, "launches")))
                                [| "launched" |]
                                "the command launched exactly once"
                        })) ] ]
