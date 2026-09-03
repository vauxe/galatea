module Galatea.Runtime.AgentLoopTests

open System
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private viewLimits: CurrentViewLimits = { maxGoals = 8; maxMemoryItems = 8 }

let private workLimits =
    AgentWorkLimits.tryCreate 32 32 8 |> requireOk "work limits"

let private decisionLimits = { maxActions = 8 }

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value |> requireOk "text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "nonblank"

let private content value =
    AgentContent.tryCreate contentLimits [ ContentPart.Text(exact value) ]
    |> requireOk "content"

let private problem value = content value |> Problem.create

let private permissions (values: DecisionPermission list) =
    DecisionPermissions.tryCreate values.Length values |> requireOk "permissions"

let private decision changes calls continuation =
    Decision.tryCreate decisionLimits changes calls continuation
    |> requireOk "decision"

let private response value =
    { decision = value
      evidence = content "model evidence" }

let private fingerprint value = CapabilityFingerprint.derive [ value ]

let private capabilityAdapter name fingerprint replay creates reconcile execute : CapabilityAdapter =
    { adapter = name
      fingerprint = fingerprint
      replayPolicy = replay
      createsResultEvent = creates
      exclusionKey = fun _ _ -> Ok None
      reconcile = reconcile
      execute = execute }

let private model callback : ModelAdapter =
    { adapter = "test-model"
      decide = callback }

type private Fixture =
    { store: AgentStore
      state: AgentState
      thread: ThreadId
      now: int64 ref
      settings: AgentLoopSettings }

let private createFixture allowed fingerprints modelAdapter resolver timeout =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-loop-test-" + Guid.NewGuid().ToString("N"))

    let store =
        AgentSession.create directory (exact "profile") (nonBlank "/workspace") (Instant 1L) contentLimits
        |> requireOk "session"

    let state = AgentSession.read viewLimits store |> requireOk "state"
    let now = ref 100L

    let contextSettings: AgentContextSettings =
        { contentLimits = contentLimits
          maximumUtf8Bytes = 65_536L
          maximumHistoryFacts = 32
          decisionLimits = decisionLimits
          instruction = content "decide"
          decisionFormat = content "return a decision"
          permissions = allowed
          capabilityFingerprints = fingerprints }

    let settings: AgentLoopSettings =
        { contentLimits = contentLimits
          viewLimits = viewLimits
          workLimits = workLimits
          decisionBlocker = None
          modelAttemptTimeout = TimeSpan.FromSeconds 2.0
          operationAttemptTimeout = timeout
          clock = fun () -> now.Value
          buildContext =
            fun current event ->
                AgentContext.build contextSettings store current event
                |> Result.mapError (sprintf "%A")
          model = modelAdapter
          resolveCapability = resolver }

    { store = store
      state = state
      thread = AgentState.defaultThread state
      now = now
      settings = settings }

let private admit fixture identity value =
    let event = EventId.derive [ identity ] |> requireOk "event"
    let source = EventSource.tryCreate "test" "input" None |> requireOk "source"

    AgentInbox.admit
        contentLimits
        workLimits
        fixture.store
        event
        fixture.thread
        source
        EventKind.Input
        (value |> Option.map (content >> AgentContent.content) |> Option.defaultValue [])
        fixture.now.Value
    |> requireOk "admit"
    |> ignore

    event

let private advance fixture =
    AgentLoop.advance fixture.settings fixture.store CancellationToken.None
    |> _.GetAwaiter().GetResult()
    |> requireOk "advance"

let private modelOperation event =
    OperationId.derive [ EventId.toText event; "model" ]
    |> requireOk "model operation"
    |> OperationId.toText

let private operationByCall matches fixture =
    AgentInspection.read 32 fixture.store
    |> requireOk "inspection"
    |> _.unsettledOperations
    |> List.filter (fun operation -> operation.kind = OperationKind.Capability)
    |> List.map (fun operation ->
        AgentStore.readOperation fixture.store operation.id
        |> requireOk "operation detail")
    |> List.find (fun operation -> StoredPayload.call operation |> Result.toOption |> Option.exists matches)

