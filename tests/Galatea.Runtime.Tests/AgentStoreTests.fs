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

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-agent-store-test-" + Guid.NewGuid().ToString("N"))

let private decisionLimits =
    AgentWorkLimits.tryCreate 64 64 64 |> requireOk "decision limits"

let private event id position state : EventRow =
    { id = id
      position = position
      historyPosition = None
      threadId = "thread-1"
      kind = Galatea.Core.EventKind.Input
      source = [| 1uy |]
      payloadDigest = PayloadDigest.compute [| byte position |]
      payload = [| byte position |]
      detailAvailable = true
      state = state
      createdAt = position }

let private operation id position eventId parent parentPosition kind state : OperationRow =
    { id = id
      position = position
      threadId = "thread-1"
      eventId = eventId
      subjectId = None
      parentId = parent
      parentPosition = parentPosition
      kind = kind
      payload = [| byte position |]
      detailAvailable = true
      state = state
      dueAt = None
      createdAt = position
      updatedAt = position }

let ``one owner creates and reopens a seven-table store`` () =
    let path = directory ()

    do
        use store = AgentStore.create path [| 1uy |] 10L |> requireOk "create"
        Expect.equal (AgentStore.readState store |> requireOk "read state" |> _.revision) 0L "state starts at zero"
        Expect.isError (AgentStore.openExisting path) "the operating-system lock rejects a second owner"

    use reopened = AgentStore.openExisting path |> requireOk "reopen"
    Expect.equal (AgentStore.readState reopened |> requireOk "reopen state" |> _.payload) [| 1uy |] "state survives"

let ``event admission is bounded after exact deduplication`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"
    let limits = AgentWorkLimits.tryCreate 1 2 1 |> requireOk "work limits"

    let admit id payload =
        AgentStore.admitEvent limits store id "thread-1" Galatea.Core.EventKind.Input [| 1uy |] payload [] 2L

    Expect.isTrue (admit "bounded-event" [| 2uy |] |> requireOk "first admission" |> _.created) "the first event fits"

    Expect.isFalse
        (admit "bounded-event" [| 2uy |] |> requireOk "repeat admission" |> _.created)
        "an exact retry remains idempotent at the limit"

    match admit "overflow-event" [| 3uy |] with
    | Error { reason = AgentStoreFailure.LimitExceeded AgentWorkLimit.PendingEvents } -> ()
    | result -> failtestf "unexpected admission result: %A" result

    Expect.isTrue
        (AgentStore.admitDerivedEvent
            store
            "derived-event"
            "thread-1"
            Galatea.Core.EventKind.OperationChange
            [| 1uy |]
            [| 4uy |]
            []
            3L
         |> requireOk "derived admission"
         |> _.created)
        "an outcome derived from committed work retains its recording path"

let ``decision capacity accounts for cancellations before additions`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"
    let limits = AgentWorkLimits.tryCreate 4 2 1 |> requireOk "work limits"
    let cause = event "capacity-event" 1L EventState.Settled
    AgentStore.appendEvent store cause |> requireOk "event"

    let model =
        operation "capacity-model" 2L cause.id None None OperationKind.Model OperationState.Settled

    AgentStore.appendOperation store model |> requireOk "model"

    AgentStore.appendOperation
        store
        (operation "capacity-tool" 3L cause.id (Some model.id) (Some 0L) OperationKind.CallTool OperationState.Ready)
    |> requireOk "tool"

    AgentStore.appendOperation
        store
        { operation
              "capacity-reminder"
              4L
              cause.id
              (Some model.id)
              (Some 1L)
              OperationKind.ScheduleReminder
              OperationState.Waiting with
            subjectId = Some "capacity-reminder-id"
            dueAt = Some 100L }
    |> requireOk "reminder"

    Expect.equal
        (AgentStore.decisionLimit limits 0 0 1 store |> requireOk "reminder limit")
        (Some AgentWorkLimit.Reminders)
        "a second active reminder is rejected"

    Expect.equal
        (AgentStore.decisionLimit limits 0 1 0 store |> requireOk "operation limit")
        (Some AgentWorkLimit.ActiveOperations)
        "another active operation is rejected"

    Expect.isNone
        (AgentStore.decisionLimit limits 1 1 1 store |> requireOk "replacement capacity")
        "canceling one reminder frees both its reminder slot and active-operation slot"

