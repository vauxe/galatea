module Galatea.Runtime.AgentStoreTests

open System
open System.IO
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

let private workLimits maximumPending =
    AgentWorkLimits.tryCreate maximumPending 16 4 |> requireOk "work limits"

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value = ContentPart.Text(exact value)

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-store-test-" + Guid.NewGuid().ToString("N"))

let private createStore () =
    let store =
        AgentSession.create (directory ()) (exact "seed") (nonBlank "/workspace") (Instant 1L) contentLimits
        |> requireOk "create session"

    let state = AgentSession.read viewLimits store |> requireOk "read state"
    store, state, AgentState.defaultThread state

let ``store implementation is not a public runtime API`` () =
    let storeModule =
        typeof<AgentStore>.Assembly.GetType("Galatea.Runtime.AgentStoreModule")
        |> Option.ofObj
        |> Option.defaultWith (fun () -> failtest "AgentStore module was not found")

    Expect.isTrue storeModule.IsNotPublic "raw persistence stays behind the semantic runtime APIs"

let private source = EventSource.tryCreate "test" "input" None |> requireOk "source"

let private eventId value =
    EventId.derive [ value ] |> requireOk "event id"

let private modelId id =
    OperationId.derive [ EventId.toText id; "model" ]
    |> requireOk "model operation id"

let private admit limits store thread id value at =
    AgentInbox.admitWithDisposition contentLimits limits store id thread source EventKind.Input [ content value ] at
    |> requireOk "admit event"

let private problem value =
    AgentContent.tryCreate contentLimits [ content value ]
    |> requireOk "problem"
    |> Problem.create

let private returned = CallOutcome.Returned RecordedOutput.NoContent |> Codec.encode

let ``event admission is atomic idempotent and ordered`` () =
    let store, _, thread = createStore ()
    use store = store
    let id = eventId "atomic-event"

    let _, created = admit (workLimits 4) store thread id "hello" 10L
    Expect.isTrue created "the first stable identity creates the fact"

    let event = AgentStore.readEvent store (EventId.toText id) |> requireOk "event"

    let operation =
        AgentStore.readOperation store (modelId id |> OperationId.toText)
        |> requireOk "model operation"

    Expect.equal operation.eventId event.id "the model operation is derived from the event"
    Expect.equal operation.position (event.position + 1L) "one global order covers both facts"
    Expect.equal operation.state OperationState.Open "new work is open"

    let _, repeated = admit (workLimits 4) store thread id "hello" 11L
    Expect.isFalse repeated "an exact retry finds the committed fact"

    Expect.isError
        (AgentInbox.admitWithDisposition
            contentLimits
            (workLimits 4)
            store
            id
            thread
            source
            EventKind.Input
            [ content "different" ]
            12L)
        "one identity cannot name different input"

let ``capacity is checked after stable identity deduplication`` () =
    let store, _, thread = createStore ()
    use store = store
    let limits = workLimits 1
    let first = eventId "capacity-first"

    admit limits store thread first "first" 10L |> ignore
    let _, repeated = admit limits store thread first "first" 11L
    Expect.isFalse repeated "a retry consumes no second obligation"

    Expect.isError
        (AgentInbox.admit
            contentLimits
            limits
            store
            (eventId "capacity-second")
            thread
            source
            EventKind.Input
            [ content "second" ]
            12L)
        "new work is refused once the fixed pending allowance is full"

let ``one running attempt owns an operation and terminal completion is durable`` () =
    let store, _, thread = createStore ()
    use store = store
    let id = eventId "attempt-event"
    admit (workLimits 4) store thread id "work" 10L |> ignore
    let operationId = modelId id |> OperationId.toText

    let _, attempt =
        AgentStore.startAttempt store operationId AttemptKind.Execute "model" 20L 30L (Some [| 1uy |])
        |> requireOk "start attempt"

    Expect.isError
        (AgentStore.startAttempt store operationId AttemptKind.Execute "model" 21L 31L (Some [| 2uy |]))
        "a second worker cannot claim the same operation"

    AgentStore.completeAttempt store attempt.id 25L returned None None OperationCompletion.Settle
    |> requireOk "complete attempt"

    let stored = AgentStore.readAttempt store attempt.id |> requireOk "attempt"
    Expect.equal stored.completedAt (Some 25L) "completion is stored on the claimed attempt"
    Expect.equal stored.outcome (Some returned) "the invocation outcome remains exact"

    Expect.equal
        (AgentStore.readOperation store operationId |> requireOk "operation" |> _.state)
        OperationState.Settled
        "the logical intent settles in the same transaction"

    Expect.isTrue
        (AgentStore.hasReturnedAttempt store operationId |> requireOk "returned attempt")
        "call outcome is queryable without a second result table"

