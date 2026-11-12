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

let private source = InputSource.User

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-goal-loop-" + Guid.NewGuid().ToString("N"))

        try
            return! action root
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let private define () = (text "Finish the task")

let private control (store: Store) session id value =
    store.ApplyControl(limits, session, id, source, value, Instant 1L)
    |> ok
    |> ignore

let private prepare (store: Store) root =
    let receipt =
        store.AdmitMessage(
            limits,
            { requestId = "start"
              selector = "main"
              requestedWorkdir = None
              binding =
                { model = "test"
                  dialect = "test"
                  reasoningEffort = None
                  workingDirectory = root
                  tools = Set.empty }
              content = body "Please work on it." }
        )
        |> ok

    control store receipt.session "goal" (SessionControl.Goal(0L, Some(define ())))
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
    | "wait" -> """{"action":"wait","reason":"The user must supply a file.","observations":[]}"""
    | "complete" -> """{"action":"complete","reason":"The task is done, without configured verification."}"""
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
        Ok(CallResources.execution None)
    else
        Error "No configured tools"

let private settings model clock =
    { context = ContextPolicy.defaults
      contentLimits = limits
      model =
        fun _ ->
            { imageDetailPolicy = ImageDetailPolicy.PerImage
              turn = model }

      tools = []
      prefix = fun _ -> body "instructions"

      notify = ignore
      clock = clock
      operationTimeout = TimeSpan.FromSeconds 3.
      inlineResultBytes = 4096L

      limits =
        { ExecutionLimits.defaults with
            maxGoalContinuations = 2 } }


let private run (execution: Execution) session =
    task {
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
        return! execution.RunUntilIdle(session, timeout.Token)
    }

let private request (store: Store) session declarations =
    let inputs = store.PendingInputs session |> ok
    let history, envelopes = store.Conversation(session, limits) |> ok

    { facts =
        { session = session
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          binding = (store.Session session |> ok |> Option.get).binding
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = declarations
          inputs = inputs |> List.map (fun (input: Input) -> input.id) }
      conversation = Transcript.appendInputs history inputs
      envelopes = envelopes }

let private stage (store: Store) session declarations output =
    let _, model =
        store.BeginModelStep(request store session declarations, Instant 2L) |> ok

    let _, calls, _ = store.CommitTurn(limits, model.id, output, bind, Instant 3L) |> ok
    model, calls

let private finish (store: Store) (call: Call) =
    let _, observation = store.StartTool(call.id, Instant 4L) |> ok

    store.CompleteTool(limits, observation.id, CallOutcome.Returned None, Instant 5L)

let private recordDecision store session raw =
    let _, calls = stage store session [ GoalTool.declaration ] (decide raw)
    finish store (List.exactlyOne calls) |> ok |> ignore

let private refused result message =
    let (completed: CallObservation), _ = result |> ok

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
              resources = CallResources.execution None }

        StoreRecords.enqueueTool transaction call
        call)
    |> ok

let private completeInternal (store: Store) (call: Call) =
    let _, observation = store.StartTool(call.id, Instant 6L) |> ok

    store.CompleteTool(limits, observation.id, CallOutcome.Returned(Some(body "Result obtained")), Instant 7L)
    |> ok
    |> ignore