let ``an applied decision commits state and child calls before execution`` () =
    let replyFingerprint = fingerprint "reply"
    let replies = ResizeArray<AttemptContext * AgentContent>()

    let reply =
        capabilityAdapter "reply" replyFingerprint ReplayPolicy.AtMostOnce false None (fun context call _ ->
            match call with
            | CapabilityCall.Reply output ->
                replies.Add(context, output)
                Task.FromResult(CallOutcome.Returned None)
            | _ -> Task.FromResult(CallOutcome.Refused(problem "wrong call")))

    let next =
        response (
            decision
                [ StateChange.ReplaceProfile(content "new profile") ]
                [ CapabilityCall.Reply(content "answer") ]
                None
        )

    let fixture =
        createFixture
            (permissions
                [ DecisionPermission.Change StateChangeKind.Profile
                  DecisionPermission.Call Capability.Reply ])
            (Map.ofList [ Capability.Reply, replyFingerprint ])
            (model (fun _ _ _ -> Task.FromResult(CallOutcome.Returned next)))
            (function
            | CapabilityCall.Reply _ -> Some reply
            | _ -> None)
            (TimeSpan.FromSeconds 1.0)

    use store = fixture.store
    let event = admit fixture "state-and-reply" (Some "input")
    Expect.equal (advance fixture) AgentLoopStep.OperationProcessed "the model operation completes"

    let committed = AgentSession.read viewLimits store |> requireOk "committed state"

    Expect.equal
        (committed |> AgentState.views |> CurrentViews.profile |> Profile.content)
        (content "new profile")
        "the selected state value changes atomically"

    let call =
        operationByCall
            (function
            | CapabilityCall.Reply _ -> true
            | _ -> false)
            fixture

    Expect.equal call.parentAttemptId.IsSome true "the call names the exact authorizing model attempt"
    Expect.equal replies.Count 0 "durability precedes external execution"

    Expect.equal (advance fixture) AgentLoopStep.OperationProcessed "the reply operation executes separately"
    Expect.equal replies.Count 1 "the capability receives one stable attempt context"

    Expect.equal
        (AgentStore.readOperation store call.id |> requireOk "reply operation" |> _.state)
        OperationState.Settled
        "successful execution settles the logical intent"

    let attempts =
        AgentStore.attemptsByOperation store (modelOperation event)
        |> requireOk "model attempts"

    Expect.equal attempts.Length 1 "one provider call creates one attempt"

    let request =
        attempts.Head.modelRequest
        |> Option.defaultWith (fun () -> failtest "model request is missing")
        |> Codec.decode<StoredModelRequest>
        |> requireOk "stored request"

    Expect.equal
        (DecisionBasis.capabilityFingerprint Capability.Reply request.basis)
        (Some replyFingerprint)
        "the exact activated contract is frozen before the provider call"

let ``a reminder call explicitly reserves reminder capacity`` () =
    let reminderFingerprint = fingerprint "reminder"
    let key = ReminderKey.tryCreate "daily" |> requireOk "reminder key"

    let reminder =
        capabilityAdapter "reminder" reminderFingerprint ReplayPolicy.Repeatable true None (fun _ _ _ ->
            Task.FromResult(CallOutcome.Returned None))

    let call =
        CapabilityCall.ScheduleReminder(key, ReminderDue.Relative 1000L, content "continue later")

    let fixture =
        createFixture
            (permissions [ DecisionPermission.Call Capability.Reminder ])
            (Map.ofList [ Capability.Reminder, reminderFingerprint ])
            (model (fun _ _ _ -> Task.FromResult(CallOutcome.Returned(response (decision [] [ call ] None)))))
            (function
            | CapabilityCall.ScheduleReminder _ -> Some reminder
            | _ -> None)
            (TimeSpan.FromSeconds 1.0)

    use store = fixture.store
    admit fixture "reminder-reservation" None |> ignore
    Expect.equal (advance fixture) AgentLoopStep.OperationProcessed "the reminder Decision commits"

    let operation =
        operationByCall
            (function
            | CapabilityCall.ScheduleReminder _ -> true
            | _ -> false)
            fixture

    Expect.isTrue operation.reservesReminderSlot "the semantic reminder call owns its capacity slot"
    Expect.isSome operation.subjectId "the reminder has its stable cancellation identity"

    Expect.equal
        (AgentInspection.read 8 store |> requireOk "inspection" |> _.workUsage.reminders)
        1L
        "status and admission read the same reminder reservation"

