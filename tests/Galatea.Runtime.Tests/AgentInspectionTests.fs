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
    Expect.equal before.pendingEvents.Head.progress EventProgress.Pending "bounded detail carries the derived view"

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
    Expect.equal blocked.pendingEvents.Head.progress EventProgress.Blocked "bounded event detail stays consistent"

    Expect.equal
        (blocked.latestEvent |> Option.map (_.event.id))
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