let ``durable scheduling rotates work kinds and freezes each sweep`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"

    let trigger = event "schedule-event" 1L EventState.Ready
    AgentStore.appendEvent store trigger |> requireOk "event"

    let model =
        operation "schedule-model" 2L trigger.id None None OperationKind.Model OperationState.Ready

    AgentStore.appendOperation store model |> requireOk "model"

    let reminder =
        { operation
              "schedule-reminder"
              3L
              trigger.id
              (Some model.id)
              (Some 0L)
              OperationKind.ScheduleReminder
              OperationState.Waiting with
            dueAt = Some 10L }

    AgentStore.appendOperation store reminder |> requireOk "reminder"

    let claim () =
        AgentStore.claimNextWork store 10L
        |> requireOk "claim"
        |> Option.defaultWith (fun () -> failtest "scheduled work is missing")

    let identity =
        function
        | AgentWork.Event row -> "event", row.id
        | AgentWork.Operation row when row.state = OperationState.Waiting -> "reminder", row.id
        | AgentWork.Operation row -> "operation", row.id

    Expect.equal (claim () |> identity) ("event", trigger.id) "events receive the first kind slot"
    Expect.equal (claim () |> identity) ("operation", model.id) "operations receive the next kind slot"
    Expect.equal (claim () |> identity) ("reminder", reminder.id) "due reminders receive the next kind slot"

    let later =
        operation "schedule-later" 4L trigger.id (Some model.id) (Some 1L) OperationKind.Reply OperationState.Ready

    AgentStore.appendOperation store later |> requireOk "later operation"

    Expect.equal (claim () |> identity) ("event", trigger.id) "an unchanged event cannot monopolize the loop"

    Expect.equal (claim () |> identity) ("operation", model.id) "new work waits until the operation sweep wraps"

    claim () |> ignore

    Expect.equal
        (claim () |> identity)
        ("event", trigger.id)
        "the kind rotation remains durable across a complete cycle"

    Expect.equal (claim () |> identity) ("operation", later.id) "the frozen sweep then reaches later work"

let ``thread ownership is reconstructed from each first event source`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"

    let append id position threadId adapter channel =
        let source = EventSource.tryCreate adapter channel None |> requireOk "source"

        AgentStore.appendEvent
            store
            { event id position EventState.Ready with
                threadId = threadId
                source = Codec.encode source }
        |> requireOk "append event"

    append "scratch-first" 1L "scratch-thread" "subagent" "initial"
    append "main-first" 2L "main-thread" "console" "stdin"
    append "scratch-later" 3L "scratch-thread" "console" "stdin"

    Expect.sequenceEqual
        (AgentStore.threadsByFirstEventAdapter 2 "subagent" store
         |> requireOk "scratch threads"
         |> List.map fst)
        [ "scratch-thread" ]
        "later events cannot change the adapter that owns a thread"

let ``due work lookup can exclude scratch threads`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"

    let appendThread threadId eventId modelId position due =
        AgentStore.appendEvent
            store
            { event eventId position EventState.Settled with
                threadId = threadId }
        |> requireOk "event"

        let model =
            { operation modelId (position + 1L) eventId None None OperationKind.Model OperationState.Settled with
                threadId = threadId }

        AgentStore.appendOperation store model |> requireOk "model"

        AgentStore.appendOperation
            store
            { operation
                  (modelId + "-reminder")
                  (position + 2L)
                  eventId
                  (Some modelId)
                  (Some 0L)
                  OperationKind.ScheduleReminder
                  OperationState.Waiting with
                threadId = threadId
                subjectId = Some(modelId + "-reminder-id")
                dueAt = Some due }
        |> requireOk "reminder"

    appendThread "scratch-thread" "scratch-event" "scratch-model" 1L 5L
    appendThread "main-thread" "main-event" "main-model" 4L 10L

    Expect.equal
        (AgentStore.nextDueAt store |> requireOk "all due work")
        (Some 5L)
        "the ordinary lookup sees every thread"

    Expect.equal
        (AgentStore.nextDueAtExcluding [ "scratch-thread" ] store
         |> requireOk "main due work")
        (Some 10L)
        "the main waiter ignores scratch-owned reminders"

let ``terminal thread closure abandons model work but preserves committed effects`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"
    let trigger = event "terminal-child-event" 1L EventState.Ready
    AgentStore.appendEvent store trigger |> requireOk "event"

    let model =
        operation "terminal-child-model" 2L trigger.id None None OperationKind.Model OperationState.Ready

    AgentStore.appendOperation store model |> requireOk "model"

    let effect =
        operation
            "terminal-child-effect"
            3L
            trigger.id
            (Some model.id)
            (Some 0L)
            OperationKind.CallTool
            OperationState.Ready

    AgentStore.appendOperation store effect |> requireOk "effect"

    Expect.isTrue
        (AgentStore.threadNeedsTerminalCleanup store trigger.threadId
         |> requireOk "pending terminal cleanup")
        "retention can protect the start request before cleanup resumes"

    Expect.equal
        (AgentStore.closeThreadModelWork store trigger.threadId 10L
         |> requireOk "close model work")
        2
        "the event and model operation are closed together"

    Expect.equal
        (AgentStore.readEvent store trigger.id |> requireOk "closed event" |> _.state)
        EventState.Settled
        "a terminal child cannot start another model turn"

    Expect.equal
        (AgentStore.readOperation store model.id |> requireOk "closed model" |> _.state)
        OperationState.Settled
        "an unstarted model operation is abandoned"

    Expect.equal
        (AgentStore.readOperation store effect.id
         |> requireOk "preserved effect"
         |> _.state)
        OperationState.Ready
        "a previously committed external effect remains executable"

    Expect.isTrue
        (AgentStore.hasEffectWorkInThread store trigger.threadId 10L
         |> requireOk "effect work")
        "terminal cleanup can find the preserved effect"

