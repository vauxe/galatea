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

let private response items stopReason : TurnResponse =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = stopReason
      usage =
        { ModelUsage.unknown with
            inputTokens = Some 4L
            outputTokens = Some 2L } }

let private decision action =
    match action with
    | "continue" ->
        """{"action":"continue","reason":"Further work is needed.","next":"Inspect the remaining artifact.","progress":[],"relevant":[]}"""
    | "wait" ->
        """{"action":"wait","reason":"The user must supply a file.","next":"Provide the input file.","progress":[],"relevant":[]}"""
    | "complete" ->
        """{"action":"complete","reason":"The task is done, without configured verification.","versions":{},"evidence":[],"progress":[],"relevant":[]}"""
    | _ -> """{"action":"fail","reason":"The required resource is unavailable.","progress":[],"relevant":[]}"""

let private native providerId raw =
    ModelItem.ToolCall
        { name = "goal_decide"
          providerCallId = providerId
          arguments = text raw }

let private decide raw =
    response [ native "decision" raw ] StopReason.ToolUse

let private bind _ (tool: ToolRequest) =
    if tool.name = "goal_decide" then
        Ok(GoalTool.fingerprint, ReplayPolicy.Repeatable, None)
    else
        Error "No configured tools"

let private settings model reply clock =
    { context = ContextPolicy.defaults
      contentLimits = limits
      model = fun _ -> { adapter = "model"; turn = model }
      compactionModel = None
      tools = []
      toolPublication = ToolPublicationPolicy.empty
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

let private request (store: Store) session declarations =
    let inputs = store.PendingInputs session |> ok
    let history, envelopes = store.Conversation(session, limits) |> ok

    { session = session
      purpose = ModelPurpose.Respond
      binding = (store.Session session |> ok |> Option.get).binding
      prefix = body "instructions"
      prefixDigest = "prefix"
      tools = declarations
      conversation = Transcript.appendInputs history inputs
      envelopes = envelopes
      inputs = inputs |> List.map (fun (input: Input) -> input.id) }

let private stage (store: Store) session declarations output =
    let _, model =
        store.ClaimTurn(request store session declarations, "model", Instant 2L) |> ok

    let _, calls = store.CommitTurn(limits, model.id, output, bind, Instant 3L) |> ok
    model, calls

let private finish (store: Store) (call: Call) =
    let _, attempt = store.ClaimCall(limits, call.id, Instant 4L) |> ok
    store.CompleteCall(limits, attempt.id, CallOutcome.Returned None, Instant 5L, goalBinding = bind)

let private recordDecision store session raw =
    let _, calls = stage store session [ GoalTool.declaration ] (decide raw)
    finish store (List.exactlyOne calls) |> ok |> ignore

let private refused result message =
    let completed, _ = result |> ok

    match completed.outcome with
    | Some(CallOutcome.Refused _) -> ()
    | outcome -> failtestf "%s: %A" message outcome

let private internalCall (store: Store) session identity target =
    store.Transact(fun transaction ->
        let call =
            { id = CallId.derive [ identity ] |> ok
              session = session
              position = StoreRecords.nextPosition transaction
              parent = None
              target = target
              binding = (StoreRecords.sessionIn transaction session |> Option.get).binding
              adapterFingerprint = identity
              replayPolicy = ReplayPolicy.Repeatable
              exclusionKey = None }

        StoreRecords.appendCall transaction call
        call)
    |> ok

let private completeInternal (store: Store) (call: Call) =
    let _, attempt = store.ClaimCall(limits, call.id, Instant 6L) |> ok

    store.CompleteCall(limits, attempt.id, CallOutcome.Returned(Some(body "Result obtained")), Instant 7L)
    |> ok
    |> ignore

let tests =
    testList
        "goal loop"
        [ testList
              "integration"
              [ testCase "an open goal completes through a native tool in one model request"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        let mutable turns = 0

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ request _ ->
                                        turns <- turns + 1

                                        Expect.equal
                                            request.purpose
                                            ModelPurpose.Respond
                                            "ordinary model owns the decision"

                                        Expect.isFalse
                                            (Set.contains "goal_decide" request.binding.tools)
                                            "no configured grant is required"

                                        Expect.isTrue
                                            (request.tools |> List.exists (fun tool -> tool.name = "goal_decide"))
                                            "native tool is published"

                                        Task.FromResult(CallOutcome.Returned(decide (decision "complete"))))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        run execution session
                        Expect.equal turns 1 "completion does not request another model"
                        let goal = store.Goal session |> ok |> Option.get
                        Expect.equal goal.state GoalState.Completed "native decision commits"
                        Expect.isSome goal.lastDecision "decision Attempt is retained"

                        Expect.isFalse
                            (store.HasUsefulInput session |> ok)
                            "terminal receipt does not wake another request"

                        let history, _ = store.Conversation(session, limits) |> ok

                        Expect.isTrue
                            (Context.closed (Transcript.appendInputs history (store.PendingInputs session |> ok)))
                            "native call and receipt are paired"

                        Expect.isTrue
                            (history
                             |> List.exists (function
                                 | TranscriptItem.ToolCall _ -> true
                                 | _ -> false))
                            "native call remains in history")
                testCase "continue consumes its receipt and continuation in the same next request"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        recordDecision store session (decision "continue")
                        let pending = store.PendingInputs session |> ok

                        Expect.equal
                            (pending |> List.filter (fun input -> input.kind = InputKind.Continuation)).Length
                            1
                            "one queued continuation"

                        Expect.isTrue
                            (pending
                             |> List.exists (fun input ->
                                 match input.kind with
                                 | InputKind.ToolResult _ -> true
                                 | _ -> false))
                            "native decision receipt accompanies continuation"

                        let next = request store session [ GoalTool.declaration ]

                        Expect.equal
                            (Set.ofList next.inputs)
                            (pending |> List.map _.id |> Set.ofList)
                            "both are consumed together"

                        let _, attempt = store.ClaimTurn(next, "model", Instant 6L) |> ok

                        let _, calls =
                            store.CommitTurn(limits, attempt.id, decide (decision "complete"), bind, Instant 7L)
                            |> ok

                        finish store (List.exactlyOne calls) |> ok |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Completed
                            "next ordinary decision completes")
                testCase "waiting for an internal call wakes an ordinary turn when it settles"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None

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

                        let waiting =
                            System.Text.Json.JsonSerializer.Serialize
                                {| action = "wait"
                                   reason = "Await the job."
                                   next = "The job result."
                                   progress = ([]: string list)
                                   relevant = [ CallId.toText job.id ] |}

                        recordDecision store session waiting

                        Expect.isNone
                            (store.PrepareGoalWork(session, limits) |> ok)
                            "unfinished work does not cause polling requests"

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
                        let continuation = store.PrepareGoalWork(session, limits) |> ok |> Option.get

                        Expect.equal
                            continuation.kind
                            InputKind.Continuation
                            "settled relevant work wakes the main model"

                        Expect.isNone (store.PrepareGoalWork(session, limits) |> ok) "wake is unique"
                        recordDecision store session (decision "complete")

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Completed
                            "new result permits completion")
                testCase "settled waiting work does not keep a blocked model busy"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None

                        let job =
                            internalCall
                                store
                                session
                                "waited-job"
                                (CallTarget.Tool({ name = "job"; arguments = text "{}" }, None))

                        recordDecision
                            store
                            session
                            (System.Text.Json.JsonSerializer.Serialize
                                {| action = "wait"
                                   reason = "Await the job."
                                   next = "The job result."
                                   progress = ([]: string list)
                                   relevant = [ CallId.toText job.id ] |})

                        completeInternal store job

                        Expect.isTrue
                            (store.HasGoalWork session |> ok)
                            "the settled job is normally ready to wake the goal"

                        let blocked = internalCall store session "blocked-model" CallTarget.Model

                        store.Transact(fun transaction ->
                            StoreRecords.execute
                                transaction
                                "UPDATE calls SET state = 'blocked' WHERE id = @id;"
                                [ "@id", box (CallId.toText blocked.id) ]
                            |> ignore)
                        |> ok

                        Expect.isFalse
                            (store.HasGoalWork session |> ok)
                            "a blocked model requires resolution before goal work"

                        Expect.isNone
                            (store.PrepareGoalWork(session, limits) |> ok)
                            "no unusable continuation is queued"

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ _ _ -> failtest "Blocked work cannot dispatch")
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 8L)
                            )

                        Expect.isFalse execution.IsBusy "waiting plus blocked work does not spin the host")
                testCase "unrelated completed results do not invalidate a visible progress citation"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None

                        let result =
                            internalCall
                                store
                                session
                                "visible-progress"
                                (CallTarget.Tool({ name = "job"; arguments = text "{}" }, None))

                        completeInternal store result

                        let output =
                            decide (
                                System.Text.Json.JsonSerializer.Serialize
                                    {| action = "continue"
                                       reason = "The recorded job made progress."
                                       next = "Inspect the next artifact."
                                       progress = [ CallId.toText result.id ]
                                       relevant = ([]: string list) |}
                            )

                        let _, calls = stage store session [ GoalTool.declaration ] output

                        for index in 1..40 do
                            let unrelated =
                                internalCall
                                    store
                                    session
                                    ("unrelated-" + string index)
                                    (CallTarget.Tool({ name = "job"; arguments = text "{}" }, None))

                            completeInternal store unrelated

                        let displayed =
                            store.Transact(fun transaction ->
                                GoalSnapshots.resultPositionsAt transaction session Int64.MaxValue)
                            |> ok

                        Expect.isFalse
                            (displayed |> List.exists (fun (id, _) -> id = result.id))
                            "the citation has left the recent display window"

                        let completed, _ = finish store (List.exactlyOne calls) |> ok

                        match completed.outcome with
                        | Some(CallOutcome.Returned _) -> ()
                        | outcome -> failtestf "Unchanged progress must remain valid: %A" outcome

                        let goal = store.Goal session |> ok |> Option.get
                        Expect.equal goal.noProgress 0 "new progress resets the continuation allowance"
                        Expect.isSome goal.lastDecision "the current decision commits despite unrelated activity")
                testCase "clearing a continued goal removes its wake without removing native pairing"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        recordDecision store session (decision "continue")
                        Expect.isTrue (store.HasUsefulInput session |> ok) "the tracked continuation can run"

                        control store session "clear" (SessionControl.Goal None)

                        Expect.isFalse
                            (store.HasUsefulInput session |> ok)
                            "the receipt does not independently continue cleared work"

                        let pending = store.PendingInputs session |> ok

                        Expect.isFalse
                            (pending |> List.exists (fun input -> input.kind = InputKind.Continuation))
                            "the tracked continuation is retired"

                        Expect.isTrue
                            (pending
                             |> List.exists (fun input ->
                                 match input.kind with
                                 | InputKind.ToolResult _ -> true
                                 | _ -> false))
                            "the native receipt remains available for the next user request"

                        let history, _ = store.Conversation(session, limits) |> ok

                        Expect.isTrue
                            (Context.closed (Transcript.appendInputs history pending))
                            "clearing work preserves a closed native tool round")
                testCase "bounded continuation pauses and resume permits another bounded run"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        let mutable turns = 0

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ _ _ ->
                                        turns <- turns + 1
                                        Task.FromResult(CallOutcome.Returned(decide (decision "continue"))))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        run execution session
                        Expect.equal turns 2 "continuations remain bounded"
                        Expect.isTrue (store.Controls session |> ok).paused "no-progress cap pauses"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "pause is not completion"

                        control store session "resume" SessionControl.Resume
                        run execution session
                        Expect.equal turns 4 "resume resets bounded allowance"

                        Expect.equal
                            (store.PendingInputs session
                             |> ok
                             |> List.filter (fun input -> input.kind = InputKind.Continuation))
                                .Length
                            1
                            "one queued continuation")
                testCase "waiting survives restart without another decision request"
                <| fun () ->
                    temporary (fun root ->
                        let mutable turns = 0

                        let config =
                            settings
                                (fun _ _ _ ->
                                    turns <- turns + 1
                                    Task.FromResult(CallOutcome.Returned(decide (decision "wait"))))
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
                        Expect.equal turns 1 "waiting receipt and restart do not wake the model"

                        Expect.isNone
                            (restored.PrepareGoalWork(session, limits) |> ok)
                            "waiting without relevant work remains idle"

                        Expect.isFalse execution.IsBusy "waiting does not spin"
                        Expect.isFalse execution.HasPendingWork "waiting for user does not keep the host"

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

                        Expect.equal attention.sessions.Head.session.id session "waiting receives attention"
                        Expect.equal attention.sessions.Head.state "idle" "attention is distinct from execution"
                        Expect.equal attention.sessions.Head.priority 0 "waiting receives priority"
                        Expect.stringStarts attention.sessions.Head.activity "Waiting:" "recorded need labels activity")
                testCase "a waiting goal deadline keeps the host until its automatic transition"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root (Some(Instant 100L))

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ _ _ -> Task.FromResult(CallOutcome.Returned(decide (decision "wait"))))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        run execution session
                        Expect.equal (store.Goal session |> ok |> Option.get).state GoalState.Waiting "goal waits"
                        Expect.isTrue execution.HasPendingWork "future deadline can fail the goal"
                        control store session "clear" (SessionControl.Goal None)
                        run execution session
                        Expect.isFalse execution.HasPendingWork "clear removes its deadline")
                testCase "failure produces a truthful outcome without another model request"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        let mutable turns = 0

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ _ _ ->
                                        turns <- turns + 1
                                        Task.FromResult(CallOutcome.Returned(decide (decision "fail"))))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        run execution session
                        Expect.equal turns 1 "failure does not add a model request"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Failed
                            "failure is explicit"

                        Expect.isFalse (store.HasUsefulInput session |> ok) "failed receipt does not wake the model")
                testCase "a natural stop gets one reminder per stop and bounded retries"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        let mutable turns = 0

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ _ _ ->
                                        turns <- turns + 1
                                        Task.FromResult(CallOutcome.Returned(response [] StopReason.Natural)))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                        |> ignore

                        let reminder = store.PrepareGoalWork(session, limits) |> ok |> Option.get
                        Expect.equal reminder.kind InputKind.Continuation "missing decision reminds the main model"

                        Expect.isNone
                            (store.PrepareGoalWork(session, limits) |> ok)
                            "same stop cannot duplicate reminder"

                        run execution session
                        Expect.isGreaterThan turns 0 "reminder reaches main model"
                        Expect.isLessThanOrEqual turns 3 "missing decisions cannot cause an unbounded loop"
                        Expect.isTrue (store.Controls session |> ok).paused "missing decisions eventually pause"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "fallback cannot invent completion"

                        Expect.isFalse execution.IsBusy "paused fallback does not spin")
                testCase "a malformed native decision records refusal without changing the goal"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None
                        let _, calls = stage store session [ GoalTool.declaration ] (decide "not json")
                        let call = List.exactlyOne calls
                        let _, attempt = store.ClaimCall(limits, call.id, Instant 4L) |> ok

                        refused
                            (store.CompleteCall(
                                limits,
                                attempt.id,
                                CallOutcome.Returned None,
                                Instant 5L,
                                goalBinding = bind
                            ))
                            "malformed arguments are rejected"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "invalid decision cannot finish"

                        Expect.isNone
                            (store.Goal session |> ok |> Option.get).lastDecision
                            "refusal does not record a decision"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).noProgress
                            1
                            "a malformed decision from the current request still consumes the bounded allowance"

                        let history, _ = store.Conversation(session, limits) |> ok

                        Expect.isTrue
                            (Context.closed (Transcript.appendInputs history (store.PendingInputs session |> ok)))
                            "refusal retains native pairing")
                testCase "a native decision requires a published tool and a sole tool call"
                <| fun () ->
                    for declarations, items in
                        [ [], [ native "decision" (decision "complete") ]
                          [ GoalTool.declaration ],
                          [ native "one" (decision "complete"); native "two" (decision "complete") ]
                          [ GoalTool.declaration
                            { GoalTool.declaration with
                                name = "other" } ],
                          [ native "decision" (decision "complete")
                            ModelItem.ToolCall
                                { name = "other"
                                  providerCallId = "other"
                                  arguments = text "{}" } ] ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root None

                            let _, model =
                                store.ClaimTurn(request store session declarations, "model", Instant 2L) |> ok

                            let allBind id (tool: ToolRequest) =
                                if tool.name = "goal_decide" then
                                    bind id tool
                                else
                                    Ok("other", ReplayPolicy.Repeatable, None)

                            match
                                store.CommitTurn(
                                    limits,
                                    model.id,
                                    response items StopReason.ToolUse,
                                    allBind,
                                    Instant 3L
                                )
                            with
                            | Error _ -> ()
                            | Ok(_, calls) ->
                                for call in
                                    calls
                                    |> List.filter (fun call ->
                                        match call.target with
                                        | CallTarget.Tool(tool, _) -> tool.name = "goal_decide"
                                        | _ -> false) do
                                    refused (finish store call) "unpublished or mixed decision is refused"

                            Expect.equal
                                (store.Goal session |> ok |> Option.get).state
                                GoalState.Active
                                "unauthorized decision has no goal effect")
                testCase "superseded and cancelled native decisions do not consume the progress allowance"
                <| fun () ->
                    for change in
                        [ "revision"
                          "guidance"
                          "consumed-guidance"
                          "new-model"
                          "cancelled-call"
                          "cancelled-parent" ] do
                        temporary (fun root ->
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root None

                            let model, calls =
                                stage store session [ GoalTool.declaration ] (decide (decision "complete"))

                            let _, attempt =
                                store.ClaimCall(limits, (List.exactlyOne calls).id, Instant 4L) |> ok

                            if change = "revision" then
                                control
                                    store
                                    session
                                    "revision"
                                    (SessionControl.Goal(
                                        Some
                                            { define None with
                                                objective = text "Use another artifact" }
                                    ))
                            elif change = "guidance" || change = "consumed-guidance" then
                                store.AdmitMessage(
                                    limits,
                                    { requestId = "guidance"
                                      selector = "main"
                                      source = source
                                      requestedWorkdir = None
                                      binding = (store.Session session |> ok |> Option.get).binding
                                      content = body "Use a different artifact." }
                                )
                                |> ok
                                |> ignore

                            if change = "cancelled-call" || change = "cancelled-parent" then
                                let id =
                                    if change = "cancelled-call" then
                                        (List.exactlyOne calls).id
                                    else
                                        model.call

                                store.Transact(fun transaction ->
                                    StoreRecords.execute
                                        transaction
                                        "UPDATE calls SET cancelled = 1 WHERE id = @id;"
                                        [ "@id", box (CallId.toText id) ]
                                    |> ignore)
                                |> ok
                            elif change = "consumed-guidance" || change = "new-model" then
                                store.PendingResults(limits, session) |> ok

                                if change = "new-model" then
                                    store.Transact(fun transaction ->
                                        StoreRecords.derivedInput
                                            transaction
                                            session
                                            model.call
                                            "fresh-work"
                                            InputKind.Continuation
                                            (body "Inspect another result."))
                                    |> ok
                                    |> ignore

                                stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                                |> ignore

                                if change = "consumed-guidance" then
                                    Expect.isEmpty
                                        (store.Transact(fun transaction -> GoalSnapshots.guidance transaction session)
                                         |> ok)
                                        "a newer Respond consumed the guidance before the old decision returned"

                            refused
                                (store.CompleteCall(
                                    limits,
                                    attempt.id,
                                    CallOutcome.Returned None,
                                    Instant 5L,
                                    goalBinding = bind
                                ))
                                "stale decision is refused"

                            let goal = store.Goal session |> ok |> Option.get
                            Expect.equal goal.state GoalState.Active "old decision cannot complete current goal"

                            Expect.equal
                                goal.revision
                                (if change = "revision" then 2L else 1L)
                                "revision remains correctly sourced"

                            Expect.equal goal.noProgress 0 (change + " is not a failure to make progress")

                            Expect.isFalse
                                (store.Controls session |> ok).paused
                                "stale completion cannot pause current work")
                testCase "a cleared decision cannot replay after restart"
                <| fun () ->
                    temporary (fun root ->
                        let session =
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root None

                            let _, calls =
                                stage store session [ GoalTool.declaration ] (decide (decision "complete"))

                            store.ClaimCall(limits, (List.exactlyOne calls).id, Instant 4L) |> ok |> ignore
                            control store session "clear" (SessionControl.Goal None)
                            session

                        use restored = Store.openDirectory root |> ok
                        let mutable turns = 0

                        let execution =
                            Execution(
                                restored,
                                settings
                                    (fun _ request _ ->
                                        turns <- turns + 1

                                        Expect.isFalse
                                            (request.tools |> List.exists (fun tool -> tool.name = "goal_decide"))
                                            "cleared goal no longer publishes decision tool"

                                        Task.FromResult(CallOutcome.Returned(response [] StopReason.Natural)))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 6L)
                            )

                        execution.Recover()
                        run execution session

                        Expect.equal
                            (restored.Goal session |> ok |> Option.get).state
                            GoalState.Cancelled
                            "clear persists"

                        Expect.equal turns 1 "clear control reaches one ordinary request without replaying the goal")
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
