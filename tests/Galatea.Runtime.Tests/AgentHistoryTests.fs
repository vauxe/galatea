module Galatea.Runtime.AgentHistoryTests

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

let private content value =
    ExactText.tryCreate limits.maxInlineUtf8Bytes value
    |> requireOk "text"
    |> AgentContent.Text
    |> List.singleton
    |> StateContent.tryCreate limits
    |> requireOk "content"

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-agent-history-test-" + Guid.NewGuid().ToString("N"))

let ``history is derived from recent facts in one position order`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"

    let agent = AgentId.derive [ "history-agent" ] |> requireOk "agent"
    let thread = ThreadId.derive [ "history-thread" ] |> requireOk "thread"
    let eventId = EventId.derive [ "history-event" ] |> requireOk "event"
    let source = EventSource.tryCreate "test" "input" None |> requireOk "source"

    let event =
        AgentEvent.tryAdmit limits eventId thread source EventKind.Input (content "input" |> StateContent.content)
        |> requireOk "event"

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText thread
          kind = EventKind.Input
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode event)
          payload = Codec.encode event
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 10L }
    |> requireOk "append event"

    let model: OperationRow =
        { id = "model-1"
          position = 2L
          threadId = ThreadId.toText thread
          eventId = EventId.toText eventId
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload = [||]
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 11L
          updatedAt = 11L }

    AgentStore.appendOperation store model |> requireOk "append model"

    let replyId = OperationId.derive [ "history-reply" ] |> requireOk "reply id"

    AgentStore.appendOperation
        store
        { id = OperationId.toText replyId
          position = 3L
          threadId = ThreadId.toText thread
          eventId = EventId.toText eventId
          subjectId = None
          parentId = Some model.id
          parentPosition = Some 0L
          kind = OperationKind.Reply
          payload = Codec.encode (Effect.Reply(content "answer"))
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 11L
          updatedAt = 11L }
    |> requireOk "append reply"

    let toolId = OperationId.derive [ "history-tool" ] |> requireOk "tool id"

    let tool =
        { id = OperationId.toText toolId
          position = 4L
          threadId = ThreadId.toText thread
          eventId = EventId.toText eventId
          subjectId = None
          parentId = Some model.id
          parentPosition = Some 1L
          kind = OperationKind.CallTool
          payload =
            Codec.encode (
                Effect.CallTool(
                    ToolRequest.create
                        (ToolContractKey.create
                            (ExactText.tryCreate 64L "lookup"
                             |> requireOk "tool name"
                             |> NonBlankText.tryCreate
                             |> requireOk "nonblank tool name")
                            (ContentDigest.compute 1L [| 1uy |] |> requireOk "digest"))
                        (content "query")
                )
            )
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 12L
          updatedAt = 12L }

    AgentStore.appendOperation store tool |> requireOk "append tool"

    AgentStore.startAttempt
        store
        { operationId = tool.id
          number = 1L
          adapter = "test-tool"
          policy = AttemptPolicy.Repeatable
          state = AttemptState.Running
          startedAt = 13L
          completedAt = None }
    |> requireOk "start tool"

    AgentStore.recordObservation
        store
        14L
        { id =
            EventId.derive [ "history-observation" ]
            |> requireOk "observation id"
            |> EventId.toText
          position = 5L
          operationId = tool.id
          attemptNumber = Some 1L
          outcome = ObservationOutcome.Returned
          payload = Codec.encode (Some(content "result"))
          detailAvailable = true
          createsEvent = false
          recordedAt = 14L }
        []
        None
    |> requireOk "record result"

    let page = AgentHistory.read limits 3 agent thread store |> requireOk "history page"

    let history = page.items

    Expect.sequenceEqual
        (history |> List.map (HistoryCandidate.position >> HistoryPosition.toInt64))
        [ 3L; 4L; 5L ]
        "the latest bounded window retains durable order"

    Expect.sequenceEqual
        (history |> List.map HistoryCandidate.kind)
        [ HistoryCandidateKind.Reply
          HistoryCandidateKind.Operation
          HistoryCandidateKind.Observation ]
        "row meaning is derived without a history projection table"

    Expect.equal page.omitted 1L "the bounded page exposes the older fact"

    let through =
        AgentStore.recallSnapshot store |> requireOk "history ceiling" |> _.history

    let firstRange =
        AgentHistory.readRange limits 1 agent thread 1L through store
        |> requireOk "first history range"

    Expect.sequenceEqual
        (firstRange.items
         |> List.map (HistoryCandidate.position >> HistoryPosition.toInt64))
        [ 3L ]
        "range recall starts strictly after its cursor"

    Expect.equal firstRange.nextPosition 3L "the cursor advances to the scanned fact"
    Expect.isTrue firstRange.hasMore "the bounded range reports remaining retained facts"

    let secondRange =
        AgentHistory.readRange limits 8 agent thread firstRange.nextPosition through store
        |> requireOk "second history range"

    Expect.sequenceEqual
        (secondRange.items
         |> List.map (HistoryCandidate.position >> HistoryPosition.toInt64))
        [ 4L; 5L ]
        "the next page continues without duplicates"

    Expect.isFalse secondRange.hasMore "the high-water range closes exactly"

let ``an event without content is a valid history fact`` () =
    use store = AgentStore.create (directory ()) [| 0uy |] 1L |> requireOk "create"

    let agent = AgentId.derive [ "empty-event-agent" ] |> requireOk "agent"
    let thread = ThreadId.derive [ "empty-event-thread" ] |> requireOk "thread"
    let eventId = EventId.derive [ "empty-event" ] |> requireOk "event"
    let source = EventSource.tryCreate "test" "startup" None |> requireOk "source"

    let event =
        AgentEvent.tryAdmit limits eventId thread source EventKind.Startup []
        |> requireOk "event"

    AgentStore.appendEvent
        store
        { id = EventId.toText eventId
          position = 1L
          threadId = ThreadId.toText thread
          kind = EventKind.Startup
          source = Codec.encode source
          payloadDigest = PayloadDigest.compute (Codec.encode event)
          payload = Codec.encode event
          detailAvailable = true
          state = EventState.Settled
          historyPosition = None
          createdAt = 10L }
    |> requireOk "append event"

    let page = AgentHistory.read limits 1 agent thread store |> requireOk "history page"

    match page.items with
    | [ candidate ] ->
        Expect.equal (HistoryCandidate.detail candidate) HistoryDetail.Empty "empty event content remains empty"
    | candidates -> failtestf "unexpected history candidates: %A" candidates

let tests =
    testList
        "Galatea.Runtime.AgentHistoryTests"
        [ testList
              "unit"
              [ testCase
                    "history is derived from recent facts in one position order"
                    ``history is derived from recent facts in one position order``
                testCase
                    "an event without content is a valid history fact"
                    ``an event without content is a valid history fact`` ] ]
