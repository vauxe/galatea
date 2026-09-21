module Galatea.Runtime.AgentRecallTests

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
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 512L }

let private viewLimits: CurrentViewLimits = { maxGoals = 4; maxMemoryItems = 4 }

let private workLimits =
    AgentWorkLimits.tryCreate 16 16 4 |> requireOk "work limits"

let private recallLimits =
    { maximumPageSize = 16
      maximumScannedItems = 128 }

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value |> requireOk "text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "nonblank"

let private content value =
    AgentContent.tryCreate contentLimits [ ContentPart.Text(exact value) ]
    |> requireOk "content"

let private emptyFilter =
    { scope = None
      text = None
      source = None
      kind = None
      identity = None
      fromInclusive = None
      untilInclusive = None }

let private createFixture () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-recall-test-" + Guid.NewGuid().ToString("N"))

    let store =
        AgentSession.create directory (exact "profile") (nonBlank "/workspace") (Instant 1L) contentLimits
        |> requireOk "session"

    let state = AgentSession.read viewLimits store |> requireOk "state"
    let agent = AgentState.agent state
    let thread = AgentState.defaultThread state
    let source = EventSource.tryCreate "test" "recall" None |> requireOk "source"
    let event = EventId.derive [ "recall-event" ] |> requireOk "event"

    AgentInbox.admit
        contentLimits
        workLimits
        store
        event
        thread
        source
        EventKind.Input
        (content "historical alpha" |> AgentContent.content)
        10L
    |> requireOk "event"
    |> ignore

    let evidence =
        Evidence.tryCreate 1 [ EvidenceRef.Event event ] |> requireOk "evidence"

    let memory =
        Memory.create
            (MemoryItemId.derive [ "recall-memory" ] |> requireOk "memory id")
            (MemoryBody.create (content "remember beta") evidence MemoryKind.Note)
            MemoryPin.Pinned

    let views =
        CurrentViews.tryCreate viewLimits (state |> AgentState.views |> CurrentViews.profile) [] [ memory ]
        |> requireOk "views"

    let row = AgentStore.readState store |> requireOk "state row"

    AgentStore.updateState store row.revision (Codec.encode (AgentState.withViews views state)) 11L
    |> requireOk "state update"

    let retained =
        AgentContentStore.publish 4096L 12L store "text/plain" (Utf8.encode "content gamma")
        |> requireOk "content"

    store, agent, thread, source, retained

let ``recall searches history memory and retained content through one contract`` () =
    let store, agent, thread, _, retained = createFixture ()
    use store = store

    let page =
        AgentRecall.search
            contentLimits
            viewLimits
            recallLimits
            agent
            thread
            { filter = emptyFilter
              continuation = None
              pageSize = 16 }
            store
        |> requireOk "recall"

    Expect.sequenceEqual
        (page.items |> List.map _.scope)
        [ AgentRecallScope.History; AgentRecallScope.Memory; AgentRecallScope.Content ]
        "the three projections share one deterministic search order"

    let contentItem = page.items |> List.last

    Expect.equal
        contentItem.exactness
        AgentRecallExactness.Reference
        "large retained bytes are returned by exact reference"

    Expect.equal contentItem.contentReference (Some retained) "content metadata preserves its digest identity"

    let filtered =
        AgentRecall.search
            contentLimits
            viewLimits
            recallLimits
            agent
            thread
            { filter =
                { emptyFilter with
                    scope = Some AgentRecallScope.Memory
                    text = Some "BETA" }
              continuation = None
              pageSize = 4 }
            store
        |> requireOk "filtered recall"

    Expect.equal filtered.items.Length 1 "text matching is case-insensitive and scope-aware"
    Expect.equal filtered.items.Head.kind "note" "memory meaning is preserved"

