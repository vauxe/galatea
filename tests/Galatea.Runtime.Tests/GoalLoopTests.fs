module Galatea.Runtime.GoalLoopTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private body value = Content.text limits value |> ok

let private text value =
    ExactText.tryCreate limits.maxInlineUtf8Bytes value |> ok

let private source =
    { principal = "owner"
      channel = "test"
      origin = InputOrigin.Principal }

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-goal-loop-" + Guid.NewGuid().ToString("N"))

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private define deadline =
    { objective = text "Finish the task"
      requiredChecks = Set.empty
      deadline = deadline }

let private control (store: Store) session id value =
    store.ApplyControl(limits, session, id, source, value, Instant 1L)
    |> ok
    |> ignore

let private prepare (store: Store) root deadline =
    let receipt =
        store.AdmitMessage(
            limits,
            { requestId = "start"
              selector = "main"
              source = source
              requestedWorkdir = None
              binding =
                { model = "test"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = root
                  tools = Set.empty
                  readScope = [ root ]
                  writeScope = [] }
              content = body "Please work on it." }
        )
        |> ok

    control store receipt.session "goal" (SessionControl.Goal(Some(define deadline)))
    receipt.session

let private response raw : TurnResponse =
    { items = [ ModelItem.Text(body raw) ]
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage =
        { inputTokens = Some 4L
          outputTokens = Some 2L
          cacheReadTokens = None
          cacheWriteTokens = None } }

let private decision action =
    match action with
    | "continue" ->
        """{"action":"continue","reason":"Further work is needed.","next":"Inspect the remaining artifact.","progress":[],"relevant":[]}"""
    | "wait" ->
        """{"action":"wait","reason":"The user must supply a file.","next":"Provide the input file.","progress":[],"relevant":[]}"""
    | "complete" ->
        """{"action":"complete","reason":"The task is done, without configured verification.","versions":{},"evidence":[],"progress":[],"relevant":[]}"""
    | _ -> """{"action":"fail","reason":"The required resource is unavailable.","progress":[],"relevant":[]}"""

let private settings model reply clock =
    { context = ContextPolicy.defaults
      contentLimits = limits
      model = fun _ -> { adapter = "model"; turn = model }
      compactionModel = None
      tools = []
      prefix = fun _ -> body "instructions"
      presentation = fun _ -> None
      reply = reply
      notify = ignore
      clock = clock
      attemptTimeout = TimeSpan.FromSeconds 3.
      inlineResultBytes = 4096L
      resultWindow = TimeSpan.Zero
      limits =
        { ExecutionLimits.defaults with
            maxGoalContinuations = 2
            maxAttempts = 2 } }

let private run (execution: Execution) session =
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
    execution.RunUntilIdle(session, timeout.Token).GetAwaiter().GetResult()

let private stopped (store: Store) session =
    let inputs = store.PendingInputs session |> ok

    let request: TurnRequest =
        { session = session
          purpose = ModelPurpose.Respond
          binding = (store.Session session |> ok |> Option.get).binding
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = []
          conversation = Transcript.appendInputs [] inputs
          envelopes = []
          inputs = inputs |> List.map (fun (input: Input) -> input.id) }

    let _, attempt = store.ClaimTurn(request, "model", Instant 2L) |> ok

    store.CommitTurn(limits, attempt.id, response "Work stopped.", (fun _ _ -> failtest "No tools"), Instant 3L)
    |> ok
    |> ignore

let private assess (store: Store) session =
    match store.PrepareGoalWork(session, limits, fun _ _ -> failtest "No checks") |> ok with
    | Some(GoalWork.Assess request) -> store.ClaimAssessment(request, "model:goal-policy:1", Instant 4L) |> ok
    | _ -> failtest "Expected assessment"