let ``a capability result becomes an ordinary event and model operation`` () =
    let toolName = nonBlank "lookup"

    let contractDigest =
        ContentDigest.compute 1L [| 7uy |] |> requireOk "contract digest"

    let contract = ToolContractKey.create toolName contractDigest
    let capability = Capability.Tool contract
    let toolFingerprint = fingerprint "lookup"
    let calls = ResizeArray<AttemptContext>()

    let tool =
        capabilityAdapter "lookup" toolFingerprint ReplayPolicy.Repeatable true None (fun context call _ ->
            match call with
            | CapabilityCall.Tool _ ->
                calls.Add context
                Task.FromResult(CallOutcome.Returned(Some(content "tool result")))
            | _ -> Task.FromResult(CallOutcome.Refused(problem "wrong call")))

    let responses =
        Queue<CallOutcome<ModelResponse>>(
            [ CallOutcome.Returned(
                  response (decision [] [ CapabilityCall.Tool(ToolRequest.create contract (content "query")) ] None)
              )
              CallOutcome.Returned(response (decision [] [] None)) ]
        )

    let fixture =
        createFixture
            (permissions [ DecisionPermission.Call capability ])
            (Map.ofList [ capability, toolFingerprint ])
            (model (fun _ _ _ -> Task.FromResult(responses.Dequeue())))
            (function
            | CapabilityCall.Tool request when ToolRequest.contract request = contract -> Some tool
            | _ -> None)
            (TimeSpan.FromSeconds 1.0)

    use store = fixture.store
    admit fixture "tool-result" (Some "input") |> ignore
    advance fixture |> ignore

    let operation =
        operationByCall
            (function
            | CapabilityCall.Tool _ -> true
            | _ -> false)
            fixture

    advance fixture |> ignore

    let resultId = EventId.derive [ operation.id; "result" ] |> requireOk "result event"

    let resultEvent =
        AgentStore.readEvent store (EventId.toText resultId) |> requireOk "result event"

    Expect.equal resultEvent.kind EventKind.CapabilityResult "capability output is a sourced causal input"
    Expect.equal calls.Count 1 "the external call executes once"

    Expect.equal
        (AgentStore.readOperation store (modelOperation resultId)
         |> requireOk "result model"
         |> _.state)
        OperationState.Open
        "the result enters the same model queue"

    advance fixture |> ignore

    Expect.equal
        (AgentStore.readOperation store (modelOperation resultId)
         |> requireOk "handled result"
         |> _.state)
        OperationState.Settled
        "the next decision handles the result through the ordinary lifecycle"

let ``a refused capability reports its problem through the ordinary result event`` () =
    let contract =
        ToolContractKey.create (nonBlank "lookup") (ContentDigest.compute 1L [| 9uy |] |> requireOk "contract digest")

    let capability = Capability.Tool contract
    let toolFingerprint = fingerprint "refusing lookup"

    let tool =
        capabilityAdapter "lookup" toolFingerprint ReplayPolicy.Repeatable true None (fun _ _ _ ->
            Task.FromResult(CallOutcome.Refused(problem "query is invalid")))

    let next =
        response (decision [] [ CapabilityCall.Tool(ToolRequest.create contract (content "query")) ] None)

    let fixture =
        createFixture
            (permissions [ DecisionPermission.Call capability ])
            (Map.ofList [ capability, toolFingerprint ])
            (model (fun _ _ _ -> Task.FromResult(CallOutcome.Returned next)))
            (fun _ -> Some tool)
            (TimeSpan.FromSeconds 1.0)

    use store = fixture.store
    admit fixture "refused-tool-result" None |> ignore
    advance fixture |> ignore

    let operation =
        operationByCall
            (function
            | CapabilityCall.Tool _ -> true
            | _ -> false)
            fixture

    advance fixture |> ignore

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "tool operation"
         |> _.state)
        OperationState.Settled
        "a conclusive refusal does not strand autonomous work"

    let resultId = EventId.derive [ operation.id; "result" ] |> requireOk "result event"

    let reported =
        AgentStore.readEvent store (EventId.toText resultId)
        |> requireOk "result event"
        |> StoredPayload.event
        |> requireOk "result payload"

    Expect.equal
        (AgentEvent.content reported)
        (content "query is invalid" |> AgentContent.content)
        "the next model attempt receives the bounded problem"

