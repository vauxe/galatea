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

    control store receipt.session "goal" (SessionControl.Goal(0L, Some(define deadline)))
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
    | "wait" -> """{"action":"wait","reason":"The user must supply a file.","calls":[]}"""
    | "complete" ->
        """{"action":"complete","reason":"The task is done, without configured verification.","versions":{},"evidence":[]}"""
    | "fail" -> """{"action":"fail","reason":"The required resource is unavailable."}"""
    | _ -> failtestf "Unknown fixture goal action: %s" action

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

    let _, calls, _ = store.CommitTurn(limits, model.id, output, bind, Instant 3L) |> ok
    model, calls

let private finish (store: Store) (call: Call) =
    let _, attempt = store.ClaimCall(limits, call.id, Instant 4L) |> ok

    store.CompleteCall(
        limits,
        attempt.id,
        CallOutcome.Returned(ToolOutput.Content None),
        Instant 5L,
        goalBinding = bind
    )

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

    store.CompleteCall(
        limits,
        attempt.id,
        CallOutcome.Returned(ToolOutput.Content(Some(body "Result obtained"))),
        Instant 7L
    )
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

                                        Expect.isTrue
                                            (request.conversation
                                             |> List.exists (function
                                                 | TranscriptItem.Input({ channel = "context" }, value) ->
                                                     (Content.preview value)
                                                         .Contains("Finish the task", StringComparison.Ordinal)
                                                 | _ -> false))
                                            "goal presentation supplies the objective independently of the continuation"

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
                testCase "a natural stop queues one continuation consumed by the next request"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None

                        stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                        |> ignore

                        let continuation = store.PrepareGoalWork(session, limits) |> ok |> Option.get
                        Expect.equal continuation.kind InputKind.Continuation "natural stop schedules more work"
                        Expect.isNone (store.PrepareGoalWork(session, limits) |> ok) "one continuation per stop"

                        let pending = store.PendingInputs session |> ok
                        let next = request store session [ GoalTool.declaration ]
                        Expect.equal next.inputs (pending |> List.map _.id) "the next request consumes queued work"
                        Expect.equal (store.Goal session |> ok |> Option.get).continuations 1 "one allowance consumed"

                        recordDecision store session (decision "complete")

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Completed
                            "the next ordinary model request can complete")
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
                                   calls = [ CallId.toText job.id ] |}

                        recordDecision store session waiting

                        Expect.isNone
                            (store.PrepareGoalWork(session, limits) |> ok)
                            "unfinished work does not cause polling requests"

                        let _, work = store.ClaimCall(limits, job.id, Instant 6L) |> ok

                        store.CompleteCall(
                            limits,
                            work.id,
                            CallOutcome.Returned(ToolOutput.Content(Some(body "Result obtained"))),
                            Instant 7L
                        )
                        |> ok
                        |> ignore

                        Expect.isFalse (store.HasUsefulInput session |> ok) "internal result has no ordinary message"
                        let continuation = store.PrepareGoalWork(session, limits) |> ok |> Option.get

                        Expect.equal
                            continuation.kind
                            InputKind.Continuation
                            "settled waiting work wakes the main model"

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
                                   calls = [ CallId.toText job.id ] |})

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
                testCase "goal contract rejects obsolete actions and extra fields"
                <| fun () ->
                    let declaration = GoalTool.declaration

                    let changed =
                        ToolDeclaration.create declaration.name declaration.description (text "{}")

                    Expect.notEqual
                        changed.contractKey
                        GoalTool.fingerprint
                        "a changed schema changes the contract identity"

                    for raw in
                        [ """{"action":"continue","reason":"More work","next":"Inspect"}"""
                          """{"action":"wait","reason":"Need input"}"""
                          """{"action":"wait","reason":"Need input","calls":[],"next":"Input"}"""
                          """{"action":"wait","reason":"Need input","calls":[],"progress":[]}"""
                          """{"action":"wait","reason":"Need input","calls":[],"relevant":[]}"""
                          """{"action":"complete","reason":"Done","versions":{},"evidence":[],"progress":[]}"""
                          """{"action":"fail","reason":"Unavailable","calls":[]}""" ] do
                        Expect.isError
                            (GoalTool.decodeArguments limits (text raw))
                            "obsolete or action-inapplicable fields"

                    for action in [ "wait"; "complete"; "fail" ] do
                        Expect.isOk (GoalTool.decodeArguments limits (text (decision action))) "v2 action is accepted"
                testCase "clearing a goal retires its automatic continuation without further dispatch"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None

                        stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                        |> ignore

                        let continuation = store.PrepareGoalWork(session, limits) |> ok |> Option.get
                        Expect.isTrue (store.HasUsefulInput session |> ok) "automatic continuation can run"

                        control store session "clear" (SessionControl.Goal(1L, None))

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Cancelled
                            "clearing ends the goal"

                        Expect.isFalse (store.HasUsefulInput session |> ok) "cleared work cannot wake the model"

                        Expect.isNone
                            (store.PrepareGoalWork(session, limits) |> ok)
                            "cleared goal cannot schedule work"

                        Expect.isFalse
                            (store.PendingInputs session
                             |> ok
                             |> List.exists (fun input -> input.id = continuation.id))
                            "the tracked continuation is retired"

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ _ _ -> failtest "Cleared goal cannot dispatch another model request")
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        run execution session
                        Expect.isFalse execution.IsBusy "cleared continuation does not keep execution busy")
                testCase "valid tool rounds preserve the allowance and natural stops consume it"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session = prepare store root None

                        control
                            store
                            session
                            "tools"
                            (SessionControl.Bind
                                { BindingChange.empty with
                                    tools = Some(set [ "job" ]) })

                        stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                        |> ignore

                        store.PrepareGoalWork(session, limits) |> ok |> Option.get |> ignore
                        let mutable turns = 0

                        let job =
                            { declaration =
                                { name = "job"
                                  description = "Observe the next result."
                                  inputSchema = text "{}"
                                  contractKey = "job" }
                              isAvailable = fun _ -> true
                              bind = ToolAdapter.binding "job" ReplayPolicy.Repeatable (fun _ _ -> Ok None)
                              reconcile = None
                              execute =
                                fun _ _ _ ->
                                    Task.FromResult(CallOutcome.Returned(ToolOutput.Content(Some(body "Observed.")))) }

                        let config =
                            settings
                                (fun _ _ _ ->
                                    turns <- turns + 1
                                    let used = (store.Goal session |> ok |> Option.get).continuations
                                    Expect.equal used 1 "tool rounds do not charge or reset the consumed allowance"

                                    let output =
                                        if turns <= 4 then
                                            response
                                                [ ModelItem.ToolCall
                                                      { name = "job"
                                                        providerCallId = "job-" + string turns
                                                        arguments = text "{}" } ]
                                                StopReason.ToolUse
                                        else
                                            response [] StopReason.Natural

                                    Task.FromResult(CallOutcome.Returned output))
                                (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                (fun () -> Instant 5L)

                        let execution = Execution(store, { config with tools = [ job ] })
                        run execution session
                        Expect.equal turns 5 "four tool rounds and one further natural stop execute"
                        Expect.equal (store.Goal session |> ok |> Option.get).continuations 2 "only stops charge it"
                        Expect.isTrue (store.Controls session |> ok).paused "the bounded run pauses at its limit"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "pause is not completion")
                testCase "waiting preserves the consumed continuation allowance"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok

                        store.Configure
                            { ExecutionLimits.defaults with
                                maxGoalContinuations = 2 }

                        let session = prepare store root None

                        stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                        |> ignore

                        store.PrepareGoalWork(session, limits) |> ok |> Option.get |> ignore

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
                                   calls = [ CallId.toText job.id ] |})

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).continuations
                            1
                            "waiting neither consumes nor renews the allowance"

                        completeInternal store job
                        store.PrepareGoalWork(session, limits) |> ok |> Option.get |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).continuations
                            1
                            "waking neither consumes nor renews the allowance"

                        stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                        |> ignore

                        store.PrepareGoalWork(session, limits) |> ok |> Option.get |> ignore

                        Expect.isTrue
                            (store.Controls session |> ok).paused
                            "a later continuation reaches the same limit")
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
                                        Task.FromResult(CallOutcome.Returned(response [] StopReason.Natural)))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        run execution session
                        Expect.equal turns 2 "continuations remain bounded"
                        Expect.isTrue (store.Controls session |> ok).paused "the continuation limit pauses work"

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
                            "waiting for new input remains idle"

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
                        control store session "clear" (SessionControl.Goal(1L, None))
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
                testCase "natural-stop continuation is durable and deduplicated across restart"
                <| fun () ->
                    temporary (fun root ->
                        let session, continuation =
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root None

                            stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                            |> ignore

                            let continuation = store.PrepareGoalWork(session, limits) |> ok |> Option.get
                            Expect.equal (store.Goal session |> ok |> Option.get).continuations 1 "stop charge commits"
                            session, continuation.id

                        use restored = Store.openDirectory root |> ok

                        Expect.isNone
                            (restored.PrepareGoalWork(session, limits) |> ok)
                            "restart cannot charge the stop twice"

                        let queued =
                            restored.PendingInputs session
                            |> ok
                            |> List.filter (fun input -> input.kind = InputKind.Continuation)

                        Expect.equal (queued |> List.map _.id) [ continuation ] "the same durable wake survives"
                        let mutable turns = 0

                        let execution =
                            Execution(
                                restored,
                                settings
                                    (fun _ _ _ ->
                                        turns <- turns + 1
                                        Task.FromResult(CallOutcome.Returned(decide (decision "complete"))))
                                    (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                    (fun () -> Instant 5L)
                            )

                        execution.Recover()
                        run execution session
                        Expect.equal turns 1 "the persisted continuation dispatches once"
                        let goal = restored.Goal session |> ok |> Option.get
                        Expect.equal goal.state GoalState.Completed "recovered work can complete"
                        Expect.equal goal.continuations 1 "completion adds no continuation charge")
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
                                CallOutcome.Returned(ToolOutput.Content None),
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
                            (store.Goal session |> ok |> Option.get).continuations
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
                            | Ok(_, calls, _) ->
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
                testCase "superseded and cancelled native decisions do not consume the continuation allowance"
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
                                        1L,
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
                                store.PendingResults(limits, session, Instant Int64.MaxValue, TimeSpan.Zero)
                                |> ok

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
                                    Expect.isFalse
                                        (store.PendingInputs session
                                         |> ok
                                         |> List.exists (fun input -> input.kind = InputKind.Message))
                                        "a newer Respond consumed the guidance before the old decision returned"

                            refused
                                (store.CompleteCall(
                                    limits,
                                    attempt.id,
                                    CallOutcome.Returned(ToolOutput.Content None),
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

                            Expect.equal goal.continuations 0 (change + " does not consume the continuation allowance")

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
                            control store session "clear" (SessionControl.Goal(1L, None))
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