let private childOperation parent event thread position identity exclusion =
    { id = OperationId.derive [ identity ] |> requireOk "child id" |> OperationId.toText
      position = position
      threadId = ThreadId.toText thread
      eventId = EventId.toText event
      subjectId = None
      parentAttemptId = Some parent
      parentPosition = Some position
      kind = OperationKind.Capability
      payload =
        Some(
            Codec.encode (
                CapabilityCall.Reply(AgentContent.tryCreate contentLimits [ content identity ] |> requireOk "call")
            )
        )
      state = OperationState.Open
      problem = None
      readyAt = 1L
      adapter = Some "test-tool"
      fingerprint = Some(String.replicate 64 "a")
      replayPolicy = ReplayPolicy.Repeatable
      createsResultEvent = false
      reservesReminderSlot = false
      exclusionKey = exclusion
      createdAt = 1L
      updatedAt = 1L }

let ``an exclusion key serializes only the operations that share it`` () =
    let store, _, thread = createStore ()
    use store = store
    let event = eventId "exclusion-event"
    admit (workLimits 8) store thread event "work" 1L |> ignore
    let modelOperation = modelId event |> OperationId.toText

    let _, modelAttempt =
        AgentStore.startAttempt store modelOperation AttemptKind.Execute "model" 2L 3L (Some [| 1uy |])
        |> requireOk "model attempt"

    AgentStore.completeAttempt store modelAttempt.id 3L returned None None OperationCompletion.Settle
    |> requireOk "settle model"

    let first =
        childOperation modelAttempt.id event thread 20L "first-child" (Some "shared")

    let second =
        childOperation modelAttempt.id event thread 21L "second-child" (Some "shared")

    let independent =
        childOperation modelAttempt.id event thread 22L "independent-child" (Some "other")

    AgentStore.appendOperation store first |> requireOk "first child"
    AgentStore.appendOperation store second |> requireOk "second child"
    AgentStore.appendOperation store independent |> requireOk "independent child"

    Expect.equal
        (AgentStore.nextEligible store 10L |> requireOk "eligible" |> Option.map _.id)
        (Some first.id)
        "the oldest eligible operation is selected"

    let _, firstAttempt =
        AgentStore.startAttempt store first.id AttemptKind.Execute "test-tool" 10L 20L None
        |> requireOk "claim first"

    Expect.equal
        (AgentStore.nextEligible store 10L
         |> requireOk "parallel eligible"
         |> Option.map _.id)
        (Some independent.id)
        "a different key can progress while the shared key is owned"

    AgentStore.completeAttempt store firstAttempt.id 11L returned None None OperationCompletion.Settle
    |> requireOk "settle first"

    Expect.equal
        (AgentStore.nextEligible store 12L |> requireOk "next shared" |> Option.map _.id)
        (Some second.id)
        "the next operation becomes eligible after its predecessor settles"