let ``a concurrent selected-state change makes the decision stale without partial actions`` () =
    let mutable fixtureRef: Fixture option = None
    let mutable calls = 0

    let decide _ _ _ =
        calls <- calls + 1

        if calls = 1 then
            let fixture = fixtureRef.Value

            let current =
                AgentSession.read viewLimits fixture.store |> requireOk "current state"

            let views =
                CurrentViews.tryCreate
                    viewLimits
                    (Profile.create (content "concurrent profile"))
                    (current |> AgentState.views |> CurrentViews.goals)
                    (current |> AgentState.views |> CurrentViews.memories)
                |> requireOk "concurrent views"

            let row = AgentStore.readState fixture.store |> requireOk "state row"

            AgentStore.updateState
                fixture.store
                row.revision
                (Codec.encode (AgentState.withViews views current))
                fixture.now.Value
            |> requireOk "concurrent update"

        Task.FromResult(CallOutcome.Returned(response (decision [] [] None)))

    let fixture =
        createFixture (permissions []) Map.empty (model decide) (fun _ -> None) (TimeSpan.FromSeconds 1.0)

    fixtureRef <- Some fixture
    use store = fixture.store
    let event = admit fixture "stale" (Some "input")
    advance fixture |> ignore

    let operation =
        AgentStore.readOperation store (modelOperation event)
        |> requireOk "stale operation"

    Expect.equal operation.state OperationState.Open "the same semantic operation is retried"
    Expect.equal operation.readyAt (fixture.now.Value + 1L) "retry timing is explicit"

    let first =
        AgentStore.attemptsByOperation store operation.id
        |> requireOk "first attempt"
        |> List.exactlyOne

    Expect.equal
        (first.decisionOutcome
         |> Option.map (Codec.decode<DecisionOutcome> >> requireOk "decision outcome"))
        (Some DecisionOutcome.Stale)
        "the completed provider call records why its decision did not apply"

    fixture.now.Value <- operation.readyAt
    advance fixture |> ignore

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "applied retry"
         |> _.state)
        OperationState.Settled
        "a fresh basis can complete the original operation"

    Expect.equal
        (AgentStore.attemptsByOperation store operation.id
         |> requireOk "attempts"
         |> List.length)
        2
        "staleness adds an attempt, not a new intent"

let ``an unavailable decision reference rejects the attempt atomically`` () =
    let replyFingerprint = fingerprint "reply"

    let missingDigest =
        ContentDigest.compute 1L [| 99uy |] |> requireOk "missing digest"

    let missingReference =
        ExactContentRef.tryCreate missingDigest "application/octet-stream" 1L None
        |> requireOk "missing reference"

    let referenced =
        AgentContent.tryCreate contentLimits [ ContentPart.Reference missingReference ]
        |> requireOk "referenced content"

    let reply =
        capabilityAdapter "reply" replyFingerprint ReplayPolicy.AtMostOnce false None (fun _ _ _ ->
            Task.FromResult(CallOutcome.Returned None))

    let fixture =
        createFixture
            (permissions [ DecisionPermission.Call Capability.Reply ])
            (Map.ofList [ Capability.Reply, replyFingerprint ])
            (model (fun _ _ _ ->
                Task.FromResult(CallOutcome.Returned(response (decision [] [ CapabilityCall.Reply referenced ] None)))))
            (function
            | CapabilityCall.Reply _ -> Some reply
            | _ -> None)
            (TimeSpan.FromSeconds 1.0)

    use store = fixture.store
    let event = admit fixture "missing-reference" None
    Expect.equal (advance fixture) AgentLoopStep.OperationProcessed "the rejected attempt completes"

    let operation =
        AgentStore.readOperation store (modelOperation event)
        |> requireOk "model operation"

    Expect.equal operation.state OperationState.Open "the same decision intent can retry with fresh context"

    let attempt =
        AgentStore.attemptsByOperation store operation.id
        |> requireOk "attempt"
        |> List.exactlyOne

    Expect.isSome attempt.completedAt "the provider invocation is terminal"

    match
        attempt.decisionOutcome
        |> Option.map (Codec.decode<DecisionOutcome> >> requireOk "decision outcome")
    with
    | Some(DecisionOutcome.Rejected _) -> ()
    | value -> failtestf "unexpected decision outcome: %A" value

    Expect.isEmpty
        (AgentInspection.read 16 store
         |> requireOk "inspection"
         |> _.unsettledOperations
         |> List.filter (fun candidate -> candidate.kind = OperationKind.Capability))
        "no partial reply operation is committed"