let ``decision commit updates state event model and effects atomically`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"

    AgentStore.admitThread
        store
        1
        { id = "thread-1"
          revision = 0L
          payload = [| 1uy |] }
    |> requireOk "thread"
    |> ignore

    AgentStore.appendEvent store (event "event-1" 1L EventState.Ready)
    |> requireOk "append event"

    let model =
        operation "model-1" 1L "event-1" None None OperationKind.Model OperationState.Ready

    AgentStore.beginModel store "event-1" model |> requireOk "begin model"

    let modelAttempt: AttemptRow =
        { operationId = "model-1"
          number = 1L
          adapter = "fake-model"
          policy = AttemptPolicy.Repeatable
          state = AttemptState.Running
          startedAt = 11L
          completedAt = None }

    AgentStore.startAttempt store modelAttempt |> requireOk "start model attempt"

    let modelObservation: ObservationRow =
        { id = "model-observation-1"
          position = 1L
          operationId = "model-1"
          attemptNumber = Some 1L
          outcome = ObservationOutcome.Returned
          payload = [| 2uy |]
          detailAvailable = true
          createsEvent = false
          recordedAt = 20L }

    let effects =
        [ operation
              "effect-1"
              2L
              "event-1"
              (Some "model-1")
              (Some 0L)
              OperationKind.ReplaceProfile
              OperationState.Settled
          operation "effect-2" 3L "event-1" (Some "model-1") (Some 1L) OperationKind.Reply OperationState.Ready ]

    Expect.equal
        (AgentStore.commitDecision
            store
            decisionLimits
            None
            "event-1"
            "model-1"
            (Some 0L)
            (Some [| 2uy |])
            "thread-1"
            0L
            [| 2uy |]
            20L
            modelObservation
            effects
            None
            []
            []
            []
         |> requireOk "commit decision")
        DecisionCommitResult.Committed
        "the complete decision commits"

    let current = AgentStore.readState store |> requireOk "read committed state"
    Expect.equal current.revision 1L "one state-changing decision advances the shared revision"
    Expect.equal current.payload [| 2uy |] "the next typed state is durable"

    Expect.equal
        (AgentStore.readOperation store "effect-1"
         |> requireOk "read first effect"
         |> _.parentPosition)
        (Some 0L)
        "the first effect keeps its committed parent position"

    Expect.equal
        (AgentStore.readOperation store "effect-2"
         |> requireOk "read second effect"
         |> _.parentPosition)
        (Some 1L)
        "the second effect keeps its committed parent position"

    let conflicting =
        [ operation "effect-3" 4L "event-1" (Some "model-1") (Some 0L) OperationKind.CallTool OperationState.Ready ]

    Expect.isError
        (AgentStore.commitDecision
            store
            decisionLimits
            None
            "event-1"
            "model-1"
            (Some 1L)
            (Some [| 3uy |])
            "thread-1"
            1L
            [| 3uy |]
            21L
            modelObservation
            conflicting
            None
            []
            []
            [])
        "a conflicting decision cannot partially update state"

    Expect.equal
        (AgentStore.readState store |> requireOk "read after conflict" |> _.payload)
        [| 2uy |]
        "a rejected transaction preserves the earlier state"

let ``attempt precedes observation and unknown remains uncertain`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"

    AgentStore.appendEvent store (event "cause-event" 1L EventState.Settled)
    |> requireOk "append event"

    let model =
        operation "model-1" 2L "cause-event" None None OperationKind.Model OperationState.Settled

    AgentStore.appendOperation store model |> requireOk "append model"

    let effect =
        operation "effect-1" 3L "cause-event" (Some model.id) (Some 0L) OperationKind.CallTool OperationState.Ready

    AgentStore.appendOperation store effect |> requireOk "append operation"

    let attempt: AttemptRow =
        { operationId = "effect-1"
          number = 1L
          adapter = "fake"
          policy = AttemptPolicy.AtMostOnce
          state = AttemptState.Running
          startedAt = 2L
          completedAt = None }

    AgentStore.startAttempt store attempt |> requireOk "start attempt"

    let observation: ObservationRow =
        { id = "observation-1"
          position = 1L
          operationId = "effect-1"
          attemptNumber = Some 1L
          outcome = ObservationOutcome.Unknown
          payload = [| 5uy |]
          detailAvailable = true
          createsEvent = true
          recordedAt = 3L }

    AgentStore.recordObservation
        store
        3L
        observation
        []
        (Some
            { event observation.id 4L EventState.Ready with
                kind = Galatea.Core.EventKind.OperationChange })
    |> requireOk "record observation"

    Expect.equal
        (AgentStore.readOperation store "effect-1"
         |> requireOk "read operation"
         |> _.state)
        OperationState.Uncertain
        "an unknown external result is not converted to failure or success"

