module Galatea.Runtime.GoalLoopTests

open System
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private applyControl (store: Store) session id value =
    controlAt store session id (Instant 1L) value |> ignore

let private prepare (store: Store) root =
    let receipt = admit store root "start" "Please work on it."
    applyControl store receipt.session "goal" (SessionControl.Goal(0L, Some(exact "Finish the task")))
    receipt.session

let private goalTest name run =
    storeTest name (fun store root -> run store (prepare store root))

let private goalCase name run =
    storeCase name (fun store root -> run store (prepare store root))

let private reply items stopReason : TurnResponse =
    { billedResponse 4L 2L items with
        stopReason = stopReason }

let private decision =
    function
    | "wait" -> """{"action":"wait","reason":"The user must supply a file.","observations":[]}"""
    | "complete" -> """{"action":"complete","reason":"The task is done, without configured verification."}"""
    | "fail" -> """{"action":"fail","reason":"The required resource is unavailable."}"""
    | action -> failtestf "Unknown fixture goal action: %s" action

let private waitJson ids =
    JsonSerializer.Serialize
        {| action = "wait"
           reason = "Await the job."
           observations = ids |> List.map CallId.toText |}

let private native providerId raw =
    toolCallArgs providerId "goal_decide" raw

let private decide raw =
    reply [ native "decision" raw ] StopReason.ToolUse

let private bind _ (tool: ToolRequest) =
    if tool.name = "goal_decide" then
        Ok(CallResources.execution None)
    else
        Error "No configured tools"

let private settings model clock =
    { execSettings [] (modelTurn model) with
        clock = clock
        operationTimeout = TimeSpan.FromSeconds 3.
        limits =
            { ExecutionLimits.defaults with
                maxGoalContinuations = 2 } }

let private run (execution: Execution) session =
    runIdle execution session (TimeSpan.FromSeconds 10.)

let private stage (store: Store) session declarations output =
    let _, model =
        store.BeginModelStep(sessionRequest store session declarations, Instant 2L)
        |> ok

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

let private internalJob (store: Store) session identity =
    store.Transact(fun tx ->
        let call =
            { id = CallId.derive [ identity ] |> ok
              session = session
              position = StoreRecords.nextPosition tx
              parent = None
              target = CallTarget.Tool({ name = "job"; arguments = exact "{}" }, None)
              binding = (StoreRecords.sessionIn tx session |> Option.get).binding
              resources = CallResources.execution None }

        StoreRecords.enqueueTool tx call
        call)
    |> ok

let private completeInternal (store: Store) (call: Call) =
    let _, observation = store.StartTool(call.id, Instant 6L) |> ok

    store.CompleteTool(limits, observation.id, CallOutcome.Returned(Some(body "Result obtained")), Instant 7L)
    |> ok
    |> ignore

let private admitGuidance (store: Store) session id text =
    admitContent store (store.Session session |> ok |> Option.get).binding "main" id (body text)
    |> ignore

