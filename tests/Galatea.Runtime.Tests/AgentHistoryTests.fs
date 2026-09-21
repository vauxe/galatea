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

let private viewLimits: CurrentViewLimits = { maxGoals = 4; maxMemoryItems = 4 }

let private workLimits =
    AgentWorkLimits.tryCreate 16 16 4 |> requireOk "work limits"

let private exact value =
    ExactText.tryCreate limits.maxInlineUtf8Bytes value |> requireOk "text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "nonblank"

let private content value =
    AgentContent.tryCreate limits [ ContentPart.Text(exact value) ]
    |> requireOk "content"

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-history-test-" + Guid.NewGuid().ToString("N"))

let private createStore () =
    let store =
        AgentSession.create (directory ()) (exact "profile") (nonBlank "/workspace") (Instant 1L) limits
        |> requireOk "session"

    let state = AgentSession.read viewLimits store |> requireOk "state"
    store, state, AgentState.defaultThread state

let private source =
    EventSource.tryCreate "test" "history" None |> requireOk "source"

let private modelId event =
    OperationId.derive [ EventId.toText event; "model" ]
    |> requireOk "model id"
    |> OperationId.toText

let private settleModel store event =
    let _, attempt =
        AgentStore.startAttempt store (modelId event) AttemptKind.Execute "model" 3L 10L (Some [| 1uy |])
        |> requireOk "model attempt"

    AgentStore.completeAttempt
        store
        attempt.id
        4L
        (Codec.encode (CallOutcome.Returned RecordedOutput.NoContent))
        None
        None
        OperationCompletion.Settle
    |> requireOk "settle model"

    attempt

let private child parent event thread kind call identity position =
    { id =
        OperationId.derive [ identity ]
        |> requireOk "operation id"
        |> OperationId.toText
      position = position
      threadId = ThreadId.toText thread
      eventId = EventId.toText event
      subjectId = None
      parentAttemptId = Some parent
      parentPosition = Some position
      kind = kind
      payload = Some(Codec.encode call)
      state = OperationState.Open
      problem = None
      readyAt = 1L
      adapter = Some "test"
      fingerprint = Some(String.replicate 64 "a")
      replayPolicy = ReplayPolicy.Repeatable
      createsResultEvent = false
      reservesReminderSlot = false
      exclusionKey = None
      createdAt = position
      updatedAt = position }

let ``history is projected from events operations and terminal attempts`` () =
    let store, state, thread = createStore ()
    use store = store
    let event = EventId.derive [ "history-event" ] |> requireOk "event"

    AgentInbox.admit
        limits
        workLimits
        store
        event
        thread
        source
        EventKind.Input
        (content "input" |> AgentContent.content)
        2L
    |> requireOk "admit"
    |> ignore

    let modelAttempt = settleModel store event
    let replyPosition = AgentStore.nextPosition store |> requireOk "reply position"

    let reply =
        child
            modelAttempt.id
            event
            thread
            OperationKind.Capability
            (CapabilityCall.Reply(content "answer"))
            "history-reply"
            replyPosition

    AgentStore.appendOperation store reply |> requireOk "reply"
    let toolPosition = AgentStore.nextPosition store |> requireOk "tool position"

    let contract =
        ToolContractKey.create (nonBlank "lookup") (ContentDigest.compute 1L [| 1uy |] |> requireOk "contract digest")

    let tool =
        child
            modelAttempt.id
            event
            thread
            OperationKind.Capability
            (CapabilityCall.Tool(ToolRequest.create contract (content "query")))
            "history-tool"
            toolPosition

    AgentStore.appendOperation store tool |> requireOk "tool"

    let _, toolAttempt =
        AgentStore.startAttempt store tool.id AttemptKind.Execute "test" 20L 30L None
        |> requireOk "tool attempt"

    let resultBytes = Codec.encode (content "result")

    let resultRef =
        AgentContentStore.publish 4096L 21L store "application/vnd.galatea.agent-content+json" resultBytes
        |> requireOk "result content"

    AgentStore.completeAttempt
        store
        toolAttempt.id
        22L
        (Codec.encode (CallOutcome.Returned(RecordedOutput.Content(ExactContentRef.digest resultRef))))
        None
        None
        OperationCompletion.Settle
    |> requireOk "tool completion"

    let page =
        AgentHistory.read limits 8 (AgentState.agent state) thread store
        |> requireOk "history"

    Expect.sequenceEqual
        (page.items |> List.map HistoryCandidate.kind)
        [ HistoryCandidateKind.Event EventKind.Input
          HistoryCandidateKind.Result
          HistoryCandidateKind.Reply
          HistoryCandidateKind.Operation
          HistoryCandidateKind.Result ]
        "one ordered projection covers semantic causes, intents, and physical outcomes"

    Expect.equal page.omitted 0L "the complete bounded page reports no hidden fact"

    let last = page.items |> List.last

    Expect.equal
        (HistoryCandidate.detail last)
        (HistoryDetail.Available(content "result"))
        "result content resolves by digest"

    let through = AgentStore.recallSnapshot store |> requireOk "ceiling" |> _.history

    let first =
        AgentHistory.readRange limits 2 (AgentState.agent state) thread 0L through store
        |> requireOk "range"

    Expect.equal first.items.Length 2 "range pagination uses the shared causal position"
    Expect.isTrue first.hasMore "the ceiling remains stable across pages"