let ``a repeatable unknown attempt becomes ready again`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"

    AgentStore.appendEvent store (event "event-1" 1L EventState.Settled)
    |> requireOk "append event"

    let model =
        operation "model-1" 2L "event-1" None None OperationKind.Model OperationState.Settled

    AgentStore.appendOperation store model |> requireOk "append model"

    let effect =
        operation "effect-repeatable" 3L "event-1" (Some model.id) (Some 0L) OperationKind.CallTool OperationState.Ready

    AgentStore.appendOperation store effect |> requireOk "append operation"

    AgentStore.startAttempt
        store
        { operationId = effect.id
          number = 1L
          adapter = "repeatable"
          policy = AttemptPolicy.Repeatable
          state = AttemptState.Running
          startedAt = 2L
          completedAt = None }
    |> requireOk "start attempt"

    AgentStore.recordObservation
        store
        3L
        { id = "observation-repeatable"
          position = 2L
          operationId = effect.id
          attemptNumber = Some 1L
          outcome = ObservationOutcome.Unknown
          payload = [| 5uy |]
          detailAvailable = true
          createsEvent = false
          recordedAt = 3L }
        []
        None
    |> requireOk "record observation"

    Expect.equal
        (AgentStore.readOperation store effect.id
         |> requireOk "read operation"
         |> _.state)
        OperationState.Ready
        "the durable retry policy makes the same operation eligible for another attempt"

let tests =
    testList
        "Galatea.Runtime.AgentStoreTests"
        [ testList
              "unit"
              [ testCase
                    "one owner creates and reopens a seven-table store"
                    ``one owner creates and reopens a seven-table store``
                testCase
                    "event admission is bounded after exact deduplication"
                    ``event admission is bounded after exact deduplication``
                testCase
                    "decision capacity accounts for cancellations before additions"
                    ``decision capacity accounts for cancellations before additions``
                testCase
                    "durable scheduling rotates work kinds and freezes each sweep"
                    ``durable scheduling rotates work kinds and freezes each sweep``
                testCase
                    "thread ownership is reconstructed from each first event source"
                    ``thread ownership is reconstructed from each first event source``
                testCase "due work lookup can exclude scratch threads" ``due work lookup can exclude scratch threads``
                testCase
                    "terminal thread closure abandons model work but preserves committed effects"
                    ``terminal thread closure abandons model work but preserves committed effects``
                testCase
                    "decision commit updates state event model and effects atomically"
                    ``decision commit updates state event model and effects atomically``
                testCase
                    "attempt precedes observation and unknown remains uncertain"
                    ``attempt precedes observation and unknown remains uncertain``
                testCase
                    "a repeatable unknown attempt becomes ready again"
                    ``a repeatable unknown attempt becomes ready again`` ] ]