let ``a changed capability fingerprint blocks stored work before external IO`` () =
    let contract =
        ToolContractKey.create (nonBlank "changeable") (ContentDigest.compute 1L [| 9uy |] |> requireOk "digest")

    let capability = Capability.Tool contract
    let originalFingerprint = fingerprint "original"
    let replacementFingerprint = fingerprint "replacement"
    let mutable executions = 0

    let adapter fingerprint =
        capabilityAdapter "changeable" fingerprint ReplayPolicy.Repeatable false None (fun _ _ _ ->
            executions <- executions + 1
            Task.FromResult(CallOutcome.Returned None))

    let active = ref (adapter originalFingerprint)

    let fixture =
        createFixture
            (permissions [ DecisionPermission.Call capability ])
            (Map.ofList [ capability, originalFingerprint ])
            (model (fun _ _ _ ->
                Task.FromResult(
                    CallOutcome.Returned(
                        response (
                            decision [] [ CapabilityCall.Tool(ToolRequest.create contract (content "input")) ] None
                        )
                    )
                )))
            (fun _ -> Some active.Value)
            (TimeSpan.FromSeconds 1.0)

    use store = fixture.store
    admit fixture "fingerprint" None |> ignore
    advance fixture |> ignore

    let operation =
        operationByCall
            (function
            | CapabilityCall.Tool _ -> true
            | _ -> false)
            fixture

    active.Value <- adapter replacementFingerprint
    advance fixture |> ignore

    Expect.equal executions 0 "mismatched behavior never receives the stored request"

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "blocked operation"
         |> _.state)
        OperationState.Blocked
        "the incompatible operation remains visible for operator action"

    Expect.isEmpty
        (AgentStore.attemptsByOperation store operation.id |> requireOk "attempts")
        "no physical call was claimed"

let private createToolFixture replay reconcile execute =
    let contract =
        ToolContractKey.create (nonBlank "recoverable") (ContentDigest.compute 1L [| 5uy |] |> requireOk "digest")

    let capability = Capability.Tool contract
    let toolFingerprint = fingerprint "recoverable"

    let adapter =
        capabilityAdapter "recoverable" toolFingerprint replay false reconcile execute

    let fixture =
        createFixture
            (permissions [ DecisionPermission.Call capability ])
            (Map.ofList [ capability, toolFingerprint ])
            (model (fun _ _ _ ->
                Task.FromResult(
                    CallOutcome.Returned(
                        response (
                            decision [] [ CapabilityCall.Tool(ToolRequest.create contract (content "input")) ] None
                        )
                    )
                )))
            (fun _ -> Some adapter)
            (TimeSpan.FromSeconds 1.0)

    fixture, adapter

let ``recovery reconciles an interrupted at-most-once call`` () =
    let mutable reconciled = 0
    let mutable executed = 0

    let reconcile _ _ _ =
        reconciled <- reconciled + 1
        Task.FromResult(CallOutcome.Returned None)

    let execute _ _ _ =
        executed <- executed + 1
        Task.FromResult(CallOutcome.Returned None)

    let fixture, adapter =
        createToolFixture ReplayPolicy.AtMostOnce (Some reconcile) execute

    use store = fixture.store
    admit fixture "recover" None |> ignore
    advance fixture |> ignore

    let operation =
        operationByCall
            (function
            | CapabilityCall.Tool _ -> true
            | _ -> false)
            fixture

    AgentStore.startAttempt store operation.id AttemptKind.Execute adapter.adapter 100L 200L None
    |> requireOk "interrupted attempt"
    |> ignore

    fixture.now.Value <- 101L

    AgentLoop.recover
        contentLimits
        (fun () -> fixture.now.Value)
        fixture.settings.operationAttemptTimeout
        fixture.settings.resolveCapability
        store
        CancellationToken.None
    |> _.GetAwaiter().GetResult()
    |> requireOk "recover"
    |> ignore

    let recoveredOperation =
        AgentStore.readOperation store operation.id |> requireOk "recovered operation"

    Expect.equal recoveredOperation.state OperationState.Open "reconciliation remains schedulable"
    Expect.isGreaterThan recoveredOperation.readyAt fixture.now.Value "recovery applies durable retry backoff"
    fixture.now.Value <- recoveredOperation.readyAt

    Expect.equal
        (AgentStore.nextEligible store fixture.now.Value
         |> requireOk "eligible reconciliation"
         |> Option.map _.id)
        (Some operation.id)
        "the interrupted operation returns to the queue"

    advance fixture |> ignore
    Expect.equal executed 0 "an indeterminate at-most-once call is not repeated"
    Expect.equal reconciled 1 "the adapter establishes the outcome through a new attempt"

    Expect.sequenceEqual
        (AgentStore.attemptsByOperation store operation.id
         |> requireOk "attempts"
         |> List.map _.kind)
        [ AttemptKind.Execute; AttemptKind.Reconcile ]
        "execution and reconciliation remain distinct physical facts"

