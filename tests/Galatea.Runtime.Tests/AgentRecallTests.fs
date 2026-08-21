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
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private viewLimits: CurrentViewLimits = { maxGoals = 8; maxMemoryItems = 8 }

let private content value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "text"
    |> AgentContent.Text
    |> List.singleton
    |> StateContent.tryCreate contentLimits
    |> requireOk "content"

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-recall-test-" + Guid.NewGuid().ToString("N"))

let private createStore state thread =
    let row: ThreadRow =
        { id = thread |> ThreadContext.id |> ThreadId.toText
          revision = 0L
          payload = Codec.encode thread }

    AgentStore.createWithThreads (directory ()) (Codec.encode state) [ row ] 1L
    |> requireOk "store"

let ``recall pages history memory and retained content in canonical order`` () =
    let agent = AgentId.derive [ "recall-agent" ] |> requireOk "agent"
    let thread = ThreadId.derive [ "recall-thread" ] |> requireOk "thread"
    let eventId = EventId.derive [ "recall-event" ] |> requireOk "event"

    let historyId = HistoryId.ofEvent eventId

    let memoryId = MemoryItemId.derive [ "recall-memory" ] |> requireOk "memory"

    let evidence =
        Evidence.tryCreate 4 [ EvidenceRef.History historyId ] |> requireOk "evidence"

    let memory =
        Memory.create memoryId (MemoryBody.create (content "memory alpha") evidence MemoryKind.Note) MemoryPin.Pinned

    let views =
        CurrentViews.tryCreate viewLimits (Profile.create (content "profile")) [] [ memory ]
        |> requireOk "views"

    let context =
        ThreadContext.tryCreate
            thread
            0L
            (ExactText.tryCreate 4096L "/workspace"
             |> requireOk "working directory"
             |> NonBlankText.tryCreate
             |> requireOk "working directory")
        |> requireOk "thread"

    let state = AgentState.create agent thread views

    use store = createStore state context

    let source = EventSource.tryCreate "test" "input" None |> requireOk "source"

    let event =
        AgentEvent.tryAdmit
            contentLimits
            eventId
            thread
            source
            EventKind.Input
            (content "history alpha" |> StateContent.content)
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

    AgentContentStore.publish contentLimits.maxReferencedBytes 11L store "application/octet-stream" [| 0uy; 255uy |]
    |> requireOk "content object"
    |> ignore

    let limits: AgentRecallLimits =
        { maximumPageSize = 4
          maximumScannedItems = 64 }

    let filter: AgentRecallFilter =
        { scope = None
          text = None
          source = None
          kind = None
          identity = None
          fromInclusive = None
          untilInclusive = None }

    let search continuation =
        AgentRecall.search
            contentLimits
            viewLimits
            limits
            agent
            thread
            { filter = filter
              continuation = continuation
              pageSize = 1 }
            store
        |> requireOk "recall"

    let historyPage = search None
    Expect.sequenceEqual (historyPage.items |> List.map _.scope) [ AgentRecallScope.History ] "history is first"
    let memoryPage = search historyPage.continuation
    Expect.sequenceEqual (memoryPage.items |> List.map _.scope) [ AgentRecallScope.Memory ] "memory is second"
    let contentPage = search memoryPage.continuation
    Expect.sequenceEqual (contentPage.items |> List.map _.scope) [ AgentRecallScope.Content ] "content is third"
    Expect.isNone contentPage.continuation "the final page closes the snapshot"

    let changed = { filter with text = Some "different" }

    match
        AgentRecall.search
            contentLimits
            viewLimits
            limits
            agent
            thread
            { filter = changed
              continuation = historyPage.continuation
              pageSize = 1 }
            store
    with
    | Error AgentRecallFailure.InvalidContinuation -> ()
    | result -> failtestf "changed filters reused a continuation: %A" result