let tests =
    testList
        "goal loop"
        [ testList
              "integration"
              [ goalTest "an open goal completes through a native tool in one model request" (fun store session ->
                    task {
                        let mutable turns = 0

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ req _ ->
                                        turns <- turns + 1

                                        Expect.equal
                                            req.purpose
                                            ModelPurpose.Respond
                                            "ordinary model owns the decision"

                                        Expect.isFalse
                                            (Set.contains "goal_decide" req.binding.tools)
                                            "no configured grant is required"

                                        Expect.isTrue
                                            (req.tools |> List.exists (fun t -> t.name = "goal_decide"))
                                            "native tool is published"

                                        Expect.isTrue
                                            (req.conversation
                                             |> List.exists (function
                                                 | TranscriptItem.Input(InputSource.Runtime "context", value) ->
                                                     (Content.preview value)
                                                         .Contains("Finish the task", StringComparison.Ordinal)
                                                 | _ -> false))
                                            "goal presentation supplies the objective independently of the continuation"

                                        Task.FromResult(CallOutcome.Returned(decide (decision "complete"))))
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
                            (Context.closed (Transcript.appendInputs history (store.PendingInputs session |> ok)))
                            "paired"

                        Expect.isTrue
                            (history
                             |> List.exists (function
                                 | TranscriptItem.ToolCall _ -> true
                                 | _ -> false))
                            "native call remains in history"
                    })
                goalCase "a natural stop queues one continuation consumed by the next request" (fun store session ->
                    stage store session [ GoalTool.declaration ] (reply [] StopReason.Natural)
                    |> ignore

                    let continuation = store.PrepareContinuation(session, limits) |> ok |> Option.get
                    Expect.equal continuation.kind InputKind.Continuation "natural stop schedules more work"
                    Expect.isNone (store.PrepareContinuation(session, limits) |> ok) "one continuation per stop"

                    let pending = store.PendingInputs session |> ok
                    let next = sessionRequest store session [ GoalTool.declaration ]
                    Expect.equal next.inputs (pending |> List.map _.id) "the next request consumes queued work"
                    Expect.equal (store.Goal session |> ok |> Option.get).continuations 1 "one allowance consumed"

                    recordDecision store session (decision "complete")

                    Expect.equal
                        (store.Goal session |> ok |> Option.get).state
                        GoalState.Completed
                        "next model request completes")
                goalCase "waiting observations do not create executable dependencies" (fun store session ->
                    let job = internalJob store session "pending-job"
                    recordDecision store session (waitJson [ job.id ])

                    Expect.isNone
                        (store.PrepareContinuation(session, limits) |> ok)
                        "unfinished work does not cause polling requests"

                    completeInternal store job
                    Expect.isFalse (store.HasUsefulInput session |> ok) "internal result has no ordinary message"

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

                    applyControl store session "pause" SessionControl.Pause
                    admitGuidance store session "guidance" "Continue with the result."
                    Expect.equal (store.Goal session |> ok |> Option.get).state GoalState.Active "guidance wakes goal"
                    Expect.isTrue (store.Controls session |> ok).paused "guidance preserves explicit pause"

                    Expect.isNone
                        (store.PrepareContinuation(session, limits) |> ok)
                        "queued guidance needs no extra continuation"

                    applyControl store session "resume" SessionControl.Resume
                    recordDecision store session (decision "complete")

                    Expect.equal
                        (store.Goal session |> ok |> Option.get).state
                        GoalState.Completed
                        "fresh decision completes")
                goalCase "settled observations do not restart a waiting Goal" (fun store session ->
                    let job = internalJob store session "waited-job"
                    recordDecision store session (waitJson [ job.id ])
                    completeInternal store job

                    Expect.isFalse (store.HasContinuation session |> ok) "observations never schedule continuation"

                    Expect.isNone
                        (store.PrepareContinuation(session, limits) |> ok)
                        "no unusable continuation is queued"

                    let execution =
                        Execution(
                            store,
                            settings (fun _ _ _ -> failtest "Waiting Goal cannot dispatch") (fun () -> Instant 8L)
                        )

                    Expect.isFalse execution.IsBusy "waiting without new guidance does not spin the host")
                goalCase
                    "completion cites shared history but refuses missing and later invocation references"
                    (fun store session ->
                        let missing = CallId.derive [ "missing-observation" ] |> ok

                        let raw id =
                            JsonSerializer.Serialize
                                {| action = "complete"
                                   reason = "My conclusion."
                                   observations = [ CallId.toText id ] |}

                        let _, calls = stage store session [ GoalTool.declaration ] (decide (raw missing))
                        refused (finish store calls.Head) "missing observation is a tool refusal"

                        let other =
                            admitContent
                                store
                                (store.Session session |> ok |> Option.get).binding
                                "other"
                                "other-session"
                                (body "Independent work")

                        let future = CallId.derive [ "observed" ] |> ok
                        let _, calls = stage store session [ GoalTool.declaration ] (decide (raw future))
                        let observed = internalJob store other.session "observed"
                        completeInternal store observed
                        refused (finish store calls.Head) "a later invocation cannot justify an earlier decision"

                        recordDecision store session (raw observed.id)
                        let goal = store.Goal session |> ok |> Option.get
                        Expect.equal goal.state GoalState.Completed "model judgment is recorded"
                        Expect.equal goal.observations [ observed.id ] "observation identity survives"

                        Expect.equal
                            (store.Goal other.session |> ok)
                            None
                            "citing history does not control the other Session"

                        Expect.isFalse
                            ((store.Calls() |> ok)
                             |> List.exists (fun (call, _) ->
                                 match call.target with
                                 | CallTarget.Tool(tool, _) -> tool.name = "check"
                                 | _ -> false))
                            "completion does not admit automatic checks")
                testCase "goal contract rejects obsolete actions and extra fields" (fun () ->
                    let decl = GoalTool.declaration
                    let changed = ToolDeclaration.create decl.name decl.description (exact "{}")

                    Expect.notEqual
                        changed.contractKey
                        GoalTool.declaration.contractKey
                        "changed schema changes contract identity"

                    for raw in
                        [ """{"action":"continue","reason":"More work","next":"Inspect"}"""
                          """{"action":"wait","reason":"Need input","observations":[],"next":"Input"}"""
                          """{"action":"wait","reason":"Need input","observations":[],"progress":[]}"""
                          """{"action":"wait","reason":"Need input","observations":[],"relevant":[]}"""
                          """{"action":"complete","reason":"Done","evidence":[]}"""
                          """{"action":"fail","reason":"Unavailable","calls":[]}""" ] do
                        Expect.isError
                            (GoalTool.decodeArguments limits (exact raw))
                            "obsolete or action-inapplicable fields"

                    for action in [ "wait"; "complete"; "fail" ] do
                        Expect.isOk
                            (GoalTool.decodeArguments limits (exact (decision action)))
                            "each current action is accepted")
                goalTest
                    "clearing a goal retires its automatic continuation without further dispatch"
                    (fun store session ->
                        task {
                            stage store session [ GoalTool.declaration ] (reply [] StopReason.Natural)
                            |> ignore

                            let continuation = store.PrepareContinuation(session, limits) |> ok |> Option.get
                            Expect.isTrue (store.HasUsefulInput session |> ok) "automatic continuation can run"
                            applyControl store session "clear" (SessionControl.Goal(1L, None))

                            Expect.equal
                                (store.Goal session |> ok |> Option.get).state
                                GoalState.Cancelled
                                "clearing ends the goal"

                            Expect.isFalse (store.HasUsefulInput session |> ok) "cleared work cannot wake the model"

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
                                        (fun _ _ _ -> failtest "Cleared goal cannot dispatch another model request")
                                        (fun () -> Instant 5L)
                                )

                            do! run execution session
                            Expect.isFalse execution.IsBusy "cleared continuation does not keep execution busy"
                        })
                goalTest "valid tool rounds preserve the allowance and natural stops consume it" (fun store session ->
                    task {
                        applyControl
                            store
                            session
                            "tools"
                            (SessionControl.Bind
                                { BindingChange.empty with
                                    tools = Some(set [ "job" ]) })

                        stage store session [ GoalTool.declaration ] (reply [] StopReason.Natural)
                        |> ignore

                        store.PrepareContinuation(session, limits) |> ok |> Option.get |> ignore

                        let mutable turns = 0

                        let job =
                            simpleTool "job" (fun _ _ _ ->
                                Task.FromResult(CallOutcome.Returned(Some(body "Observed."))))

                        let config =
                            settings
                                (fun _ _ _ ->
                                    turns <- turns + 1

                                    Expect.equal
                                        (store.Goal session |> ok |> Option.get).continuations
                                        1
                                        "tool rounds do not charge or reset"

                                    let output =
                                        if turns <= 4 then
                                            reply
                                                [ toolCallArgs ("job-" + string turns) "job" "{}" ]
                                                StopReason.ToolUse
                                        else
                                            reply [] StopReason.Natural

                                    Task.FromResult(CallOutcome.Returned output))
                                (fun () -> Instant 5L)

                        do! run (Execution(store, { config with tools = [ job ] })) session
                        Expect.equal turns 5 "four tool rounds and one further natural stop execute"
                        Expect.equal (store.Goal session |> ok |> Option.get).continuations 2 "only stops charge it"
                        Expect.isTrue (store.Controls session |> ok).paused "the bounded run pauses at its limit"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "pause is not completion"
                    })
                goalCase "waiting preserves the consumed continuation allowance" (fun store session ->
                    store.Configure
                        { ExecutionLimits.defaults with
                            maxGoalContinuations = 2 }

                    stage store session [ GoalTool.declaration ] (reply [] StopReason.Natural)
                    |> ignore

                    store.PrepareContinuation(session, limits) |> ok |> Option.get |> ignore

                    let job = internalJob store session "waited-job"
                    recordDecision store session (waitJson [ job.id ])

                    Expect.equal
                        (store.Goal session |> ok |> Option.get).continuations
                        1
                        "waiting neither consumes nor renews"

                    completeInternal store job
                    Expect.isNone (store.PrepareContinuation(session, limits) |> ok) "no dependency polling"
                    admitGuidance store session "guidance" "Continue."

                    Expect.equal
                        (store.Goal session |> ok |> Option.get).continuations
                        1
                        "waking neither consumes nor renews"

                    stage store session [ GoalTool.declaration ] (reply [] StopReason.Natural)
                    |> ignore

                    store.PrepareContinuation(session, limits) |> ok |> Option.get |> ignore
                    Expect.isTrue (store.Controls session |> ok).paused "a later continuation reaches the same limit")
                goalTest "bounded continuation pauses and resume permits another bounded run" (fun store session ->
                    task {
                        let mutable turns = 0

                        let execution =
                            Execution(
                                store,
                                settings
                                    (fun _ _ _ ->
                                        turns <- turns + 1
                                        Task.FromResult(CallOutcome.Returned(reply [] StopReason.Natural)))
                                    (fun () -> Instant 5L)
                            )

                        do! run execution session
                        Expect.equal turns 2 "continuations remain bounded"
                        Expect.isTrue (store.Controls session |> ok).paused "the continuation limit pauses work"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "pause is not completion"

                        applyControl store session "resume" SessionControl.Resume
                        do! run execution session
                        Expect.equal turns 4 "resume resets bounded allowance"

                        Expect.equal
                            (store.PendingInputs session
                             |> ok
                             |> List.filter (fun i -> i.kind = InputKind.Continuation))
                                .Length
                            1
                            "one queued continuation"
                    })
                testCaseTask "waiting survives restart without another decision request" (fun () ->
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

                            Expect.equal attention.sessions.Head.session.id session "waiting receives attention"

                            Expect.equal
                                attention.sessions.Head.state
                                SessionState.Paused
                                "restart suspension distinct from waiting"

                            Expect.equal attention.sessions.Head.priority 0 "waiting receives priority"
                            Expect.equal attention.sessions.Head.activity "Paused" "restart suspension is visible"
                        }))
                goalTest
                    "a waiting goal has no timed transition and does not keep a script draining"
                    (fun store session ->
                        task {
                            let execution =
                                Execution(
                                    store,
                                    settings
                                        (fun _ _ _ -> Task.FromResult(CallOutcome.Returned(decide (decision "wait"))))
                                        (fun () -> Instant 5L)
                                )

                            do! run execution session
                            Expect.equal (store.Goal session |> ok |> Option.get).state GoalState.Waiting "goal waits"
                            let snapshot = store.SessionStatus session |> ok |> Option.get

                            let waiting =
                                store.ListSessions(false, None, None, Some SessionState.Waiting, None, 10) |> ok

                            Expect.equal snapshot.state SessionState.Waiting "Session state includes Goal waiting"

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

                            applyControl store session "clear" (SessionControl.Goal(1L, None))
                            do! run execution session
                            Expect.isFalse execution.HasPendingWork "clear leaves no automatic work"
                        })
                goalTest "failure produces a truthful outcome without another model request" (fun store session ->
                    task {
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

                        Expect.isFalse (store.HasUsefulInput session |> ok) "failed receipt does not wake the model"
                    })
                testCaseTask "natural-stop continuation is durable and deduplicated across restart" (fun () ->
                    temporary (fun root ->
                        task {
                            let session, continuation =
                                use store = Store.openDirectory root |> ok
                                let session = prepare store root

                                stage store session [ GoalTool.declaration ] (reply [] StopReason.Natural)
                                |> ignore

                                let continuation = store.PrepareContinuation(session, limits) |> ok |> Option.get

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

                            Expect.equal (queued |> List.map _.id) [ continuation ] "the same durable wake survives"
                            let mutable turns = 0

                            let execution =
                                Execution(
                                    restored,
                                    settings
                                        (fun _ _ _ ->
                                            turns <- turns + 1
                                            Task.FromResult(CallOutcome.Returned(decide (decision "complete"))))
                                        (fun () -> Instant 5L)
                                )

                            execution.Recover()
                            do! run execution session
                            Expect.equal turns 0 "restart does not dispatch the persisted continuation"

                            controlAt restored session "resume" (Instant 5L) SessionControl.Resume |> ignore
                            do! run execution session
                            Expect.equal turns 1 "explicit resume dispatches the continuation once"
                            let goal = restored.Goal session |> ok |> Option.get
                            Expect.equal goal.state GoalState.Completed "recovered work can complete"
                            Expect.equal goal.continuations 0 "explicit resume resets the continuation count"
                        }))
                goalCase "a malformed native decision records refusal without changing the goal" (fun store session ->
                    let _, calls = stage store session [ GoalTool.declaration ] (decide "not json")
                    refused (finish store (List.exactlyOne calls)) "malformed arguments are rejected"

                    let goal = store.Goal session |> ok |> Option.get
                    Expect.equal goal.state GoalState.Active "invalid decision cannot finish"
                    Expect.isNone goal.lastDecision "refusal does not record a decision"

                    Expect.equal
                        goal.continuations
                        1
                        "a malformed decision from the current request still consumes the bounded allowance"

                    let history, _ = store.Conversation(session, limits) |> ok

                    Expect.isTrue
                        (Context.closed (Transcript.appendInputs history (store.PendingInputs session |> ok)))
                        "native pairing")
                testCase "a native decision requires a published tool and a sole tool call" (fun () ->
                    for declarations, items in
                        [ [], [ native "decision" (decision "complete") ]
                          [ GoalTool.declaration ],
                          [ native "one" (decision "complete"); native "two" (decision "complete") ]
                          [ GoalTool.declaration
                            { GoalTool.declaration with
                                name = "other" } ],
                          [ native "decision" (decision "complete"); toolCall "other" ] ] do
                        withStoreSync (fun store root ->
                            let session = prepare store root

                            let _, model =
                                store.BeginModelStep(sessionRequest store session declarations, Instant 2L)
                                |> ok

                            let allBind id (tool: ToolRequest) =
                                if tool.name = "goal_decide" then
                                    bind id tool
                                else
                                    Ok(CallResources.execution None)

                            match
                                store.CommitTurn(
                                    limits,
                                    model.id,
                                    reply items StopReason.ToolUse,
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
                                "no goal effect"))
                testCase
                    "superseded and cancelled native decisions do not consume the continuation allowance"
                    (fun () ->
                        for change in [ "revision"; "guidance"; "cancelled-call"; "cancelled-parent" ] do
                            withStoreSync (fun store root ->
                                let session = prepare store root

                                let model, calls =
                                    stage store session [ GoalTool.declaration ] (decide (decision "complete"))

                                let _, observation = store.StartTool((List.exactlyOne calls).id, Instant 4L) |> ok

                                match change with
                                | "revision" ->
                                    applyControl
                                        store
                                        session
                                        "revision"
                                        (SessionControl.Goal(1L, Some(exact "Use another artifact")))
                                | "guidance" ->
                                    admitGuidance store session "guidance" "Use a different artifact."

                                    Expect.isError
                                        (store.BeginModelStep(
                                            sessionRequest store session [ GoalTool.declaration ],
                                            Instant 4L
                                        ))
                                        "new guidance cannot bypass the initial tool-result barrier"
                                | _ ->
                                    let id =
                                        if change = "cancelled-call" then
                                            (List.exactlyOne calls).id
                                        else
                                            model.id

                                    store.Transact(fun tx ->
                                        StoreRecords.execute
                                            tx
                                            "UPDATE calls SET cancelled = 1 WHERE id = @id;"
                                            [ "@id", box (CallId.toText id) ]
                                        |> ignore)
                                    |> ok

                                refused
                                    (store.CompleteTool(limits, observation.id, CallOutcome.Returned None, Instant 5L))
                                    "stale refused"

                                let goal = store.Goal session |> ok |> Option.get
                                Expect.equal goal.state GoalState.Active "old decision cannot complete current goal"

                                Expect.equal
                                    goal.revision
                                    (if change = "revision" then 2L else 1L)
                                    "revision remains correctly sourced"

                                Expect.equal
                                    goal.continuations
                                    0
                                    (change + " does not consume the continuation allowance")

                                Expect.isFalse
                                    (store.Controls session |> ok).paused
                                    "stale completion cannot pause current work"))
                testCaseTask "a cleared decision cannot replay after restart" (fun () ->
                    temporary (fun root ->
                        task {
                            let session =
                                use store = Store.openDirectory root |> ok
                                let session = prepare store root

                                let _, calls =
                                    stage store session [ GoalTool.declaration ] (decide (decision "complete"))

                                store.StartTool((List.exactlyOne calls).id, Instant 4L) |> ok |> ignore
                                applyControl store session "clear" (SessionControl.Goal(1L, None))
                                session

                            use restored = Store.openDirectory root |> ok
                            let mutable turns = 0

                            let execution =
                                Execution(
                                    restored,
                                    settings
                                        (fun _ req _ ->
                                            turns <- turns + 1

                                            Expect.isFalse
                                                (req.tools |> List.exists (fun t -> t.name = "goal_decide"))
                                                "decision tool unpublished"

                                            Task.FromResult(CallOutcome.Returned(reply [] StopReason.Natural)))
                                        (fun () -> Instant 6L)
                                )

                            execution.Recover()
                            do! run execution session

                            Expect.equal
                                (restored.Goal session |> ok |> Option.get).state
                                GoalState.Cancelled
                                "clear persists"

                            Expect.equal turns 0 "restart does not consume retained guidance"

                            controlAt restored session "resume" (Instant 6L) SessionControl.Resume |> ignore
                            do! run execution session

                            Expect.equal
                                turns
                                1
                                "explicit resume reaches one ordinary request without replaying the goal"
                        }))
                testCaseTask "pause preserves goals and close cancels them without delivery work" (fun () ->
                    task {
                        for close in [ false; true ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        let! session, expected =
                                            task {
                                                use store = Store.openDirectory root |> ok
                                                let session = prepare store root

                                                applyControl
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
                                                    "pause preserves authority"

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

                                        Expect.equal
                                            (reopened.Goal session |> ok |> Option.get).state
                                            expected
                                            "reconnection reads saved outcome"
                                    })
                    }) ] ]