let ``a late adapter return cannot overwrite a timed-out attempt`` () =
    let pending =
        TaskCompletionSource<CallOutcome<AgentContent option>>(TaskCreationOptions.RunContinuationsAsynchronously)

    let fixture, _ =
        createToolFixture ReplayPolicy.AtMostOnce None (fun _ _ _ -> pending.Task)

    let timedSettings =
        { fixture.settings with
            operationAttemptTimeout = TimeSpan.FromMilliseconds 20.0 }

    let fixture =
        { fixture with
            settings = timedSettings }

    use store = fixture.store
    admit fixture "timeout" None |> ignore
    advance fixture |> ignore

    let operation =
        operationByCall
            (function
            | CapabilityCall.Tool _ -> true
            | _ -> false)
            fixture

    advance fixture |> ignore

    let attempt =
        AgentStore.attemptsByOperation store operation.id
        |> requireOk "attempts"
        |> List.exactlyOne

    let storedOutcome =
        attempt.outcome
        |> Option.defaultWith (fun () -> failtest "timeout outcome is missing")
        |> Codec.decode<CallOutcome<RecordedOutput>>
        |> requireOk "timeout outcome"

    match storedOutcome with
    | CallOutcome.Indeterminate _ -> ()
    | value -> failtestf "unexpected timeout outcome: %A" value

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "blocked timeout"
         |> _.state)
        OperationState.Blocked
        "at-most-once work without reconciliation waits for operator action"

    pending.SetResult(CallOutcome.Returned(Some(content "late")))
    Thread.Sleep 20

    let unchanged =
        AgentStore.readAttempt store attempt.id |> requireOk "unchanged attempt"

    Expect.equal unchanged.outcome attempt.outcome "conditional completion rejects the late return"

    Expect.isNone
        (AgentStore.tryReadEvent
            store
            (EventId.derive [ operation.id; "result" ]
             |> requireOk "result id"
             |> EventId.toText)
         |> requireOk "result lookup")
        "late content creates no causal event"

let ``cancellation records an indeterminate terminal attempt`` () =
    let entered =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let pending =
        TaskCompletionSource<CallOutcome<AgentContent option>>(TaskCreationOptions.RunContinuationsAsynchronously)

    let fixture, _ =
        createToolFixture ReplayPolicy.AtMostOnce None (fun _ _ _ ->
            entered.TrySetResult() |> ignore
            pending.Task)

    use store = fixture.store
    admit fixture "canceled" None |> ignore
    advance fixture |> ignore

    let operation =
        operationByCall
            (function
            | CapabilityCall.Tool _ -> true
            | _ -> false)
            fixture

    use cancellation = new CancellationTokenSource()
    let advancing = AgentLoop.advance fixture.settings store cancellation.Token
    entered.Task.WaitAsync(TimeSpan.FromSeconds 1.0).GetAwaiter().GetResult()
    cancellation.Cancel()

    Expect.equal
        (advancing.GetAwaiter().GetResult() |> requireOk "canceled advance")
        AgentLoopStep.OperationProcessed
        "the canceled physical call reaches durable completion"

    let attempt =
        AgentStore.attemptsByOperation store operation.id
        |> requireOk "attempts"
        |> List.exactlyOne

    Expect.isSome attempt.completedAt "the attempt is terminal"

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "blocked operation"
         |> _.state)
        OperationState.Blocked
        "at-most-once work without reconciliation is not replayed"

    pending.SetResult(CallOutcome.Returned None)