let tests =
    testList
        "goal loop"
        [ testList
              "integration"
              [ testCaseTask "an open goal completes through a native tool in one model request"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root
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
                                                        (request.tools
                                                         |> List.exists (fun tool -> tool.name = "goal_decide"))
                                                        "native tool is published"

                                                    Expect.isTrue
                                                        (request.conversation
                                                         |> List.exists (function
                                                             | TranscriptItem.Input(InputSource.Runtime "context",
                                                                                    value) ->
                                                                 (Content.preview value)
                                                                     .Contains(
                                                                         "Finish the task",
                                                                         StringComparison.Ordinal
                                                                     )
                                                             | _ -> false))
                                                        "goal presentation supplies the objective independently of the continuation"

                                                    Task.FromResult(
                                                        CallOutcome.Returned(decide (decision "complete"))
                                                    ))

                                                (fun () -> Instant 5L)
                                        )

                                    do! run execution session
                                    Expect.equal turns 1 "completion does not request another model"
                                    let goal = store.Goal session |> ok |> Option.get
                                    Expect.equal goal.state GoalState.Completed "native decision commits"
                                    Expect.isSome goal.lastDecision "decision CallObservation is retained"

                                    Expect.isFalse
                                        (store.HasUsefulInput session |> ok)
                                        "terminal receipt does not wake another request"

                                    let history, _ = store.Conversation(session, limits) |> ok

                                    Expect.isTrue
                                        (Context.closed (
                                            Transcript.appendInputs history (store.PendingInputs session |> ok)
                                        ))
                                        "native call and receipt are paired"

                                    return
                                        Expect.isTrue
                                            (history
                                             |> List.exists (function
                                                 | TranscriptItem.ToolCall _ -> true
                                                 | _ -> false))
                                            "native call remains in history"
                                })

                    }
                testCaseTask "a natural stop queues one continuation consumed by the next request"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root

                                    stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                                    |> ignore

                                    let continuation = store.PrepareContinuation(session, limits) |> ok |> Option.get

                                    Expect.equal
                                        continuation.kind
                                        InputKind.Continuation
                                        "natural stop schedules more work"

                                    Expect.isNone
                                        (store.PrepareContinuation(session, limits) |> ok)
                                        "one continuation per stop"

                                    let pending = store.PendingInputs session |> ok
                                    let next = request store session [ GoalTool.declaration ]

                                    Expect.equal
                                        next.inputs
                                        (pending |> List.map _.id)
                                        "the next request consumes queued work"

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).continuations
                                        1
                                        "one allowance consumed"

                                    recordDecision store session (decision "complete")

                                    return
                                        Expect.equal
                                            (store.Goal session |> ok |> Option.get).state
                                            GoalState.Completed
                                            "the next ordinary model request can complete"
                                })

                    }
                testCaseTask "waiting observations do not create executable dependencies"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root

                                    let job =
                                        store.Transact(fun transaction ->
                                            let call =
                                                { id = CallId.derive [ "pending-job" ] |> ok
                                                  session = session
                                                  position = StoreRecords.nextPosition transaction
                                                  parent = None
                                                  target =
                                                    CallTarget.Tool({ name = "job"; arguments = text "{}" }, None)
                                                  binding =
                                                    (StoreRecords.sessionIn transaction session |> Option.get).binding
                                                  resources = CallResources.execution None }

                                            StoreRecords.enqueueTool transaction call
                                            call)
                                        |> ok

                                    let waiting =
                                        System.Text.Json.JsonSerializer.Serialize
                                            {| action = "wait"
                                               reason = "Await the job."
                                               observations = [ CallId.toText job.id ] |}

                                    recordDecision store session waiting

                                    Expect.isNone
                                        (store.PrepareContinuation(session, limits) |> ok)
                                        "unfinished work does not cause polling requests"

                                    let _, work = store.StartTool(job.id, Instant 6L) |> ok

                                    store.CompleteTool(
                                        limits,
                                        work.id,
                                        CallOutcome.Returned(Some(body "Result obtained")),
                                        Instant 7L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isFalse
                                        (store.HasUsefulInput session |> ok)
                                        "internal result has no ordinary message"

                                    Expect.isNone
                                        (store.PrepareContinuation(session, limits) |> ok)
                                        "settlement cannot interpret the waiting reason"

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).state
                                        GoalState.Waiting
                                        "waiting remains open"

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).observations
                                        [ job.id ]
                                        "cited observation retained"

                                    control store session "pause" SessionControl.Pause |> ignore
                                    let binding = (store.Session session |> ok |> Option.get).binding

                                    store.AdmitMessage(
                                        limits,
                                        { requestId = "guidance"
                                          selector = "main"
                                          requestedWorkdir = None
                                          binding = binding
                                          content = body "Continue with the result." }
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).state
                                        GoalState.Active
                                        "guidance wakes goal"

                                    Expect.isTrue
                                        (store.Controls session |> ok).paused
                                        "guidance preserves explicit pause"

                                    Expect.isNone
                                        (store.PrepareContinuation(session, limits) |> ok)
                                        "queued guidance needs no extra continuation"

                                    control store session "resume" SessionControl.Resume |> ignore
                                    recordDecision store session (decision "complete")

                                    return
                                        Expect.equal
                                            (store.Goal session |> ok |> Option.get).state
                                            GoalState.Completed
                                            "fresh decision completes"
                                })

                    }
                testCaseTask "settled observations do not restart a waiting Goal"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root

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
                                               observations = [ CallId.toText job.id ] |})

                                    completeInternal store job

                                    Expect.isFalse
                                        (store.HasContinuation session |> ok)
                                        "observations never schedule continuation"

                                    Expect.isNone
                                        (store.PrepareContinuation(session, limits) |> ok)
                                        "no unusable continuation is queued"

                                    let execution =
                                        Execution(
                                            store,
                                            settings
                                                (fun _ _ _ -> failtest "Waiting Goal cannot dispatch")

                                                (fun () -> Instant 8L)
                                        )

                                    return
                                        Expect.isFalse
                                            execution.IsBusy
                                            "waiting without new guidance does not spin the host"
                                })

                    }
                testCaseTask "completion cites shared history but refuses missing and later invocation references"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root
                                    let missing = CallId.derive [ "missing-observation" ] |> ok

                                    let raw id =
                                        System.Text.Json.JsonSerializer.Serialize
                                            {| action = "complete"
                                               reason = "My conclusion."
                                               observations = [ CallId.toText id ] |}

                                    let _, calls = stage store session [ GoalTool.declaration ] (decide (raw missing))
                                    refused (finish store calls.Head) "missing observation is a tool refusal"

                                    let other =
                                        store.AdmitMessage(
                                            limits,
                                            { requestId = "other-session"
                                              selector = "other"
                                              requestedWorkdir = None
                                              binding = (store.Session session |> ok |> Option.get).binding
                                              content = body "Independent work" }
                                        )
                                        |> ok

                                    let future = CallId.derive [ "observed" ] |> ok
                                    let _, calls = stage store session [ GoalTool.declaration ] (decide (raw future))

                                    let observed =
                                        internalCall
                                            store
                                            other.session
                                            "observed"
                                            (CallTarget.Tool({ name = "job"; arguments = text "{}" }, None))

                                    completeInternal store observed

                                    refused
                                        (finish store calls.Head)
                                        "a later invocation cannot justify an earlier decision"

                                    recordDecision store session (raw observed.id)
                                    let goal = store.Goal session |> ok |> Option.get
                                    Expect.equal goal.state GoalState.Completed "model judgment is recorded"
                                    Expect.equal goal.observations [ observed.id ] "observation identity survives"

                                    Expect.equal
                                        (store.Goal other.session |> ok)
                                        None
                                        "citing history does not control the other Session"

                                    return
                                        Expect.isFalse
                                            ((store.Calls() |> ok)
                                             |> List.exists (fun (call, _) ->
                                                 match call.target with
                                                 | CallTarget.Tool(tool, _) -> tool.name = "check"
                                                 | _ -> false))
                                            "completion does not admit automatic checks"
                                })

                    }
                testCase "goal contract rejects obsolete actions and extra fields"
                <| fun () ->
                    let declaration = GoalTool.declaration

                    let changed =
                        ToolDeclaration.create declaration.name declaration.description (text "{}")

                    Expect.notEqual
                        changed.contractKey
                        GoalTool.declaration.contractKey
                        "a changed schema changes the contract identity"

                    for raw in
                        [ """{"action":"continue","reason":"More work","next":"Inspect"}"""
                          """{"action":"wait","reason":"Need input","observations":[],"next":"Input"}"""
                          """{"action":"wait","reason":"Need input","observations":[],"progress":[]}"""
                          """{"action":"wait","reason":"Need input","observations":[],"relevant":[]}"""
                          """{"action":"complete","reason":"Done","evidence":[]}"""
                          """{"action":"fail","reason":"Unavailable","calls":[]}""" ] do
                        Expect.isError
                            (GoalTool.decodeArguments limits (text raw))
                            "obsolete or action-inapplicable fields"

                    for action in [ "wait"; "complete"; "fail" ] do
                        Expect.isOk
                            (GoalTool.decodeArguments limits (text (decision action)))
                            "each current action is accepted"
                testCaseTask "clearing a goal retires its automatic continuation without further dispatch"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root

                                    stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                                    |> ignore

                                    let continuation = store.PrepareContinuation(session, limits) |> ok |> Option.get
                                    Expect.isTrue (store.HasUsefulInput session |> ok) "automatic continuation can run"
                                    control store session "clear" (SessionControl.Goal(1L, None))

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).state
                                        GoalState.Cancelled
                                        "clearing ends the goal"

                                    Expect.isFalse
                                        (store.HasUsefulInput session |> ok)
                                        "cleared work cannot wake the model"

                                    Expect.isNone
                                        (store.PrepareContinuation(session, limits) |> ok)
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
                                                (fun _ _ _ ->
                                                    failtest "Cleared goal cannot dispatch another model request")

                                                (fun () -> Instant 5L)
                                        )

                                    do! run execution session

                                    return
                                        Expect.isFalse
                                            execution.IsBusy
                                            "cleared continuation does not keep execution busy"
                                })

                    }
                testCaseTask "valid tool rounds preserve the allowance and natural stops consume it"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root

                                    control
                                        store
                                        session
                                        "tools"
                                        (SessionControl.Bind
                                            { BindingChange.empty with
                                                tools = Some(set [ "job" ]) })

                                    stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                                    |> ignore

                                    store.PrepareContinuation(session, limits) |> ok |> Option.get |> ignore
                                    let mutable turns = 0

                                    let job =
                                        { declaration =
                                            { name = "job"
                                              description = "Observe the next result."
                                              inputSchema = text "{}"
                                              contractKey = "job" }
                                          summarize = CallSummary.generic
                                          prepare =
                                            fun _ _ ->
                                                Ok
                                                    { resources = CallResources.execution None
                                                      run =
                                                        fun _ _ ->
                                                            Task.FromResult(
                                                                CallOutcome.Returned(Some(body "Observed."))
                                                            ) } }

                                    let config =
                                        settings
                                            (fun _ _ _ ->
                                                turns <- turns + 1
                                                let used = (store.Goal session |> ok |> Option.get).continuations

                                                Expect.equal
                                                    used
                                                    1
                                                    "tool rounds do not charge or reset the consumed allowance"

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

                                            (fun () -> Instant 5L)

                                    let execution = Execution(store, { config with tools = [ job ] })
                                    do! run execution session
                                    Expect.equal turns 5 "four tool rounds and one further natural stop execute"

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).continuations
                                        2
                                        "only stops charge it"

                                    Expect.isTrue
                                        (store.Controls session |> ok).paused
                                        "the bounded run pauses at its limit"

                                    return
                                        Expect.equal
                                            (store.Goal session |> ok |> Option.get).state
                                            GoalState.Active
                                            "pause is not completion"
                                })

                    }
                testCaseTask "waiting preserves the consumed continuation allowance"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok

                                    store.Configure
                                        { ExecutionLimits.defaults with
                                            maxGoalContinuations = 2 }

                                    let session = prepare store root

                                    stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                                    |> ignore

                                    store.PrepareContinuation(session, limits) |> ok |> Option.get |> ignore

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
                                               observations = [ CallId.toText job.id ] |})

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).continuations
                                        1
                                        "waiting neither consumes nor renews the allowance"

                                    completeInternal store job

                                    Expect.isNone
                                        (store.PrepareContinuation(session, limits) |> ok)
                                        "no dependency polling"

                                    let binding = (store.Session session |> ok |> Option.get).binding

                                    store.AdmitMessage(
                                        limits,
                                        { requestId = "guidance"
                                          selector = "main"
                                          requestedWorkdir = None
                                          binding = binding
                                          content = body "Continue." }
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).continuations
                                        1
                                        "waking neither consumes nor renews the allowance"

                                    stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                                    |> ignore

                                    store.PrepareContinuation(session, limits) |> ok |> Option.get |> ignore

                                    return
                                        Expect.isTrue
                                            (store.Controls session |> ok).paused
                                            "a later continuation reaches the same limit"
                                })

                    }
                testCaseTask "bounded continuation pauses and resume permits another bounded run"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root
                                    let mutable turns = 0

                                    let execution =
                                        Execution(
                                            store,
                                            settings
                                                (fun _ _ _ ->
                                                    turns <- turns + 1

                                                    Task.FromResult(
                                                        CallOutcome.Returned(response [] StopReason.Natural)
                                                    ))

                                                (fun () -> Instant 5L)
                                        )

                                    do! run execution session
                                    Expect.equal turns 2 "continuations remain bounded"

                                    Expect.isTrue
                                        (store.Controls session |> ok).paused
                                        "the continuation limit pauses work"

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).state
                                        GoalState.Active
                                        "pause is not completion"

                                    control store session "resume" SessionControl.Resume
                                    do! run execution session
                                    Expect.equal turns 4 "resume resets bounded allowance"

                                    return
                                        Expect.equal
                                            (store.PendingInputs session
                                             |> ok
                                             |> List.filter (fun input -> input.kind = InputKind.Continuation))
                                                .Length
                                            1
                                            "one queued continuation"
                                })

                    }
                testCaseTask "waiting survives restart without another decision request"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let mutable turns = 0

                                    let config =
                                        settings
                                            (fun _ _ _ ->
                                                turns <- turns + 1
                                                Task.FromResult(CallOutcome.Returned(decide (decision "wait"))))

                                            (fun () -> Instant 5L)

                                    let! session =
                                        task {
                                            use store = Store.openDirectory root |> ok
                                            let session = prepare store root
                                            do! run (Execution(store, config)) session

                                            Expect.equal
                                                (store.Goal session |> ok |> Option.get).state
                                                GoalState.Waiting
                                                "waiting is explicit"

                                            return session
                                        }

                                    use restored = Store.openDirectory root |> ok
                                    let execution = Execution(restored, config)
                                    execution.Recover()
                                    do! run execution session
                                    Expect.equal turns 1 "waiting receipt and restart do not wake the model"

                                    Expect.isNone
                                        (restored.PrepareContinuation(session, limits) |> ok)
                                        "waiting for new input remains idle"

                                    Expect.isFalse execution.IsBusy "waiting does not spin"
                                    Expect.isFalse execution.HasPendingWork "waiting for user does not keep the host"

                                    let attention =
                                        restored.ListSessions(false, None, None, None, None, 1, attentionOnly = true)
                                        |> ok

                                    Expect.equal
                                        attention.sessions.Head.session.id
                                        session
                                        "waiting receives attention"

                                    Expect.equal
                                        attention.sessions.Head.state
                                        SessionState.Paused
                                        "restart suspension is distinct from waiting for input"

                                    Expect.equal attention.sessions.Head.priority 0 "waiting receives priority"

                                    return
                                        Expect.equal
                                            attention.sessions.Head.activity
                                            "Paused"
                                            "restart suspension is visible"
                                })

                    }
                testCaseTask "a waiting goal has no timed transition and does not keep a script draining"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root

                                    let execution =
                                        Execution(
                                            store,
                                            settings
                                                (fun _ _ _ ->
                                                    Task.FromResult(CallOutcome.Returned(decide (decision "wait"))))

                                                (fun () -> Instant 5L)
                                        )

                                    do! run execution session

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).state
                                        GoalState.Waiting
                                        "goal waits"

                                    let snapshot = store.SessionStatus session |> ok |> Option.get

                                    let waiting =
                                        store.ListSessions(false, None, None, Some SessionState.Waiting, None, 10)
                                        |> ok

                                    Expect.equal
                                        snapshot.state
                                        SessionState.Waiting
                                        "Session state includes Goal waiting"

                                    Expect.equal
                                        (waiting.sessions |> List.map _.session.id)
                                        [ session ]
                                        "waiting filter agrees with snapshot"

                                    Expect.stringStarts
                                        waiting.sessions.Head.activity
                                        "Waiting: "
                                        "activity describes the waiting reason"

                                    Expect.isFalse
                                        execution.HasPendingWork
                                        "waiting requires guidance instead of time-based polling"

                                    control store session "clear" (SessionControl.Goal(1L, None))
                                    do! run execution session
                                    return Expect.isFalse execution.HasPendingWork "clear leaves no automatic work"
                                })

                    }
                testCaseTask "failure produces a truthful outcome without another model request"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root
                                    let mutable turns = 0

                                    let execution =
                                        Execution(
                                            store,
                                            settings
                                                (fun _ _ _ ->
                                                    turns <- turns + 1
                                                    Task.FromResult(CallOutcome.Returned(decide (decision "fail"))))

                                                (fun () -> Instant 5L)
                                        )

                                    do! run execution session
                                    Expect.equal turns 1 "failure does not add a model request"

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).state
                                        GoalState.Failed
                                        "failure is explicit"

                                    return
                                        Expect.isFalse
                                            (store.HasUsefulInput session |> ok)
                                            "failed receipt does not wake the model"
                                })

                    }
                testCaseTask "natural-stop continuation is durable and deduplicated across restart"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let session, continuation =
                                        use store = Store.openDirectory root |> ok
                                        let session = prepare store root

                                        stage store session [ GoalTool.declaration ] (response [] StopReason.Natural)
                                        |> ignore

                                        let continuation =
                                            store.PrepareContinuation(session, limits) |> ok |> Option.get

                                        Expect.equal
                                            (store.Goal session |> ok |> Option.get).continuations
                                            1
                                            "stop charge commits"

                                        session, continuation.id

                                    use restored = Store.openDirectory root |> ok

                                    Expect.isNone
                                        (restored.PrepareContinuation(session, limits) |> ok)
                                        "restart cannot charge the stop twice"

                                    let queued =
                                        restored.PendingInputs session
                                        |> ok
                                        |> List.filter (fun input -> input.kind = InputKind.Continuation)

                                    Expect.equal
                                        (queued |> List.map _.id)
                                        [ continuation ]
                                        "the same durable wake survives"

                                    let mutable turns = 0

                                    let execution =
                                        Execution(
                                            restored,
                                            settings
                                                (fun _ _ _ ->
                                                    turns <- turns + 1

                                                    Task.FromResult(
                                                        CallOutcome.Returned(decide (decision "complete"))
                                                    ))

                                                (fun () -> Instant 5L)
                                        )

                                    execution.Recover()
                                    do! run execution session
                                    Expect.equal turns 0 "restart does not dispatch the persisted continuation"

                                    restored.ApplyControl(
                                        limits,
                                        session,
                                        "resume",
                                        source,
                                        SessionControl.Resume,
                                        Instant 5L
                                    )
                                    |> ok
                                    |> ignore

                                    do! run execution session
                                    Expect.equal turns 1 "explicit resume dispatches the continuation once"
                                    let goal = restored.Goal session |> ok |> Option.get
                                    Expect.equal goal.state GoalState.Completed "recovered work can complete"

                                    return
                                        Expect.equal
                                            goal.continuations
                                            0
                                            "explicit resume resets the continuation count"
                                })

                    }
                testCaseTask "a malformed native decision records refusal without changing the goal"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let session = prepare store root
                                    let _, calls = stage store session [ GoalTool.declaration ] (decide "not json")
                                    let call = List.exactlyOne calls
                                    let _, observation = store.StartTool(call.id, Instant 4L) |> ok

                                    refused
                                        (store.CompleteTool(
                                            limits,
                                            observation.id,
                                            CallOutcome.Returned None,
                                            Instant 5L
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

                                    return
                                        Expect.isTrue
                                            (Context.closed (
                                                Transcript.appendInputs history (store.PendingInputs session |> ok)
                                            ))
                                            "refusal retains native pairing"
                                })

                    }
                testCaseTask "a native decision requires a published tool and a sole tool call"
                <| fun () ->
                    task {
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
                            do!
                                temporary (fun root ->
                                    task {
                                        use store = Store.openDirectory root |> ok
                                        let session = prepare store root

                                        let _, model =
                                            store.BeginModelStep(request store session declarations, Instant 2L) |> ok

                                        let allBind id (tool: ToolRequest) =
                                            if tool.name = "goal_decide" then
                                                bind id tool
                                            else
                                                Ok(CallResources.execution None)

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

                                        return
                                            Expect.equal
                                                (store.Goal session |> ok |> Option.get).state
                                                GoalState.Active
                                                "unauthorized decision has no goal effect"
                                    })

                    }
                testCaseTask "superseded and cancelled native decisions do not consume the continuation allowance"
                <| fun () ->
                    task {
                        for change in [ "revision"; "guidance"; "cancelled-call"; "cancelled-parent" ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        use store = Store.openDirectory root |> ok
                                        let session = prepare store root

                                        let model, calls =
                                            stage store session [ GoalTool.declaration ] (decide (decision "complete"))

                                        let _, observation =
                                            store.StartTool((List.exactlyOne calls).id, Instant 4L) |> ok

                                        if change = "revision" then
                                            control
                                                store
                                                session
                                                "revision"
                                                (SessionControl.Goal(1L, Some(text "Use another artifact")))
                                        else if change = "guidance" then
                                            store.AdmitMessage(
                                                limits,
                                                { requestId = "guidance"
                                                  selector = "main"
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
                                                    model.id

                                            store.Transact(fun transaction ->
                                                StoreRecords.execute
                                                    transaction
                                                    "UPDATE calls SET cancelled = 1 WHERE id = @id;"
                                                    [ "@id", box (CallId.toText id) ]
                                                |> ignore)
                                            |> ok

                                        if change = "guidance" then
                                            Expect.isError
                                                (store.BeginModelStep(
                                                    request store session [ GoalTool.declaration ],
                                                    Instant 4L
                                                ))
                                                "new guidance cannot bypass the initial tool-result barrier"

                                        refused
                                            (store.CompleteTool(
                                                limits,
                                                observation.id,
                                                CallOutcome.Returned None,
                                                Instant 5L
                                            ))
                                            "stale decision is refused"

                                        let goal = store.Goal session |> ok |> Option.get

                                        Expect.equal
                                            goal.state
                                            GoalState.Active
                                            "old decision cannot complete current goal"

                                        Expect.equal
                                            goal.revision
                                            (if change = "revision" then 2L else 1L)
                                            "revision remains correctly sourced"

                                        Expect.equal
                                            goal.continuations
                                            0
                                            (change + " does not consume the continuation allowance")

                                        return
                                            Expect.isFalse
                                                (store.Controls session |> ok).paused
                                                "stale completion cannot pause current work"
                                    })

                    }
                testCaseTask "a cleared decision cannot replay after restart"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let session =
                                        use store = Store.openDirectory root |> ok
                                        let session = prepare store root

                                        let _, calls =
                                            stage store session [ GoalTool.declaration ] (decide (decision "complete"))

                                        store.StartTool((List.exactlyOne calls).id, Instant 4L) |> ok |> ignore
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
                                                        (request.tools
                                                         |> List.exists (fun tool -> tool.name = "goal_decide"))
                                                        "cleared goal no longer publishes decision tool"

                                                    Task.FromResult(
                                                        CallOutcome.Returned(response [] StopReason.Natural)
                                                    ))

                                                (fun () -> Instant 6L)
                                        )

                                    execution.Recover()
                                    do! run execution session

                                    Expect.equal
                                        (restored.Goal session |> ok |> Option.get).state
                                        GoalState.Cancelled
                                        "clear persists"

                                    Expect.equal turns 0 "restart does not consume retained guidance"

                                    restored.ApplyControl(
                                        limits,
                                        session,
                                        "resume",
                                        source,
                                        SessionControl.Resume,
                                        Instant 6L
                                    )
                                    |> ok
                                    |> ignore

                                    do! run execution session

                                    return
                                        Expect.equal
                                            turns
                                            1
                                            "explicit resume reaches one ordinary request without replaying the goal"
                                })

                    }
                testCaseTask "pause preserves goals and close cancels them without delivery work"
                <| fun () ->
                    task {
                        for close in [ false; true ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        let! session, expected =
                                            task {
                                                use store = Store.openDirectory root |> ok
                                                let session = prepare store root

                                                control
                                                    store
                                                    session
                                                    "stop"
                                                    (if close then SessionControl.Close else SessionControl.Pause)

                                                let observed = ResizeArray<Goal>()

                                                let config =
                                                    { settings
                                                          (fun _ _ _ -> failtest "No model dispatch after stop")
                                                          (fun () -> Instant 11L) with
                                                        notify =
                                                            function
                                                            | RuntimeEvent.SessionChanged id ->
                                                                store.Goal id |> ok |> Option.iter observed.Add
                                                            | _ -> () }

                                                let execution = Execution(store, config)
                                                do! run execution session
                                                do! run execution session
                                                let expected = if close then GoalState.Cancelled else GoalState.Active

                                                Expect.equal
                                                    (store.Goal session |> ok |> Option.get).state
                                                    expected
                                                    "pause preserves continuation authority"

                                                Expect.all
                                                    observed
                                                    (fun goal -> goal.state = expected)
                                                    "no false success"

                                                Expect.isEmpty (store.Calls() |> ok) "goal notices create no Calls"

                                                Expect.isEmpty
                                                    (store.Observations() |> ok)
                                                    "goal notices create no Observations"

                                                Expect.isFalse
                                                    execution.IsBusy
                                                    "terminal state leaves no pending delivery"

                                                return session, expected
                                            }

                                        use reopened = Store.openDirectory root |> ok

                                        return
                                            Expect.equal
                                                (reopened.Goal session |> ok |> Option.get).state
                                                expected
                                                "reconnection reads the saved outcome"
                                    })

                    } ] ]
