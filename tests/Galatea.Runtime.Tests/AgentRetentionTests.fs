module Galatea.Runtime.AgentRetentionTests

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

let private workLimits =
    AgentWorkLimits.tryCreate 16 16 4 |> requireOk "work limits"

let private limits budget =
    { maximumHistoryBytes = budget
      maximumRowsPerPass = 64
      maximumScannedRows = 1024
      maximumContentObjectsPerPass = 64
      maximumOrphanFilesPerPass = 64 }

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private agentContent parts =
    AgentContent.tryCreate contentLimits parts |> requireOk "agent content"

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-retention-test-" + Guid.NewGuid().ToString("N"))

let private createStore () =
    let store =
        AgentSession.create (directory ()) (exact "seed") (nonBlank "/workspace") (Instant 1L) contentLimits
        |> requireOk "create session"

    let state = AgentSession.read viewLimits store |> requireOk "read state"
    store, state, AgentState.defaultThread state

let private source =
    EventSource.tryCreate "test" "retention" None |> requireOk "source"

let private admit store thread identity text =
    let id = EventId.derive [ identity ] |> requireOk "event id"

    AgentInbox.admit
        contentLimits
        workLimits
        store
        id
        thread
        source
        EventKind.Input
        [ ContentPart.Text(exact text) ]
        10L
    |> requireOk "admit event"
    |> ignore

    id

let private modelOperation id =
    OperationId.derive [ EventId.toText id; "model" ] |> requireOk "model id"

let private settleModel store event =
    let operation = modelOperation event |> OperationId.toText

    let _, attempt =
        AgentStore.startAttempt store operation AttemptKind.Execute "model" 11L 20L (Some [| 1uy |])
        |> requireOk "start model"

    let outcome = CallOutcome.Returned RecordedOutput.NoContent |> Codec.encode

    AgentStore.completeAttempt store attempt.id 12L outcome None None OperationCompletion.Settle
    |> requireOk "settle model"

let ``history detail remains available without an explicit budget`` () =
    let store, _, thread = createStore ()
    use store = store
    let event = admit store thread "unbounded" "keep exact input"
    settleModel store event

    let report = AgentRetention.compact (limits None) [] store |> requireOk "compact"
    Expect.equal report.eventsRetired 0 "retirement is opt-in"

    Expect.isTrue
        (AgentStore.readEvent store (EventId.toText event)
         |> requireOk "event"
         |> _.payload.IsSome)
        "exact event detail remains readable"

let ``settled detail retires without weakening admission identity`` () =
    let store, state, thread = createStore ()
    use store = store
    let event = admit store thread "settled" "same input"
    settleModel store event

    let report =
        AgentRetention.compact (limits (Some 0L)) [] store |> requireOk "compact"

    Expect.equal report.eventsRetired 1 "the settled event can release payload bytes"

    let compacted =
        AgentStore.readEvent store (EventId.toText event) |> requireOk "compacted event"

    Expect.isNone compacted.payload "retired bytes are absent"

    let _, created =
        AgentInbox.admitWithDisposition
            contentLimits
            workLimits
            store
            event
            thread
            source
            EventKind.Input
            [ ContentPart.Text(exact "same input") ]
            30L
        |> requireOk "repeat event"

    Expect.isFalse created "the retained digest still proves an exact retry"

    let history =
        AgentHistory.read contentLimits 8 (AgentState.agent state) thread store
        |> requireOk "history"

    let eventDetail =
        history.items
        |> List.find (fun item ->
            match HistoryCandidate.kind item with
            | HistoryCandidateKind.Event _ -> true
            | _ -> false)
        |> HistoryCandidate.detail

    Expect.equal eventDetail HistoryDetail.Unavailable "history reports missing detail without inventing content"

let ``unfinished work protects its event and operation ancestry`` () =
    let store, _, thread = createStore ()
    use store = store
    let event = admit store thread "active" "active input"

    let report =
        AgentRetention.compact (limits (Some 0L)) [] store |> requireOk "compact active"

    Expect.equal report.eventsRetired 0 "the input for open model work is protected"
    Expect.isFalse report.historyBudgetSatisfied "a protected payload can keep the requested budget unsatisfied"

    Expect.isTrue
        (AgentStore.readEvent store (EventId.toText event)
         |> requireOk "active event"
         |> _.payload.IsSome)
        "recovery can still reconstruct the pending input"

let ``one pass stops retiring detail when the byte budget is met`` () =
    let store, _, thread = createStore ()
    use store = store
    let first = admit store thread "budget-first" "same-size"
    let second = admit store thread "budget-second" "same-size"
    settleModel store first
    settleModel store second

    let retainedBytes =
        AgentStore.readEvent store (EventId.toText first)
        |> requireOk "first event"
        |> _.payload
        |> Option.defaultWith (fun () -> failtest "first event payload is unavailable")
        |> _.LongLength

    let report =
        AgentRetention.compact (limits (Some retainedBytes)) [] store
        |> requireOk "compact to budget"

    Expect.equal report.eventsRetired 1 "retention removes only the bytes required by this pass"
    Expect.isTrue report.historyBudgetSatisfied "the exact byte budget is met"

    Expect.isTrue
        (AgentStore.readEvent store (EventId.toText second)
         |> requireOk "second event"
         |> _.payload.IsSome)
        "newer detail remains available once no more bytes are required"

let ``content collection follows durable references across the six facts`` () =
    let store, state, _ = createStore ()
    use store = store
    let retainedBytes = [| 1uy; 2uy; 3uy |]
    let orphanedBytes = [| 4uy; 5uy; 6uy |]

    let retained =
        AgentContentStore.publish 1024L 10L store "application/octet-stream" retainedBytes
        |> requireOk "retained object"

    let orphaned =
        AgentContentStore.publish 1024L 11L store "application/octet-stream" orphanedBytes
        |> requireOk "orphaned object"

    let views =
        CurrentViews.tryCreate viewLimits (Profile.create (agentContent [ ContentPart.Reference retained ])) [] []
        |> requireOk "views"

    let row = AgentStore.readState store |> requireOk "state row"

    AgentStore.updateState store row.revision (Codec.encode (AgentState.withViews views state)) 12L
    |> requireOk "update state"

    let report = AgentRetention.compact (limits None) [] store |> requireOk "collect"
    Expect.equal report.contentObjectsCollected 1 "one unreachable catalog object is removed"

    Expect.equal
        (AgentContentStore.read 1024L store retained |> requireOk "retained bytes")
        retainedBytes
        "current semantic state protects referenced bytes"

    Expect.isError (AgentContentStore.read 1024L store orphaned) "unreachable bytes are no longer addressable"

let tests =
    testList
        "Galatea.Runtime.AgentRetentionTests"
        [ testList
              "unit"
              [ testCase
                    "history detail remains available without an explicit budget"
                    ``history detail remains available without an explicit budget``
                testCase
                    "settled detail retires without weakening admission identity"
                    ``settled detail retires without weakening admission identity``
                testCase
                    "unfinished work protects its event and operation ancestry"
                    ``unfinished work protects its event and operation ancestry``
                testCase
                    "one pass stops retiring detail when the byte budget is met"
                    ``one pass stops retiring detail when the byte budget is met``
                testCase
                    "content collection follows durable references across the six facts"
                    ``content collection follows durable references across the six facts`` ] ]
