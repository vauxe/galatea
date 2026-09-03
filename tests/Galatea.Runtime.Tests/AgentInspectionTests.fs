module Galatea.Runtime.AgentInspectionTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private limits: ContentLimits =
    { maxParts = 4
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 512L }

let private viewLimits: CurrentViewLimits = { maxGoals = 4; maxMemoryItems = 4 }
let private workLimits = AgentWorkLimits.tryCreate 8 8 2 |> requireOk "work limits"

let private exact value =
    ExactText.tryCreate limits.maxInlineUtf8Bytes value |> requireOk "text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "nonblank"

let private content value =
    AgentContent.tryCreate limits [ ContentPart.Text(exact value) ]
    |> requireOk "content"

let ``inspection derives lifecycle views from operations and attempts`` () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-inspection-test-" + Guid.NewGuid().ToString("N"))

    use store =
        AgentSession.create directory (exact "profile") (nonBlank "/workspace") (Instant 1L) limits
        |> requireOk "session"

    let state = AgentSession.read viewLimits store |> requireOk "state"
    let thread = AgentState.defaultThread state
    let event = EventId.derive [ "inspection-event" ] |> requireOk "event"
    let source = EventSource.tryCreate "test" "inspection" None |> requireOk "source"

    AgentInbox.admit limits workLimits store event thread source EventKind.Input [] 10L
    |> requireOk "admit"
    |> ignore

    let operation =
        OperationId.derive [ EventId.toText event; "model" ] |> requireOk "operation"

    let operationText = OperationId.toText operation

    let before = AgentInspection.read 8 store |> requireOk "pending status"
    Expect.equal before.eventCounts[EventProgress.Pending] 1L "open model work makes its event pending"
    Expect.equal before.operationCounts[OperationState.Open] 1L "logical work is counted once"
    Expect.equal before.attemptCounts[AttemptProgress.Running] 0L "ready work has no physical owner"
    Expect.equal before.unsettledEvents.Head.progress EventProgress.Pending "bounded detail carries the derived view"

    let _, attempt =
        AgentStore.startAttempt store operationText AttemptKind.Execute "model" 11L 20L (Some [| 1uy |])
        |> requireOk "attempt"

    let running = AgentInspection.read 8 store |> requireOk "running status"
    Expect.equal running.attemptCounts[AttemptProgress.Running] 1L "a durable claim is visible"

    AgentStore.completeAttempt
        store
        attempt.id
        12L
        (Codec.encode (
            CallOutcome.Failed(
                AgentContent.tryCreate limits [ ContentPart.Text(exact "failed") ]
                |> requireOk "problem"
                |> Problem.create
            )
        ))
        None
        None
        (OperationCompletion.Block(Codec.encode "failed"))
    |> requireOk "block"

    let blocked = AgentInspection.read 8 store |> requireOk "blocked status"
    Expect.equal blocked.eventCounts[EventProgress.Blocked] 1L "the model operation owns event progress"
    Expect.equal blocked.operationCounts[OperationState.Blocked] 1L "blocked intent remains operator-visible"
    Expect.equal blocked.attemptCounts[AttemptProgress.Completed] 1L "the physical call is terminal"
    Expect.equal blocked.unsettledEventCount 1L "blocked model work remains in the unsettled Event page"
    Expect.equal blocked.unsettledEvents.Head.progress EventProgress.Blocked "bounded event detail stays consistent"

    let reminder = ReminderKey.tryCreate "daily" |> requireOk "reminder"

    let reminderOperation =
        { id =
            OperationId.derive [ "inspection-reminder" ]
            |> requireOk "reminder operation"
            |> OperationId.toText
          position = 20L
          threadId = ThreadId.toText thread
          eventId = EventId.toText event
          subjectId = Some "inspection-reminder-subject"
          parentAttemptId = Some attempt.id
          parentPosition = Some 0L
          kind = OperationKind.Capability
          payload =
            Some(Codec.encode (CapabilityCall.ScheduleReminder(reminder, ReminderDue.Relative 100L, content "later")))
          state = OperationState.Blocked
          problem = Some(Codec.encode "blocked")
          readyAt = 12L
          adapter = Some "reminder"
          fingerprint = Some(String.replicate 64 "a")
          replayPolicy = ReplayPolicy.Repeatable
          createsResultEvent = true
          reservesReminderSlot = true
          exclusionKey = None
          createdAt = 12L
          updatedAt = 12L }

    AgentStore.appendOperation store reminderOperation
    |> requireOk "append blocked reminder"

    let settledResultOperation =
        { reminderOperation with
            id =
                OperationId.derive [ "inspection-settled-result" ]
                |> requireOk "settled operation"
                |> OperationId.toText
            position = 21L
            subjectId = None
            parentPosition = Some 1L
            payload = Some(Codec.encode (CapabilityCall.Reply(content "done")))
            state = OperationState.Settled
            problem = None
            reservesReminderSlot = false }

    AgentStore.appendOperation store settledResultOperation
    |> requireOk "append settled result operation"

    let subagentContract =
        ToolContractKey.create
            (nonBlank "subagent")
            (ContentDigest.compute 1L [| 1uy |] |> requireOk "subagent contract digest")

    let subagentOperation =
        { reminderOperation with
            id =
                OperationId.derive [ "inspection-subagent" ]
                |> requireOk "subagent operation"
                |> OperationId.toText
            position = 22L
            subjectId = Some "inspection-subagent-terminal-event"
            parentPosition = Some 2L
            payload = Some(Codec.encode (CapabilityCall.Tool(ToolRequest.create subagentContract (content "start"))))
            adapter = Some "subagent"
            fingerprint = Some(String.replicate 64 "b")
            reservesReminderSlot = false }

    AgentStore.appendOperation store subagentOperation
    |> requireOk "append blocked subagent"

    let reserved = AgentInspection.read 8 store |> requireOk "reserved status"
    Expect.equal reserved.unsettledEventCount 1L "the result reservation is not yet an Event"
    Expect.equal reserved.workUsage.pendingEventSlots 3L "both capability results retain Event slots"
    Expect.equal reserved.workUsage.activeOperations 2L "both blocked capabilities remain active"
    Expect.equal reserved.workUsage.reminders 1L "only the blocked reminder retains a reminder slot"

    Expect.equal
        (reserved.latestEvent |> Option.map (_.event.id))
        (Some(EventId.toText event))
        "latest input remains visible"

let tests =
    testList
        "Galatea.Runtime.AgentInspectionTests"
        [ testList
              "unit"
              [ testCase
                    "inspection derives lifecycle views from operations and attempts"
                    ``inspection derives lifecycle views from operations and attempts`` ] ]