let tests =
    testList
        "goal loop"
        [ testList
              "integration"
              [ testCase "waiting for an internal call reassesses when it settles without waking an ordinary turn"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        stopped store session

                        let job =
                            store.Transact(fun transaction ->
                                let call =
                                    { id = CallId.derive [ "pending-job" ] |> ok
                                      session = session
                                      position = StoreRecords.nextPosition transaction
                                      parent = None
                                      target = CallTarget.Tool({ name = "job"; arguments = text "{}" }, None)
                                      binding = (StoreRecords.sessionIn transaction session |> Option.get).binding
                                      adapterFingerprint = "job"
                                      replayPolicy = ReplayPolicy.Repeatable
                                      exclusionKey = None }

                                StoreRecords.appendCall transaction call
                                call)
                            |> ok

                        let _, attempt = assess store session

                        let waiting =
                            System.Text.Json.JsonSerializer.Serialize
                                {| action = "wait"
                                   reason = "Await the running job."
                                   next = "The job result."
                                   progress = ([]: string list)
                                   relevant = [ CallId.toText job.id ] |}
                            |> response

                        store.CompleteAssessment(
                            limits,
                            attempt.id,
                            waiting,
                            (fun _ _ -> failtest "No checks"),
                            Instant 5L
                        )
                        |> ok
                        |> ignore

                        Expect.isFalse
                            (store.HasGoalWork session |> ok)
                            "pending work does not cause repeated assessments"

                        let _, work = store.ClaimCall(limits, job.id, Instant 6L) |> ok

                        store.CompleteCall(
                            limits,
                            work.id,
                            CallOutcome.Returned(Some(body "Result obtained")),
                            Instant 7L
                        )
                        |> ok
                        |> ignore

                        Expect.isFalse (store.HasUsefulInput session |> ok) "internal result has no ordinary message"
                        Expect.isTrue (store.HasGoalWork session |> ok) "settled awaited work wakes goal policy"
                        let _, next = assess store session

                        store.CompleteAssessment(
                            limits,
                            next.id,
                            response (decision "complete"),
                            (fun _ _ -> failtest "No checks"),
                            Instant 8L
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Completed
                            "new evidence permits reassessment")
                testCase "bounded continuation pauses and resume permits another bounded run"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        let mutable turns = 0
                        let mutable assessments = 0

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ request _ ->
                                        let answer =
                                            match request.purpose with
                                            | ModelPurpose.Respond ->
                                                turns <- turns + 1
                                                "More work remains."
                                            | ModelPurpose.Assess _ ->
                                                assessments <- assessments + 1
                                                decision "continue"
                                            | _ -> failtest "No compaction"

                                        Task.FromResult(CallOutcome.Returned(response answer)))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        run execution session
                        Expect.equal (turns, assessments) (2, 2) "bounded independent assessment loop"
                        Expect.isTrue (store.Controls session |> ok).paused "no-progress cap pauses"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "pause is not completion"

                        control store session "resume" SessionControl.Resume
                        run execution session
                        Expect.equal (turns, assessments) (4, 4) "resume resets the bounded allowance"

                        Expect.equal
                            (store.PendingInputs session
                             |> ok
                             |> List.filter (fun i -> i.kind = InputKind.Continuation))
                                .Length
                            1
                            "one queued continuation")
                testCase "waiting survives restart without another assessment"
                <| fun () ->
                    temporary (fun root ->
                        let mutable assessments = 0

                        let config =
                            settings
                                (fun _ request _ ->
                                    let answer =
                                        match request.purpose with
                                        | ModelPurpose.Respond -> "Please provide the file."
                                        | ModelPurpose.Assess _ ->
                                            assessments <- assessments + 1
                                            decision "wait"
                                        | _ -> failtest "No compaction"

                                    Task.FromResult(CallOutcome.Returned(response answer)))
                                (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                (fun () -> Instant 5L)

                        let session =
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root None
                            run (Execution(store, config)) session

                            Expect.equal
                                (store.Goal session |> ok |> Option.get).state
                                GoalState.Waiting
                                "waiting is explicit"

                            session

                        use restored = Store.openDirectory root |> ok
                        let execution = Execution(restored, config)
                        execution.Recover()
                        run execution session
                        Expect.equal assessments 1 "same stopping point is not reassessed"
                        Expect.isFalse execution.IsBusy "waiting does not spin"
                        Expect.isFalse execution.HasPendingWork "waiting for the user does not keep the host"

                        let attention =
                            restored.ListSessions(
                                "owner",
                                "test",
                                false,
                                false,
                                None,
                                None,
                                None,
                                None,
                                1,
                                attentionOnly = true
                            )
                            |> ok

                        Expect.equal attention.sessions.Head.session.id session "idle waiting goal is included"
                        Expect.equal attention.sessions.Head.state "idle" "attention is distinct from execution state"
                        Expect.equal attention.sessions.Head.priority 0 "waiting goal receives attention priority"

                        Expect.stringStarts
                            attention.sessions.Head.activity
                            "Waiting:"
                            "recorded condition labels activity")
                testCase "a waiting goal deadline keeps the host until its automatic transition"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok

                        let config =
                            settings
                                (fun _ request _ ->
                                    let answer =
                                        match request.purpose with
                                        | ModelPurpose.Respond -> "Please provide the file."
                                        | ModelPurpose.Assess _ -> decision "wait"
                                        | _ -> failtest "No compaction"

                                    Task.FromResult(CallOutcome.Returned(response answer)))
                                (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                (fun () -> Instant 5L)

                        let session = prepare store root (Some(Instant 100L))
                        let execution = Execution(store, config)
                        run execution session

                        Expect.equal (store.Goal session |> ok |> Option.get).state GoalState.Waiting "goal waits"
                        Expect.isTrue execution.HasPendingWork "future deadline can fail the waiting goal"

                        control store session "clear" (SessionControl.Goal None)
                        run execution session
                        Expect.isFalse execution.HasPendingWork "clearing the goal removes its deadline")
                testCase "invalid assessment retries with feedback then blocks without consuming guidance"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        let mutable assessments = 0

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ request _ ->
                                        match request.purpose with
                                        | ModelPurpose.Assess _ ->
                                            assessments <- assessments + 1

                                            if assessments = 2 then
                                                Expect.isTrue
                                                    (request.conversation
                                                     |> List.exists (function
                                                         | TranscriptItem.Input({ origin = InputOrigin.Runtime "assessment-feedback" },
                                                                                _) -> true
                                                         | _ -> false))
                                                    "retry includes rejection"

                                            Task.FromResult(CallOutcome.Returned(response "not json"))
                                        | _ -> Task.FromResult(CallOutcome.Returned(response "Done?")))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        run execution session
                        Expect.equal assessments 2 "bounded retries"
                        Expect.equal (store.SessionState session |> ok) "blocked" "assessment blocks at cap"
                        Expect.isFalse execution.IsBusy "blocked assessment does not spin"
                        Expect.isFalse execution.HasPendingWork "blocked assessment does not keep the host"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "invalid judgment cannot finish goal")
                testCase "new guidance invalidates an assessment even when its provider fails"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        stopped store session
                        let call, attempt = assess store session
                        let binding = (store.Session session |> ok |> Option.get).binding

                        store.AdmitMessage(
                            limits,
                            { requestId = "guidance"
                              selector = "main"
                              source = source
                              requestedWorkdir = None
                              binding = binding
                              content = body "Use a different artifact." }
                        )
                        |> ok
                        |> ignore

                        store.FailTurn(
                            attempt.id,
                            CallOutcome.Indeterminate(Problem.interrupted (body "Disconnected")),
                            Instant 6L
                        )
                        |> ok
                        |> ignore

                        Expect.equal (store.CallState call.id |> ok) "settled" "obsolete failure cannot block or retry"

                        Expect.isTrue (store.HasUsefulInput session |> ok) "guidance is retained")
                testCase "cleared assessment settles after restart without replay"
                <| fun () ->
                    temporary (fun root ->
                        let session, call =
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root None
                            stopped store session
                            let call, _ = assess store session
                            control store session "clear" (SessionControl.Goal None)
                            session, call

                        use store = Store.openDirectory root |> ok
                        store.AbandonRunning(limits, Instant 6L) |> ok

                        Expect.equal
                            (store.CallState call.id |> ok)
                            "settled"
                            "obsolete abandoned assessment stays settled"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Cancelled
                            "clear persists")
                testCase "deadline and close deliver goal outcomes while dispatch is stopped"
                <| fun () ->
                    for close in [ false; true ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root (Some(Instant 10L))
                            control store session "stop" (if close then SessionControl.Close else SessionControl.Pause)
                            let notices = ResizeArray<Goal>()

                            let execution =
                                Execution(
                                    store,
                                    settings
                                        (fun _ _ _ -> failtest "No model dispatch after stop")
                                        (fun call _ _ _ ->
                                            match call.target with
                                            | CallTarget.Reply(_, Some goal) -> notices.Add goal
                                            | _ -> failtest "Only terminal notice expected"

                                            Task.FromResult(CallOutcome.Returned None))
                                        (fun () -> Instant 11L)
                                )

                            run execution session
                            run execution session
                            Expect.equal notices.Count 1 "one durable notice despite stopped dispatch"

                            Expect.equal
                                notices[0].state
                                (if close then GoalState.Cancelled else GoalState.Failed)
                                "no false success"

                            Expect.isFalse execution.IsBusy "delivered outcome leaves no pending work") ] ]