let ``recall continuation binds the filter and original causal ceiling`` () =
    let store, agent, thread, source, _ = createFixture ()
    use store = store

    let request =
        { filter = emptyFilter
          continuation = None
          pageSize = 1 }

    let first =
        AgentRecall.search contentLimits viewLimits recallLimits agent thread request store
        |> requireOk "first page"

    let continuation =
        first.continuation
        |> Option.defaultWith (fun () -> failtest "continuation is missing")

    let later = EventId.derive [ "later-recall-event" ] |> requireOk "later event"

    AgentInbox.admit contentLimits workLimits store later thread source EventKind.Input [] 20L
    |> requireOk "later event"
    |> ignore

    let rec collect token items =
        let page =
            AgentRecall.search
                contentLimits
                viewLimits
                recallLimits
                agent
                thread
                { request with
                    continuation = Some token }
                store
            |> requireOk "next page"

        let accumulated = items @ page.items

        match page.continuation with
        | Some next -> collect next accumulated
        | None -> accumulated

    let remaining = collect continuation []

    Expect.isFalse
        (remaining
         |> List.exists (fun item -> item.identity.Contains(EventId.toText later, StringComparison.Ordinal)))
        "new facts enter a later search instead of changing this page sequence"

    Expect.equal
        (AgentRecall.search
            contentLimits
            viewLimits
            recallLimits
            agent
            thread
            { filter = { emptyFilter with kind = Some "input" }
              continuation = Some continuation
              pageSize = 1 }
            store)
        (Error AgentRecallFailure.InvalidContinuation)
        "a continuation cannot be replayed under another filter"

let ``completing an attempt between pages does not change the original search`` () =
    let store, agent, thread, source, _ = createFixture ()
    use store = store
    let event = EventId.derive [ "recall-event" ] |> requireOk "event"

    let operationId =
        OperationId.derive [ EventId.toText event; "model" ]
        |> requireOk "operation"
        |> OperationId.toText

    let _, attempt =
        AgentStore.startAttempt store operationId AttemptKind.Execute "model" 20L 40L (Some [| 1uy |])
        |> requireOk "start attempt"

    let later = EventId.derive [ "input-during-attempt" ] |> requireOk "later event"

    AgentInbox.admit contentLimits workLimits store later thread source EventKind.Input [] 21L
    |> requireOk "later input"
    |> ignore

    let request =
        { filter =
            { emptyFilter with
                scope = Some AgentRecallScope.History }
          continuation = None
          pageSize = 1 }

    let search request =
        AgentRecall.search contentLimits viewLimits recallLimits agent thread request store
        |> requireOk "search"

    let first = search request
    Expect.isSome first.continuation "the later input remains on the next page"

    let nextRequest =
        { request with
            continuation = first.continuation }

    let before = search nextRequest
    let ceiling = AgentStore.recallSnapshot store |> requireOk "snapshot" |> _.history

    AgentStore.completeAttempt
        store
        attempt.id
        22L
        (Codec.encode (CallOutcome.Returned RecordedOutput.NoContent))
        None
        None
        OperationCompletion.Settle
    |> requireOk "complete attempt"

    Expect.equal (search nextRequest) before "a completion cannot enter an existing page sequence"

    let original =
        AgentHistory.readRange contentLimits 16 agent thread 0L ceiling store
        |> requireOk "original history"

    Expect.equal original.items.Length 2 "replaying the original ceiling still returns only its two inputs"

    let fresh = search { request with pageSize = 16 }
    Expect.equal fresh.items.Length 3 "a new search includes the completed attempt"
    Expect.equal (fresh.items |> List.last |> _.kind) "result" "the result follows the input received during execution"

let tests =
    testList
        "Galatea.Runtime.AgentRecallTests"
        [ testList
              "unit"
              [ testCase
                    "recall searches history memory and retained content through one contract"
                    ``recall searches history memory and retained content through one contract``
                testCase
                    "recall continuation binds the filter and original causal ceiling"
                    ``recall continuation binds the filter and original causal ceiling``
                testCase
                    "completing an attempt between pages does not change the original search"
                    ``completing an attempt between pages does not change the original search`` ] ]