let ``operator resolution settles blocked work and releases its exclusion key`` () =
    let store, _, thread = createStore ()
    use store = store
    let event = eventId "resolved-operation"
    admit (workLimits 8) store thread event "work" 1L |> ignore
    let modelOperation = modelId event |> OperationId.toText

    let _, modelAttempt =
        AgentStore.startAttempt store modelOperation AttemptKind.Execute "model" 2L 3L (Some [| 1uy |])
        |> requireOk "model attempt"

    AgentStore.completeAttempt store modelAttempt.id 3L returned None None OperationCompletion.Settle
    |> requireOk "settle model"

    let first =
        childOperation modelAttempt.id event thread 20L "blocked-child" (Some "shared")

    let second =
        childOperation modelAttempt.id event thread 21L "waiting-child" (Some "shared")

    AgentStore.appendOperation store first |> requireOk "first child"
    AgentStore.appendOperation store second |> requireOk "second child"

    let _, attempt =
        AgentStore.startAttempt store first.id AttemptKind.Execute "test-tool" 10L 11L None
        |> requireOk "claim first"

    let indeterminate =
        CallOutcome.Indeterminate(problem "unknown external outcome") |> Codec.encode

    AgentStore.completeAttempt
        store
        attempt.id
        11L
        indeterminate
        None
        None
        (OperationCompletion.Block(Codec.encode (problem "unknown external outcome")))
    |> requireOk "block first"

    Expect.isNone
        (AgentStore.nextEligible store 12L |> requireOk "blocked queue")
        "the blocked predecessor keeps the shared exclusion key"

    Expect.isNone
        (AgentStore.nextDueAt store |> requireOk "blocked due time")
        "blocked work does not keep the scheduler immediately due"

    let resultEvent =
        AgentOperation.resolve
            contentLimits
            store
            first.id
            (EventSource.tryCreate "operator" "test" None |> requireOk "operator source")
            12L
            (BlockedOperationResolution.Failed(problem "operator abandoned uncertain work"))
        |> requireOk "resolve first"

    Expect.isNone resultEvent "a capability without result Events settles directly"

    Expect.equal
        (AgentStore.readOperation store first.id
         |> requireOk "resolved operation"
         |> _.state)
        OperationState.Settled
        "resolution settles the blocked operation"

    Expect.equal
        (AgentStore.nextEligible store 12L
         |> requireOk "released queue"
         |> Option.map _.id)
        (Some second.id)
        "settlement releases the exclusion key"

    Expect.equal
        (AgentStore.nextDueAt store |> requireOk "released due time")
        (Some second.readyAt)
        "released work becomes due at its recorded time"

    let resolutionAttempt =
        AgentStore.attemptsByOperation store first.id
        |> requireOk "resolution attempts"
        |> List.last

    Expect.equal resolutionAttempt.kind AttemptKind.Reconcile "operator resolution is a reconciliation Attempt"
    Expect.equal resolutionAttempt.adapter "operator" "the source adapter records who resolved the operation"
    Expect.equal resolutionAttempt.startedAt resolutionAttempt.completedAt.Value "resolution is an atomic observation"

let ``operator confirmation creates the capability result Event atomically`` () =
    let store, _, thread = createStore ()
    use store = store
    let event = eventId "confirmed-operation"
    admit (workLimits 8) store thread event "work" 1L |> ignore
    let modelOperation = modelId event |> OperationId.toText

    let _, modelAttempt =
        AgentStore.startAttempt store modelOperation AttemptKind.Execute "model" 2L 3L (Some [| 1uy |])
        |> requireOk "model attempt"

    AgentStore.completeAttempt store modelAttempt.id 3L returned None None OperationCompletion.Settle
    |> requireOk "settle model"

    let operation =
        { childOperation modelAttempt.id event thread 20L "confirmed-child" None with
            createsResultEvent = true }

    AgentStore.appendOperation store operation |> requireOk "capability operation"

    let _, attempt =
        AgentStore.startAttempt store operation.id AttemptKind.Execute "test-tool" 10L 11L None
        |> requireOk "claim capability"

    let uncertain = problem "unknown external outcome"

    AgentStore.completeAttempt
        store
        attempt.id
        11L
        (Codec.encode (CallOutcome.Indeterminate uncertain: CallOutcome<RecordedOutput>))
        None
        None
        (OperationCompletion.Block(Codec.encode uncertain))
    |> requireOk "block capability"

    let confirmed =
        AgentContent.tryCreate contentLimits [ content "confirmed output" ]
        |> requireOk "confirmed content"

    let resultEvent =
        AgentOperation.resolve
            contentLimits
            store
            operation.id
            (EventSource.tryCreate "operator" "test" None |> requireOk "operator source")
            12L
            (BlockedOperationResolution.Returned(Some confirmed))
        |> requireOk "confirm capability"
        |> Option.defaultWith (fun () -> failtest "result Event is missing")

    Expect.equal (AgentEvent.kind resultEvent) EventKind.CapabilityResult "confirmation creates a capability result"

    Expect.equal
        (resultEvent |> AgentEvent.thread |> ThreadId.toText)
        operation.threadId
        "the result returns to the owning thread"

    Expect.equal
        (resultEvent |> AgentEvent.content)
        (confirmed |> AgentContent.content)
        "the operator-confirmed content is exact"

    let resultModelOperation =
        OperationId.derive [ resultEvent |> AgentEvent.id |> EventId.toText; "model" ]
        |> requireOk "result model identity"
        |> OperationId.toText
        |> AgentStore.readOperation store
        |> requireOk "result model operation"

    Expect.equal resultModelOperation.state OperationState.Open "the confirmed result continues the agent loop"