let ``missing result bytes change resolution but not the stored invocation outcome`` () =
    let store, state, thread = createStore ()
    use store = store
    let event = EventId.derive [ "missing-result-event" ] |> requireOk "event"

    AgentInbox.admit limits workLimits store event thread source EventKind.Input [] 2L
    |> requireOk "admit"
    |> ignore

    let modelAttempt = settleModel store event

    let operationPosition =
        AgentStore.nextPosition store |> requireOk "operation position"

    let operation =
        child
            modelAttempt.id
            event
            thread
            OperationKind.Capability
            (CapabilityCall.Reply(content "reply"))
            "missing-result-operation"
            operationPosition

    AgentStore.appendOperation store operation |> requireOk "operation"

    let _, attempt =
        AgentStore.startAttempt store operation.id AttemptKind.Execute "test" 20L 30L None
        |> requireOk "attempt"

    let bytes = Codec.encode (content "temporary")

    let reference =
        AgentContentStore.publish 4096L 21L store "application/vnd.galatea.agent-content+json" bytes
        |> requireOk "content"

    let recorded = RecordedOutput.Content(ExactContentRef.digest reference)

    AgentStore.completeAttempt
        store
        attempt.id
        22L
        (Codec.encode (CallOutcome.Returned recorded))
        None
        None
        OperationCompletion.Settle
    |> requireOk "complete"

    File.Delete(AgentContentStore.absolutePath store (ExactContentRef.digest reference))

    let page =
        AgentHistory.read limits 16 (AgentState.agent state) thread store
        |> requireOk "history"

    let result = page.items |> List.last
    Expect.equal (HistoryCandidate.detail result) HistoryDetail.Unavailable "lookup reports current availability"

    let stored = AgentStore.readAttempt store attempt.id |> requireOk "stored attempt"

    Expect.equal
        (stored.outcome
         |> Option.map (Codec.decode<CallOutcome<RecordedOutput>> >> requireOk "outcome"))
        (Some(CallOutcome.Returned recorded))
        "external deletion cannot rewrite what the invocation returned"

let ``parallel results follow completion commits rather than attempt starts`` () =
    let store, state, thread = createStore ()
    use store = store
    let event = EventId.derive [ "parallel-results" ] |> requireOk "event"

    AgentInbox.admit limits workLimits store event thread source EventKind.Input [] 2L
    |> requireOk "admit"
    |> ignore

    let parent = settleModel store event

    let start name =
        let position = AgentStore.nextPosition store |> requireOk "position"

        let operation =
            child parent.id event thread OperationKind.Capability (CapabilityCall.Reply(content name)) name position

        AgentStore.appendOperation store operation |> requireOk "operation"

        AgentStore.startAttempt store operation.id AttemptKind.Execute "test" 20L 40L None
        |> requireOk "start"
        |> snd

    let first = start "first"
    let second = start "second"

    // Equal timestamps cannot establish completion order; the commits must do so.
    for attempt in [ second; first ] do
        AgentStore.completeAttempt
            store
            attempt.id
            30L
            (Codec.encode (CallOutcome.Returned RecordedOutput.NoContent))
            None
            None
            OperationCompletion.Settle
        |> requireOk "complete"

    let history =
        AgentHistory.read limits 16 (AgentState.agent state) thread store
        |> requireOk "history"

    let identity (attempt: AttemptRow) =
        AttemptId.tryParse attempt.id |> requireOk "attempt id" |> HistoryId.ofAttempt

    Expect.sequenceEqual
        (history.items
         |> List.rev
         |> List.take 2
         |> List.rev
         |> List.map HistoryCandidate.id)
        [ identity second; identity first ]
        "results follow the order of their completion commits"

let tests =
    testList
        "Galatea.Runtime.AgentHistoryTests"
        [ testList
              "unit"
              [ testCase
                    "history is projected from events operations and terminal attempts"
                    ``history is projected from events operations and terminal attempts``
                testCase
                    "missing result bytes change resolution but not the stored invocation outcome"
                    ``missing result bytes change resolution but not the stored invocation outcome``
                testCase
                    "parallel results follow completion commits rather than attempt starts"
                    ``parallel results follow completion commits rather than attempt starts`` ] ]
