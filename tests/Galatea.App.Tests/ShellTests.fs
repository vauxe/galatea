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
    { ShellLimits.defaults with
        bufferedOutputBytes = 1_048_576L
        waitMilliseconds = 5000
        sessions = 8 }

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
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-shell-control-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore

        try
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
        finally
            Directory.Delete(root, true)
    }

let private withCommands test =
    task { return! withOptions 1_048_576L true test }

let private wait (work: Task<'a>) = task { return! work }

let private start fixture command =
    task {
        return!
            fixture.commands.Start(
                fixture.ownerSession,
                fixture.launch.id,
                fixture.root,
                command,
                200,
                CancellationToken.None
            )
            |> wait

    }

let private startSession fixture command =
    task {
        let! awaited3 = start fixture command
        return (awaited3 |> ok).session
    }

/// Start without waiting. Callers delay their command output so the first observation stays empty.
let private startQuiet fixture command =
    task {
        let! awaited4 =
            fixture.commands.Start(
                fixture.ownerSession,
                fixture.launch.id,
                fixture.root,
                command,
                0,
                CancellationToken.None
            )
            |> wait

        return awaited4 |> ok
    }

/// Poll without input or waiting. Each call consumes the next unread output.
let private poll fixture session =
    task {
        let! awaited5 =
            fixture.commands.Interact(session, None, false, 0, CancellationToken.None)
            |> wait

        return awaited5 |> ok
    }

let private terminate fixture session waitMs =
    task { return! fixture.commands.Terminate(session, waitMs, CancellationToken.None) |> wait }

let private awaitStopped fixture session =
    task {
        let mutable last = None

        do!
            (Galatea.TestSupport.waitUntil
                (TimeSpan.FromSeconds 8.)
                (fun () ->
                    task {
                        let! snapshot = poll fixture session
                        last <- Some snapshot
                        return snapshot.commandState <> ShellCommandState.Running
                    })
                "the command stops")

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

        let! awaited1 =
            Galatea.TestSupport.TestWait.Until(
                (fun () -> File.Exists path && File.ReadAllText(path).Trim().Length > 0),
                5000
            )

        Expect.isTrue (awaited1) "the command publishes its process identity"
        return Int32.Parse(File.ReadAllText(path).Trim())
    }

let private recordPid name command = sprintf "echo $$ > %s; %s" name command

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
            { definition = (exact "Run a command.")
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
    fixture.store.ApplyControl(limits, session, id, owner, control, now ())
    |> ok
    |> ignore

let private settleOwnerTurn fixture =
    fixture.store.CommitTurn(limits, fixture.turn.id, response [], (fun _ _ -> Error "No tools"), now ())
    |> ok
    |> ignore

    Expect.equal (fixture.store.CallState fixture.launch.id |> ok) CallState.Settled "launch Call is already settled"



let private isRunning (fixture: Fixture) session =
    task {
        let! awaited8 = poll fixture session
        return (awaited8).commandState = ShellCommandState.Running
    }

let tests =
    testList
        "shell"
        [ testList
              "integration"
              [ testCaseTask "termination closes full output pipes and preserves captured bytes"
                <| fun () ->
                    task {
                        for conclusive in [ true; false ] do
                            do!
                                withOptions 16L conclusive (fun fixture ->
                                    task {
                                        let! started =
                                            startQuiet fixture "sleep 0.5; printf 1234567890123456more; exec sleep 60"

                                        let session = started.session
                                        do! System.Threading.Tasks.Task.Delay(1500)
                                        let! stopped = terminate fixture session 3000

                                        let! snapshot =
                                            task {
                                                if conclusive then
                                                    return ok stopped
                                                else
                                                    match stopped with
                                                    | Error(CommandFailure.Indeterminate _) ->
                                                        return! poll fixture session
                                                    | result ->
                                                        return
                                                            failtestf
                                                                "unconfirmed sandbox termination must stay unknown: %A"
                                                                result
                                            }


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
                                            Expect.equal
                                                offset
                                                snapshot.outputEnd
                                                "the gap starts after the captured bytes"

                                            return
                                                Expect.stringContains
                                                    reason
                                                    "unread buffer limit"
                                                    "the discarded pipe tail has its reason"
                                        | state ->
                                            return
                                                failtestf
                                                    "discarded pipe tail must be reported after captured bytes: %A"
                                                    state
                                    })

                    }
                testCaseTask "full output keeps backpressure until it is consumed"
                <| fun () ->
                    task {
                        do!
                            withOptions 16L true (fun fixture ->
                                task {
                                    let! started =
                                        startQuiet
                                            fixture
                                            "sleep 0.5; printf 12345678901234567890123456789012; exec sleep 60"

                                    let session = started.session
                                    do! System.Threading.Tasks.Task.Delay(1500)
                                    let output = Text.StringBuilder(Utf8.decode started.output)
                                    let! first = poll fixture session
                                    output.Append(Utf8.decode first.output) |> ignore
                                    Expect.equal first.commandState ShellCommandState.Running "the command still runs"

                                    do!
                                        (Galatea.TestSupport.waitUntil
                                            (TimeSpan.FromSeconds 3.)
                                            (fun () ->
                                                task {
                                                    let! next = poll fixture session
                                                    output.Append(Utf8.decode next.output) |> ignore
                                                    return next.outputEnd >= 32L
                                                })
                                            "consumption resumes capture")

                                    Expect.equal
                                        (output.ToString())
                                        "12345678901234567890123456789012"
                                        "no byte was dropped"

                                    let! awaited17 = poll fixture session

                                    Expect.equal
                                        (awaited17).captureState
                                        ShellCaptureState.Complete
                                        "capture is complete"

                                    let! awaited18 = terminate fixture session 3000
                                    return awaited18 |> ok |> ignore
                                })

                    }
                testCaseTask "a natural exit keeps its state while full output capture is released"
                <| fun () ->
                    task {
                        do!
                            withOptions 16L false (fun fixture ->
                                task {
                                    let! started = startQuiet fixture "sleep 0.5; printf 1234567890123456more"
                                    let session = started.session
                                    do! System.Threading.Tasks.Task.Delay(2500)

                                    let! closed =
                                        fixture.commands.CloseOwner(fixture.ownerSession, CancellationToken.None)
                                        |> wait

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
                                    | ShellCaptureState.Incomplete(offset, _) when offset = snapshot.outputEnd ->
                                        return ()
                                    | state ->
                                        return
                                            failtestf "discarded pipe tail must retain its capture boundary: %A" state
                                })

                    }
                testCaseTask "termination interrupts a blocked input write"
                <| fun () ->
                    task {
                        do!
                            withCommands (fun fixture ->
                                task {
                                    let! session =
                                        startSession fixture "dd bs=1 count=1 of=received status=none; exec sleep 60"

                                    let bytes = Some(Array.create 65_536 65uy)
                                    let mutable blocked = None
                                    let mutable index = 0

                                    while blocked.IsNone && index < 32 do
                                        let pending =
                                            fixture.commands.Interact(session, bytes, false, 0, CancellationToken.None)

                                        let! awaited5 = Galatea.TestSupport.TestWait.ForTask(pending, 500)

                                        if not (awaited5) then
                                            blocked <- Some pending

                                        index <- index + 1

                                    let blocked =
                                        blocked |> Option.defaultWith (fun () -> failtest "fixture stdin did not fill")

                                    Expect.isTrue
                                        (File.Exists(Path.Combine(fixture.root, "received")))
                                        "command consumed input"

                                    let! awaited25 = terminate fixture session 3000
                                    let snapshot = awaited25 |> ok

                                    match snapshot.commandState with
                                    | ShellCommandState.Terminated _ -> ()
                                    | state -> failtestf "termination must complete: %A" state

                                    Expect.isTrue snapshot.ownershipComplete "all owned fixture processes stopped"
                                    let! awaited6 = Galatea.TestSupport.TestWait.ForTask(blocked, 5000)
                                    Expect.isTrue (awaited6) "the blocked write ends"

                                    match blocked.Result with
                                    | Error(CommandFailure.Indeterminate _) -> return ()
                                    | result ->
                                        return failtestf "partially delivered input must stay indeterminate: %A" result
                                })

                    }
                testCaseTask "input after EOF is refused"
                <| fun () ->
                    task {
                        do!
                            withCommands (fun fixture ->
                                task {
                                    let! session = startSession fixture "cat > received"

                                    let! awaited28 =
                                        fixture.commands.Interact(
                                            session,
                                            Some [| 65uy |],
                                            true,
                                            1000,
                                            CancellationToken.None
                                        )
                                        |> wait

                                    let eof = awaited28 |> ok
                                    Expect.isTrue eof.inputClosed "EOF closes input"

                                    let! again =
                                        fixture.commands.Interact(
                                            session,
                                            Some [| 66uy |],
                                            false,
                                            0,
                                            CancellationToken.None
                                        )
                                        |> wait


                                    match again with
                                    | Error(CommandFailure.Refused reason) ->
                                        Expect.equal
                                            reason
                                            "shell session input is closed"
                                            "closed input refuses more bytes"
                                    | other -> failtestf "input after EOF must be refused: %A" other

                                    let! awaited1 = awaitStopped fixture session
                                    awaited1 |> ignore

                                    return
                                        Expect.equal
                                            (File.ReadAllText(Path.Combine(fixture.root, "received")))
                                            "A"
                                            "only the first input arrived"
                                })

                    }
                testCaseTask "ended owners stop settled shell launches without another model input"
                <| fun () ->
                    task {
                        for transition in [ "child-complete"; "child-cancel"; "parent-cancel"; "root-close" ] do
                            do!
                                withCommands (fun fixture ->
                                    task {
                                        let commandOwner =
                                            if transition = "root-close" then
                                                fixture
                                            else
                                                childOwner fixture

                                        let! session = startSession commandOwner "exec sleep 60"
                                        settleOwnerTurn commandOwner
                                        let! awaited32 = isRunning commandOwner session
                                        Expect.isTrue (awaited32) "the command runs before its owner ends"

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
                                            applyOwnerControl
                                                fixture
                                                fixture.ownerSession
                                                transition
                                                SessionControl.Cancel
                                        | "root-close" ->
                                            applyOwnerControl
                                                fixture
                                                fixture.ownerSession
                                                transition
                                                SessionControl.Close
                                        | _ -> failtest "unknown fixture transition"

                                        let! state = awaitStopped commandOwner session

                                        match state.commandState with
                                        | ShellCommandState.Terminated _ -> ()
                                        | other -> failtestf "%s must terminate the host fixture: %A" transition other

                                        return
                                            Expect.isTrue
                                                state.ownershipComplete
                                                "conclusive boundary confirms termination"
                                    })

                    }
                testCaseTask "child cleanup stops its owned commands and preserves other Sessions"
                <| fun () ->
                    task {
                        for conclusive in [ true; false ] do
                            do!
                                withOptions 1_048_576L conclusive (fun fixture ->
                                    task {
                                        let! parentCommand = startSession fixture "exec sleep 60"
                                        let child = childOwner fixture
                                        let! childCommand = startSession child "exec sleep 60"
                                        settleOwnerTurn child

                                        let! result =
                                            fixture.commands.CloseOwner(child.ownerSession, CancellationToken.None)
                                            |> wait

                                        let! state = poll fixture childCommand

                                        if conclusive then
                                            Expect.equal result (Ok()) "local cleanup can be confirmed"
                                            Expect.isTrue state.ownershipComplete "local command ownership is complete"
                                        else
                                            match result with
                                            | Error reason ->
                                                Expect.stringContains
                                                    reason
                                                    childCommand
                                                    "unknown cleanup retains its handle"
                                            | Ok() -> failtest "remote termination cannot become successful cleanup"

                                            Expect.isFalse
                                                state.ownershipComplete
                                                "remote uncertainty remains explicit"

                                        Expect.isFalse
                                            (fixture.store.Controls child.ownerSession |> ok).ended
                                            "adapter cleanup does not close Runtime state"

                                        let! awaited38 = poll fixture parentCommand

                                        Expect.equal
                                            (awaited38).commandState
                                            ShellCommandState.Running
                                            "another Session retains its command"

                                        let! again =
                                            fixture.commands.CloseOwner(child.ownerSession, CancellationToken.None)
                                            |> wait


                                        return
                                            Expect.equal
                                                (Result.isOk again)
                                                conclusive
                                                "a repeated cleanup reports the same state"
                                    })

                    }
                testCaseTask "Runtime completes a child task only after its actual shell cleanup is confirmed"
                <| fun () ->
                    task {
                        for conclusive in [ true; false ] do
                            do!
                                withOptions 1_048_576L conclusive (fun fixture ->
                                    task {
                                        let child = childOwner fixture
                                        let! command = startSession child "exec sleep 60"
                                        settleOwnerTurn child

                                        applyOwnerControl
                                            fixture
                                            fixture.ownerSession
                                            "hold-parent"
                                            SessionControl.Pause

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
                                                  prefix = fun _ -> body "test"
                                                  notify = ignore
                                                  clock = now
                                                  operationTimeout = TimeSpan.FromSeconds 3.
                                                  inlineResultBytes = 8192L
                                                  limits = ExecutionLimits.defaults },
                                                closeChild =
                                                    fun session cancellation ->
                                                        fixture.commands.CloseOwner(session, cancellation)
                                            )

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let finished () =
                                                            task {
                                                                let! awaited2 =
                                                                    execution.Step(
                                                                        fixture.ownerSession,
                                                                        CancellationToken.None
                                                                    )

                                                                awaited2 |> ignore

                                                                let own =
                                                                    fixture.store.Transact(fun transaction ->
                                                                        StoreRecords.controlsIn
                                                                            transaction
                                                                            child.ownerSession)
                                                                    |> ok

                                                                return
                                                                    (fixture.store.PendingChildren
                                                                        fixture.ownerSession
                                                                     |> ok
                                                                     |> List.isEmpty)
                                                                    || own.paused
                                                            }

                                                        do!
                                                            (Galatea.TestSupport.waitUntil
                                                                (TimeSpan.FromSeconds 8.)
                                                                finished
                                                                "resource cleanup reaches a recorded outcome")

                                                        Expect.equal
                                                            (fixture.store.PendingChildren fixture.ownerSession
                                                             |> ok
                                                             |> List.isEmpty)
                                                            conclusive
                                                            "final notification requires conclusive cleanup"

                                                        Expect.isFalse
                                                            (fixture.store.Controls child.ownerSession |> ok).ended
                                                            "completion preserves the child Session"

                                                        let! state = poll fixture command

                                                        Expect.equal
                                                            state.ownershipComplete
                                                            conclusive
                                                            "Runtime preserves adapter uncertainty"

                                                        if not conclusive then
                                                            let notices =
                                                                fixture.store.PendingInputs child.ownerSession |> ok

                                                            let texts =
                                                                notices
                                                                |> List.collect (fun input ->
                                                                    AgentContent.parts input.content)
                                                                |> List.choose (function
                                                                    | ContentPart.Text value ->
                                                                        Some(ExactText.value value)
                                                                    | _ -> None)

                                                            Expect.isTrue
                                                                (texts
                                                                 |> List.exists (fun value -> value.Contains command))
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
                                                                    fixture.store.SessionStatus session.id
                                                                    |> ok
                                                                    |> Option.get)

                                                            let accepted =
                                                                Set.singleton (SessionId.toText fixture.ownerSession)

                                                            Expect.isTrue
                                                                (AgentHost.acceptedWorkIncomplete accepted statuses)
                                                                "an accepted task with suspended descendants cannot succeed at EOF"

                                                            return
                                                                Expect.isFalse
                                                                    (AgentHost.acceptedWorkIncomplete
                                                                        (Set.singleton "unrelated")
                                                                        statuses)
                                                                    "another conversation's suspension does not change this script's result"
                                                    })
                                                (fun () -> task { return! execution.Drain() }))
                                    })

                    }
                testCaseTask "root Stop remains effective after immediate Resume"
                <| fun () ->
                    task {
                        do!
                            withCommands (fun fixture ->
                                task {
                                    let! session = startSession fixture "exec sleep 60"
                                    settleOwnerTurn fixture
                                    applyOwnerControl fixture fixture.ownerSession "cancel-root" SessionControl.Cancel
                                    applyOwnerControl fixture fixture.ownerSession "resume-root" SessionControl.Resume

                                    Expect.isFalse
                                        (fixture.store.Controls fixture.ownerSession |> ok).ended
                                        "root remains open"

                                    let! state = awaitStopped fixture session

                                    match state.commandState with
                                    | ShellCommandState.Terminated _ -> ()
                                    | other -> failtestf "old launch remains cancelled after Resume: %A" other

                                    return
                                        Expect.isTrue state.ownershipComplete "local fixture termination is conclusive"
                                })

                    }
                testCaseTask "Pause keeps the command and host close terminates all owned commands"
                <| fun () ->
                    task {
                        do!
                            withCommands (fun fixture ->
                                task {
                                    let! first = startSession fixture (recordPid "first.pid" "exec sleep 60")
                                    let child = childOwner fixture
                                    let! second = startSession child (recordPid "second.pid" "exec sleep 60")

                                    let! pids =
                                        task {
                                            let! awaited7 = awaitPid fixture.root "first.pid"
                                            let! awaited8 = awaitPid fixture.root "second.pid"
                                            return [ awaited7; awaited8 ]
                                        }

                                    applyOwnerControl fixture fixture.ownerSession "pause-root" SessionControl.Pause
                                    do! System.Threading.Tasks.Task.Delay(500)
                                    let! awaited48 = isRunning fixture first
                                    Expect.isTrue (awaited48) "Pause does not cancel existing command ownership"
                                    let! awaited49 = isRunning fixture second
                                    Expect.isTrue (awaited49) "Pause does not cancel a child command"
                                    fixture.commands.Close()
                                    fixture.commands.Close()

                                    for pid in pids do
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
                                        |> wait


                                    match rejected with
                                    | Error(CommandFailure.Refused reason) ->
                                        Expect.stringContains reason "closed" "closed backend rejects another launch"
                                    | other -> failtestf "unexpected launch after host close: %A" other

                                    return
                                        Expect.isFalse
                                            (File.Exists(Path.Combine(fixture.root, "unexpected")))
                                            "rejected launch has no external effect"
                                })

                    }
                testCaseTask "cleanup reaps escaped descendants after a live or exited leader"
                <| fun () ->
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
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let command =
                                                            "/usr/bin/setsid /bin/sh -c 'trap \"\" TERM; echo $$ > escaped.pid; /bin/sh -c \"echo \\$\\$ > leaf.pid; exec sleep 60\" & wait' </dev/null >/dev/null 2>&1 & "
                                                            + "while [ ! -f leaf.pid ]; do sleep 0.01; done; "
                                                            + (if rootExits then "exit 0" else "wait")

                                                        let! session = startSession fixture command

                                                        let! pids =
                                                            task {
                                                                let! awaited11 = awaitPid fixture.root "escaped.pid"
                                                                let! awaited12 = awaitPid fixture.root "leaf.pid"
                                                                return [ awaited11; awaited12 ]
                                                            }


                                                        let reaped pid =
                                                            not (alive pid)
                                                            && not (Directory.Exists(sprintf "/proc/%d" pid))

                                                        if rootExits then
                                                            let! awaited4 = awaitStopped fixture session

                                                            match (awaited4).commandState with
                                                            | ShellCommandState.Exited 0 -> ()
                                                            | other ->
                                                                failtestf "the main process exit is natural: %A" other
                                                        else if hostClose then
                                                            fixture.commands.Close()
                                                        else
                                                            let! awaited53 = terminate fixture session 5000

                                                            match (awaited53 |> ok).commandState with
                                                            | ShellCommandState.Terminated _ -> ()
                                                            | other -> failtestf "termination must complete: %A" other

                                                        for pid in pids do
                                                            let waited = Stopwatch.StartNew()

                                                            while not (reaped pid)
                                                                  && waited.Elapsed < TimeSpan.FromSeconds 2. do
                                                                do! System.Threading.Tasks.Task.Delay(20)

                                                            Expect.isTrue
                                                                (reaped pid)
                                                                "escaped process exits and is reaped"

                                                        return
                                                            Expect.isFalse
                                                                unrelated.HasExited
                                                                "another process family remains alive"
                                                    })
                                                (fun () ->
                                                    task {
                                                        if not unrelated.HasExited then
                                                            unrelated.Kill()

                                                        return! Galatea.TestSupport.TestWait.Exit(unrelated)
                                                    }))
                                    })

                    }
                testCaseTask "host close keeps sandbox termination uncertainty"
                <| fun () ->
                    task {
                        do!
                            withOptions 1_048_576L false (fun fixture ->
                                task {
                                    let! session = startSession fixture (recordPid "command.pid" "exec sleep 60")
                                    let! pid = awaitPid fixture.root "command.pid"

                                    let pending =
                                        fixture.commands.Interact(session, None, false, 5000, CancellationToken.None)

                                    let! awaited17 = Galatea.TestSupport.TestWait.ForTask(pending, 300)
                                    Expect.isFalse (awaited17) "the command is still running"
                                    fixture.commands.Close()
                                    let! awaited56 = pending |> wait
                                    let state = awaited56 |> ok

                                    match state.commandState with
                                    | ShellCommandState.Lost reason ->
                                        Expect.stringContains
                                            reason
                                            "sandbox command termination could not be confirmed"
                                            "boundary uncertainty stays explicit"
                                    | other -> failtestf "local exit cannot establish remote termination: %A" other

                                    Expect.isFalse state.ownershipComplete "unknown execution boundary remains unknown"
                                    return Expect.isFalse (alive pid) "the local process exits"
                                })

                    }
                testCaseTask "ended owner termination remains lost at an inconclusive sandbox boundary"
                <| fun () ->
                    task {
                        do!
                            withOptions 1_048_576L false (fun fixture ->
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

                                    return Expect.isFalse state.ownershipComplete "sandbox ownership remains unknown"
                                })

                    }
                testCaseTask "an owner ended before startup cannot launch its command"
                <| fun () ->
                    task {
                        do!
                            withOptions 1_048_576L false (fun fixture ->
                                task {
                                    settleOwnerTurn fixture

                                    applyOwnerControl
                                        fixture
                                        fixture.ownerSession
                                        "close-before-start"
                                        SessionControl.Close

                                    let marker = Path.Combine(fixture.root, "unexpected-launch")
                                    let! awaited60 = start fixture "printf started > unexpected-launch"

                                    match awaited60 with
                                    | Error(CommandFailure.Refused reason) ->
                                        Expect.stringContains
                                            reason
                                            "owning Session has ended"
                                            "startup refusal names the ended owner"
                                    | other -> failtestf "an ended owner must not launch: %A" other

                                    do! System.Threading.Tasks.Task.Delay(200)
                                    return Expect.isFalse (File.Exists marker) "the command never executes"
                                })

                    }
                testCaseTask "owner read failure stops a command without claiming that its Session ended"
                <| fun () ->
                    task {
                        do!
                            withOptions 1_048_576L false (fun fixture ->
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

                                        return
                                            Expect.isFalse
                                                (reason.Contains "owning Session has ended")
                                                "uncertain ownership is not reported as an ended Session"
                                    | other -> return failtestf "unreadable owner evidence stops the command: %A" other
                                })

                    }
                testCaseTask "commands report limit refusals"
                <| fun () ->
                    task {
                        do!
                            withCommands (fun fixture ->
                                task {
                                    let refused result =
                                        match result with
                                        | Error(CommandFailure.Refused _) -> ()
                                        | other -> failtestf "expected a refusal: %A" other

                                    let launch command waitMs =
                                        task {
                                            return!
                                                fixture.commands.Start(
                                                    fixture.ownerSession,
                                                    fixture.launch.id,
                                                    fixture.root,
                                                    command,
                                                    waitMs,
                                                    CancellationToken.None
                                                )
                                                |> wait

                                        }

                                    let! awaited65 = launch (String('x', 65_537)) 0
                                    refused (awaited65)
                                    let! awaited66 = launch "true" 5001
                                    refused (awaited66)
                                    let! session = startSession fixture "exec sleep 60"

                                    let interact input waitMs =
                                        task {
                                            return!
                                                fixture.commands.Interact(
                                                    session,
                                                    input,
                                                    false,
                                                    waitMs,
                                                    CancellationToken.None
                                                )
                                                |> wait

                                        }

                                    let! awaited69 = interact (Some(Array.create 65_537 65uy)) 0
                                    refused (awaited69)
                                    let! awaited70 = interact None 5001
                                    refused (awaited70)

                                    let! awaited71 =
                                        fixture.commands.Interact(
                                            "session_missing",
                                            None,
                                            false,
                                            0,
                                            CancellationToken.None
                                        )
                                        |> wait

                                    awaited71 |> refused
                                    let! awaited72 = terminate fixture session 3000
                                    return awaited72 |> ok |> ignore
                                })

                    } ]
          testList
              "e2e"
              [ testCaseTask "a new host refuses a handle from the previous host"
                <| fun () ->
                    task {
                        let root =
                            Path.Combine(Path.GetTempPath(), "galatea-shell-new-" + Guid.NewGuid().ToString("N"))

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
                                          tools = [ adapter ]
                                          prefix = (fun _ -> body "test")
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

                        try
                            let! started =
                                run
                                    "start"
                                    (JsonSerializer.Serialize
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
                                    (JsonSerializer.Serialize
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
                        finally
                            Directory.Delete(root, true)
                    } ] ]