let ``operator retry reopens the same blocked operation`` () =
    let store, _, thread = createStore ()
    use store = store
    let event = eventId "operator-retry"
    admit (workLimits 4) store thread event "work" 1L |> ignore
    let operationId = modelId event |> OperationId.toText

    let _, attempt =
        AgentStore.startAttempt store operationId AttemptKind.Execute "model" 2L 3L (Some [| 1uy |])
        |> requireOk "start model"

    let indeterminate = problem "provider outcome is unknown"

    AgentStore.completeAttempt
        store
        attempt.id
        3L
        (Codec.encode (CallOutcome.Indeterminate indeterminate: CallOutcome<RecordedOutput>))
        None
        None
        (OperationCompletion.Block(Codec.encode indeterminate))
    |> requireOk "block model"

    AgentOperation.resolve
        contentLimits
        store
        operationId
        (EventSource.tryCreate "operator" "test" None |> requireOk "operator source")
        4L
        (BlockedOperationResolution.Retry(problem "retry was approved"))
    |> requireOk "retry model"
    |> Expect.isNone
    <| "retry does not invent a result Event"

    let reopened =
        AgentStore.readOperation store operationId |> requireOk "reopened operation"

    Expect.equal reopened.state OperationState.Open "the same intent is open again"
    Expect.equal reopened.readyAt 4L "an approved retry is eligible immediately"

    Expect.equal
        (AgentStore.nextEligible store 4L
         |> requireOk "eligible retry"
         |> Option.map _.id)
        (Some operationId)
        "the scheduler can claim the original operation"

let ``a rejected decision completes its attempt and retries the same operation`` () =
    let store, _, thread = createStore ()
    use store = store
    let id = eventId "rejected-decision"
    admit (workLimits 4) store thread id "work" 1L |> ignore
    let operationId = modelId id |> OperationId.toText

    let _, attempt =
        AgentStore.startAttempt store operationId AttemptKind.Execute "model" 2L 10L (Some [| 1uy |])
        |> requireOk "start model"

    let decision =
        Decision.tryCreate { maxActions = 1 } [] [] None |> requireOk "decision"

    let result =
        AgentStore.commitDecision
            (workLimits 4)
            store
            attempt.id
            3L
            returned
            (Codec.encode decision)
            (Codec.encode DecisionOutcome.Applied)
            (fun rejection ->
                let outcome =
                    match rejection with
                    | DecisionCommitRejection.Stale -> DecisionOutcome.Stale
                    | _ -> DecisionOutcome.Rejected(problem "rejected")

                Codec.encode outcome, 5L)
            (fun _ _ -> Error DecisionCommitRejection.Stale)
        |> requireOk "reject decision"

    Expect.equal result (DecisionCommitResult.NotApplied DecisionCommitRejection.Stale) "the rejection is explicit"

    let operation =
        AgentStore.readOperation store operationId |> requireOk "retried operation"

    Expect.equal operation.state OperationState.Open "the original semantic intent remains open"
    Expect.equal operation.readyAt 5L "retry timing is durable"

    let stored = AgentStore.readAttempt store attempt.id |> requireOk "rejected attempt"
    Expect.equal stored.completedAt (Some 3L) "the physical call is terminal"

    Expect.equal
        (stored.decisionOutcome
         |> Option.map (Codec.decode<DecisionOutcome> >> requireOk "decision outcome"))
        (Some DecisionOutcome.Stale)
        "the reason for not applying is stored beside the decision"