let ``recall snapshot excludes history published after its first page`` () =
    let agent = AgentId.derive [ "recall-snapshot-agent" ] |> requireOk "agent"
    let thread = ThreadId.derive [ "recall-snapshot-thread" ] |> requireOk "thread"

    let context =
        ThreadContext.tryCreate
            thread
            0L
            (ExactText.tryCreate 4096L "/workspace"
             |> requireOk "working directory"
             |> NonBlankText.tryCreate
             |> requireOk "working directory")
        |> requireOk "thread"

    let views =
        CurrentViews.tryCreate viewLimits (Profile.create (content "profile")) [] []
        |> requireOk "views"

    let state = AgentState.create agent thread views

    use store = createStore state context

    let source = EventSource.tryCreate "test" "input" None |> requireOk "source"

    let firstPosition =
        AgentStore.reservePositions 4L store |> requireOk "reserve positions"

    let append state label offset =
        let id = EventId.derive [ "recall-snapshot"; label ] |> requireOk (label + " id")

        let event =
            AgentEvent.tryAdmit contentLimits id thread source EventKind.Input (content label |> StateContent.content)
            |> requireOk (label + " event")

        AgentStore.appendEvent
            store
            { id = EventId.toText id
              position = firstPosition + offset
              historyPosition = None
              threadId = ThreadId.toText thread
              kind = EventKind.Input
              source = Codec.encode source
              payloadDigest = PayloadDigest.compute (Codec.encode event)
              payload = Codec.encode event
              detailAvailable = true
              state = state
              createdAt = 10L + offset }
        |> requireOk (label + " append")

        id

    let first = append EventState.Settled "first" 0L
    let hidden = append EventState.Ready "hidden" 1L
    let fourth = append EventState.Settled "fourth" 3L

    let filter: AgentRecallFilter =
        { scope = Some AgentRecallScope.History
          text = None
          source = None
          kind = None
          identity = None
          fromInclusive = None
          untilInclusive = None }

    let search continuation =
        AgentRecall.search
            contentLimits
            viewLimits
            { maximumPageSize = 4
              maximumScannedItems = 64 }
            agent
            thread
            { filter = filter
              continuation = continuation
              pageSize = 1 }
            store
        |> requireOk "recall"

    let firstPage = search None

    Expect.sequenceEqual
        (firstPage.items |> List.map _.identity)
        [ first |> HistoryId.ofEvent |> HistoryId.toText ]
        "the first committed fact starts the snapshot"

    append EventState.Settled "inserted" 2L |> ignore
    let historyPosition = AgentStore.nextPosition store |> requireOk "history position"

    AgentStore.writeTransaction store (fun connection transaction ->
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "UPDATE events SET state = 'settled', history_position = @history_position WHERE id = @id;"

        command.Parameters.AddWithValue("@history_position", historyPosition) |> ignore
        command.Parameters.AddWithValue("@id", EventId.toText hidden) |> ignore
        command.ExecuteNonQuery() |> ignore
        Ok())
    |> requireOk "settle hidden event"

    let secondPage = search firstPage.continuation

    Expect.sequenceEqual
        (secondPage.items |> List.map _.identity)
        [ fourth |> HistoryId.ofEvent |> HistoryId.toText ]
        "later insertion and settlement cannot enter an existing page sequence"

let ``recall snapshot excludes content inserted after row reuse`` () =
    let agent = AgentId.derive [ "recall-content-agent" ] |> requireOk "agent"
    let thread = ThreadId.derive [ "recall-content-thread" ] |> requireOk "thread"

    let context =
        ThreadContext.tryCreate
            thread
            0L
            (ExactText.tryCreate 4096L "/workspace"
             |> requireOk "working directory"
             |> NonBlankText.tryCreate
             |> requireOk "working directory")
        |> requireOk "thread"

    let views =
        CurrentViews.tryCreate viewLimits (Profile.create (content "profile")) [] []
        |> requireOk "views"

    let state = AgentState.create agent thread views

    use store = createStore state context

    AgentContentStore.publish contentLimits.maxReferencedBytes 1L store "application/octet-stream" [| 1uy |]
    |> requireOk "first content"
    |> ignore

    let removed =
        AgentContentStore.publish contentLimits.maxReferencedBytes 2L store "application/octet-stream" [| 2uy |]
        |> requireOk "second content"

    let filter: AgentRecallFilter =
        { scope = Some AgentRecallScope.Content
          text = None
          source = None
          kind = None
          identity = None
          fromInclusive = None
          untilInclusive = None }

    let search continuation =
        AgentRecall.search
            contentLimits
            viewLimits
            { maximumPageSize = 4
              maximumScannedItems = 64 }
            agent
            thread
            { filter = filter
              continuation = continuation
              pageSize = 1 }
            store
        |> requireOk "recall"

    let firstPage = search None

    AgentStore.writeTransaction store (fun connection transaction ->
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "DELETE FROM content_objects WHERE digest = @digest;"

        command.Parameters.AddWithValue("@digest", removed |> ExactContentRef.digest |> ContentDigest.toText)
        |> ignore

        command.ExecuteNonQuery() |> ignore
        Ok())
    |> requireOk "remove second content"

    AgentContentStore.publish contentLimits.maxReferencedBytes 3L store "application/octet-stream" [| 3uy |]
    |> requireOk "later content"
    |> ignore

    Expect.isEmpty
        (search firstPage.continuation).items
        "a reused SQLite row slot cannot add content to an existing snapshot"

let tests =
    testList
        "Galatea.Runtime.AgentRecallTests"
        [ testList
              "unit"
              [ testCase
                    "recall pages history memory and retained content in canonical order"
                    ``recall pages history memory and retained content in canonical order``
                testCase
                    "recall snapshot excludes history published after its first page"
                    ``recall snapshot excludes history published after its first page``
                testCase
                    "recall snapshot excludes content inserted after row reuse"
                    ``recall snapshot excludes content inserted after row reuse`` ] ]