let ``a synchronous adapter exception records an indeterminate terminal attempt`` () =
    let fixture, _ =
        createToolFixture ReplayPolicy.AtMostOnce None (fun _ _ _ ->
            raise (InvalidOperationException "adapter failed before returning a task"))

    use store = fixture.store
    admit fixture "synchronous failure" None |> ignore
    advance fixture |> ignore

    let operation =
        operationByCall
            (function
            | CapabilityCall.Tool _ -> true
            | _ -> false)
            fixture

    Expect.equal (advance fixture) AgentLoopStep.OperationProcessed "adapter exceptions become terminal call outcomes"

    let attempt =
        AgentStore.attemptsByOperation store operation.id
        |> requireOk "attempts"
        |> List.exactlyOne

    Expect.isSome attempt.completedAt "the physical attempt is terminal"

    match attempt.outcome |> Option.map (Codec.decode<CallOutcome<RecordedOutput>>) with
    | Some(Ok(CallOutcome.Indeterminate _)) -> ()
    | value -> failtestf "unexpected synchronous failure outcome: %A" value

    Expect.equal
        (AgentStore.readOperation store operation.id
         |> requireOk "blocked operation"
         |> _.state)
        OperationState.Blocked
        "at-most-once work is not repeated after an adapter exception"

let ``an unreadable prior outcome blocks at-most-once execution`` () =
    let mutable executed = 0

    let fixture, adapter =
        createToolFixture ReplayPolicy.AtMostOnce None (fun _ _ _ ->
            executed <- executed + 1
            Task.FromResult(CallOutcome.Returned None))

    use store = fixture.store
    admit fixture "unreadable prior outcome" None |> ignore
    advance fixture |> ignore

    let operation =
        operationByCall
            (function
            | CapabilityCall.Tool _ -> true
            | _ -> false)
            fixture

    let _, attempt =
        AgentStore.startAttempt store operation.id AttemptKind.Execute adapter.adapter 100L 200L None
        |> requireOk "prior attempt"

    AgentStore.completeAttempt store attempt.id 101L [| 0uy |] None None (OperationCompletion.RetryAt 101L)
    |> requireOk "corrupt prior outcome"

    fixture.now.Value <- 101L

    let result =
        AgentLoop.advance fixture.settings store CancellationToken.None
        |> _.GetAwaiter().GetResult()

    match result with
    | Error _ -> ()
    | value -> failtestf "unreadable prior outcome returned %A" value

    Expect.equal executed 0 "ambiguous at-most-once work never reaches the adapter"

let tests =
    testList
        "Galatea.Runtime.AgentLoopTests"
        [ testList
              "e2e"
              [ testCase
                    "an applied decision commits state and child calls before execution"
                    ``an applied decision commits state and child calls before execution``
                testCase
                    "a reminder call explicitly reserves reminder capacity"
                    ``a reminder call explicitly reserves reminder capacity``
                testCase
                    "a capability result becomes an ordinary event and model operation"
                    ``a capability result becomes an ordinary event and model operation``
                testCase
                    "a refused capability reports its problem through the ordinary result event"
                    ``a refused capability reports its problem through the ordinary result event``
                testCase
                    "a concurrent selected-state change makes the decision stale without partial actions"
                    ``a concurrent selected-state change makes the decision stale without partial actions``
                testCase
                    "an unavailable decision reference rejects the attempt atomically"
                    ``an unavailable decision reference rejects the attempt atomically``
                testCase
                    "a changed capability fingerprint blocks stored work before external IO"
                    ``a changed capability fingerprint blocks stored work before external IO``
                testCase
                    "recovery reconciles an interrupted at-most-once call"
                    ``recovery reconciles an interrupted at-most-once call``
                testCase
                    "a late adapter return cannot overwrite a timed-out attempt"
                    ``a late adapter return cannot overwrite a timed-out attempt``
                testCase
                    "cancellation records an indeterminate terminal attempt"
                    ``cancellation records an indeterminate terminal attempt``
                testCase
                    "a synchronous adapter exception records an indeterminate terminal attempt"
                    ``a synchronous adapter exception records an indeterminate terminal attempt``
                testCase
                    "an unreadable prior outcome blocks at-most-once execution"
                    ``an unreadable prior outcome blocks at-most-once execution`` ] ]