let ``decision completion and its derived records commit in causal order or roll back together`` () =
    let store, _, thread = createStore ()
    use store = store
    let event = eventId "decision-order"
    admit (workLimits 8) store thread event "work" 1L |> ignore
    let operationId = modelId event |> OperationId.toText

    let _, attempt =
        AgentStore.startAttempt store operationId AttemptKind.Execute "model" 2L 10L (Some [| 1uy |])
        |> requireOk "start model"

    let call = childOperation attempt.id event thread 0L "decision-child" None
    let input = AgentStore.readEvent store (EventId.toText event) |> requireOk "input"

    let continuation =
        { input with
            id = eventId "decision-continuation" |> EventId.toText
            createdAt = 3L }

    let decision =
        Decision.tryCreate { maxActions = 1 } [] [] None |> requireOk "decision"

    let commit calls =
        AgentStore.commitDecision
            (workLimits 8)
            store
            attempt.id
            3L
            returned
            (Codec.encode decision)
            (Codec.encode DecisionOutcome.Applied)
            (fun _ -> failtest "unexpected decision rejection")
            (fun _ threadRow ->
                Ok
                    { statePayload = None
                      threadId = threadRow.id
                      threadRevision = threadRow.revision
                      threadPayload = threadRow.payload
                      calls = calls
                      continuation = Some continuation
                      contentReferences = [] })

    let before = AgentStore.readState store |> requireOk "state before"

    let threadBefore =
        AgentStore.readThread store (ThreadId.toText thread)
        |> requireOk "thread before"

    let operationBefore =
        AgentStore.readOperation store operationId |> requireOk "operation before"

    Expect.isError (commit [ call; call ]) "a duplicate derived call fails after attempting completion"

    Expect.equal
        (AgentStore.readState store |> requireOk "state after rollback")
        before
        "position allocation rolls back"

    Expect.equal
        (AgentStore.readAttempt store attempt.id |> requireOk "attempt after rollback")
        attempt
        "completion rolls back"

    Expect.equal
        (AgentStore.readThread store (ThreadId.toText thread)
         |> requireOk "thread after rollback")
        threadBefore
        "thread update rolls back"

    Expect.equal
        (AgentStore.readOperation store operationId
         |> requireOk "operation after rollback")
        operationBefore
        "settlement rolls back"

    Expect.isError (AgentStore.readOperation store call.id) "no derived call survives the failed transaction"

    Expect.equal
        (commit [ call ] |> requireOk "commit decision")
        DecisionCommitResult.Applied
        "the same attempt can still complete"

    let completed =
        AgentStore.readAttempt store attempt.id |> requireOk "completed attempt"

    let storedCall = AgentStore.readOperation store call.id |> requireOk "derived call"

    let storedInput =
        AgentStore.readEvent store continuation.id |> requireOk "continuation"

    Expect.isGreaterThan completed.position attempt.position "completion receives a new position"
    Expect.isLessThan completed.position storedCall.position "model result precedes its requested call"
    Expect.isLessThan storedCall.position storedInput.position "continuation follows the requested call"
    Expect.equal storedCall.parentAttemptId (Some attempt.id) "attempt identity is unchanged"

    let path = AgentStore.databasePath store |> Path.GetDirectoryName
    (store :> IDisposable).Dispose()
    use reopened = AgentStore.openExisting path |> requireOk "reopen"

    Expect.equal
        (AgentStore.readAttempt reopened attempt.id |> requireOk "reopened attempt")
        completed
        "completion order survives reopening"

let tests =
    testList
        "Galatea.Runtime.AgentStoreTests"
        [ testList
              "unit"
              [ testCase
                    "store implementation is not a public runtime API"
                    ``store implementation is not a public runtime API``
                testCase
                    "event admission is atomic idempotent and ordered"
                    ``event admission is atomic idempotent and ordered``
                testCase
                    "capacity is checked after stable identity deduplication"
                    ``capacity is checked after stable identity deduplication``
                testCase
                    "one running attempt owns an operation and terminal completion is durable"
                    ``one running attempt owns an operation and terminal completion is durable``
                testCase
                    "an exclusion key serializes only the operations that share it"
                    ``an exclusion key serializes only the operations that share it``
                testCase
                    "operator resolution settles blocked work and releases its exclusion key"
                    ``operator resolution settles blocked work and releases its exclusion key``
                testCase
                    "operator confirmation creates the capability result Event atomically"
                    ``operator confirmation creates the capability result Event atomically``
                testCase
                    "operator retry reopens the same blocked operation"
                    ``operator retry reopens the same blocked operation``
                testCase
                    "a rejected decision completes its attempt and retries the same operation"
                    ``a rejected decision completes its attempt and retries the same operation``
                testCase
                    "decision completion and its derived records commit in causal order or roll back together"
                    ``decision completion and its derived records commit in causal order or roll back together`` ] ]
