module Galatea.Runtime.AgentRetentionTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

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
    AgentWorkLimits.tryCreate 16 32 8 |> requireOk "work limits"

let private retentionLimits =
    { retainedPositions = 1L
      maximumRowsPerPass = 64
      maximumScannedRows = 1024
      maximumContentObjectsPerPass = 64
      maximumOrphanFilesPerPass = 64 }

let private directory () =
    Path.Combine(Path.GetTempPath(), "galatea-retention-test-" + Guid.NewGuid().ToString("N"))

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    StateContent.tryCreate contentLimits [ AgentContent.Text(exact value) ]
    |> requireOk "state content"

let private createStore () =
    let store =
        AgentSession.create 8 (directory ()) (exact "seed") (nonBlank "/workspace") (Instant 1L) contentLimits
        |> requireOk "create agent"

    let state = AgentSession.read 8 viewLimits store |> requireOk "read agent"
    store, state, AgentState.defaultThread state

let private source =
    EventSource.tryCreate "test" "retention" None |> requireOk "event source"

let private admittedEvent identity thread value =
    let id = EventId.derive [ identity ] |> requireOk "event identity"

    AgentEvent.tryAdmit contentLimits id thread source EventKind.Input (content value |> StateContent.content)
    |> requireOk "agent event"

let private appendEvent position state store event =
    let payload = Codec.encode event

    AgentStore.appendEvent
        store
        { id = event |> AgentEvent.id |> EventId.toText
          position = position
          historyPosition = None
          threadId = event |> AgentEvent.thread |> ThreadId.toText
          kind = AgentEvent.kind event
          source = event |> AgentEvent.source |> Codec.encode
          payloadDigest = PayloadDigest.compute payload
          payload = payload
          detailAvailable = true
          state = state
          createdAt = position }
    |> requireOk "append event"

let private operation identity position event parent parentPosition kind state payload : OperationRow =
    { id =
        OperationId.derive [ identity ]
        |> requireOk "operation identity"
        |> OperationId.toText
      position = position
      threadId = event |> AgentEvent.thread |> ThreadId.toText
      eventId = event |> AgentEvent.id |> EventId.toText
      subjectId = None
      parentId = parent
      parentPosition = parentPosition
      kind = kind
      payload = payload
      detailAvailable = true
      state = state
      dueAt = None
      createdAt = position
      updatedAt = position }

let private execute store sql parameters =
    use connection =
        new SqliteConnection("Data Source=" + AgentStore.databasePath store)

    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "PRAGMA foreign_keys = ON; " + sql

    for name, value in parameters do
        command.Parameters.AddWithValue(name, value) |> ignore

    command.ExecuteNonQuery() |> ignore

let private appendObservation store (row: ObservationRow) =
    use connection =
        new SqliteConnection("Data Source=" + AgentStore.databasePath store)

    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "PRAGMA foreign_keys = ON; " + RowCodec.insertSql<ObservationRow> "observations"
    RowCodec.bind command row
    command.ExecuteNonQuery() |> ignore

let private readObservation store id =
    use connection =
        new SqliteConnection("Data Source=" + AgentStore.databasePath store)

    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- RowCodec.selectSql<ObservationRow> "observations" + " WHERE id = @id;"
    command.Parameters.AddWithValue("@id", id) |> ignore
    use reader = command.ExecuteReader()

    if not (reader.Read()) then
        failtest "observation is missing"

    RowCodec.read<ObservationRow> reader

let ``settled event detail retires without weakening admission identity`` () =
    let store, state, thread = createStore ()
    use store = store
    let event = admittedEvent "idempotent-event" thread "same content"
    appendEvent 1L EventState.Settled store event
    AgentStore.reservePositions 16L store |> requireOk "advance history" |> ignore

    let report = AgentRetention.compact retentionLimits [] store |> requireOk "compact"
    Expect.equal report.eventsRetired 1 "the old settled event is retired"

    let compacted =
        AgentStore.readEvent store (event |> AgentEvent.id |> EventId.toText)
        |> requireOk "read compact event"

    Expect.isFalse compacted.detailAvailable "detail availability is explicit"
    Expect.isEmpty compacted.payload "retired bytes are removed"
    Expect.equal (StoredPayload.eventSource compacted |> requireOk "retained source") source "source metadata remains"

    let _, created =
        AgentInbox.admitWithDisposition
            contentLimits
            workLimits
            store
            (AgentEvent.id event)
            thread
            source
            EventKind.Input
            (content "same content" |> StateContent.content)
            99L
        |> requireOk "repeat admission"

    Expect.isFalse created "the exact retry reopens the compact admission"

    Expect.isError
        (AgentInbox.admitWithDisposition
            contentLimits
            workLimits
            store
            (AgentEvent.id event)
            thread
            source
            EventKind.Input
            (content "changed content" |> StateContent.content)
            100L)
        "reusing the identity with different content remains a conflict"

    let history =
        AgentHistory.read contentLimits 8 (AgentState.agent state) thread store
        |> requireOk "history"

    match history.items |> List.exactlyOne |> HistoryCandidate.detail with
    | HistoryDetail.Unavailable -> ()
    | detail -> failtestf "expected unavailable detail, got %A" detail

let ``recovery evidence and explicit handles block retirement`` () =
    let store, state, thread = createStore ()
    use store = store
    let evidenceEvent = admittedEvent "evidence-event" thread "evidence"
    let workEvent = admittedEvent "work-event" thread "work"
    appendEvent 1L EventState.Settled store evidenceEvent
    appendEvent 2L EventState.Settled store workEvent

    let evidence =
        Evidence.tryCreate 1 [ EvidenceRef.Event(AgentEvent.id evidenceEvent) ]
        |> requireOk "evidence"

    let goal =
        Goal.create
            (GoalId.derive [ "retained-goal" ] |> requireOk "goal identity")
            (content "goal")
            (GoalStatus.Completed(nonBlank "done", evidence))

    let views =
        CurrentViews.tryCreate viewLimits (state |> AgentState.views |> CurrentViews.profile) [ goal ] []
        |> requireOk "views"

    let stateRow = AgentStore.readState store |> requireOk "state row"

    AgentStore.updateState store stateRow.revision (Codec.encode (AgentState.withViews views state)) 3L
    |> requireOk "retain evidence"

    let model =
        operation "protected-model" 3L workEvent None None OperationKind.Model OperationState.Settled [| 1uy |]

    AgentStore.appendOperation store model |> requireOk "model"

    let child =
        operation
            "open-child"
            4L
            workEvent
            (Some model.id)
            (Some 0L)
            OperationKind.CallTool
            OperationState.Ready
            (Codec.encode (Effect.Reply(content "child")))

    AgentStore.appendOperation store child |> requireOk "child"

    let handle =
        operation
            "long-lived-handle"
            5L
            workEvent
            (Some model.id)
            (Some 1L)
            OperationKind.CallTool
            OperationState.Settled
            (Codec.encode (Effect.Reply(content "handle")))

    AgentStore.appendOperation store handle |> requireOk "handle"
    AgentStore.reservePositions 16L store |> requireOk "advance history" |> ignore

    AgentRetention.compact retentionLimits [ handle.id ] store
    |> requireOk "compact protected work"
    |> ignore

    Expect.isTrue
        (AgentStore.readEvent store (evidenceEvent |> AgentEvent.id |> EventId.toText)
         |> requireOk "evidence event"
         |> _.detailAvailable)
        "current evidence keeps its event detail"

    Expect.isTrue
        (AgentStore.readOperation store model.id
         |> requireOk "model"
         |> _.detailAvailable)
        "a model context remains while one child can still run"

    Expect.isTrue
        (AgentStore.readOperation store handle.id
         |> requireOk "handle"
         |> _.detailAvailable)
        "a caller-declared long-lived handle remains reconstructable"

    execute store "UPDATE operations SET state = 'settled' WHERE id = @id;" [ "@id", box child.id ]

    AgentRetention.compact retentionLimits [ handle.id ] store
    |> requireOk "compact protected ancestry"
    |> ignore

    Expect.isTrue
        (AgentStore.readOperation store model.id
         |> requireOk "protected parent model"
         |> _.detailAvailable)
        "protecting a settled child also preserves its model context"

    AgentRetention.compact retentionLimits [] store
    |> requireOk "compact completed work"
    |> ignore

    Expect.isFalse
        (AgentStore.readOperation store model.id
         |> requireOk "retired model"
         |> _.detailAvailable)
        "the model context retires after all children settle"

    Expect.isFalse
        (AgentStore.readOperation store handle.id
         |> requireOk "retired handle"
         |> _.detailAvailable)
        "the handle retires after its external dependency is released"

let ``observation waits for its event and unreferenced content is collected`` () =
    let store, state, thread = createStore ()
    use store = store
    let cause = admittedEvent "observation-cause" thread "cause"
    appendEvent 1L EventState.Settled store cause

    let model =
        operation "observation-model" 2L cause None None OperationKind.Model OperationState.Settled [| 1uy |]

    AgentStore.appendOperation store model |> requireOk "model"

    let effect =
        operation
            "observation-effect"
            3L
            cause
            (Some model.id)
            (Some 0L)
            OperationKind.CallTool
            OperationState.Settled
            (Codec.encode (Effect.Reply(content "effect")))

    AgentStore.appendOperation store effect |> requireOk "effect"

    let outcomeEvent = admittedEvent "outcome-event" thread "outcome"
    appendEvent 5L EventState.Ready store outcomeEvent
    let outcomeId = outcomeEvent |> AgentEvent.id |> EventId.toText

    appendObservation
        store
        { id = outcomeId
          position = 4L
          operationId = effect.id
          attemptNumber = None
          outcome = ObservationOutcome.Notification
          payload = Codec.encode (Some(content "outcome"))
          detailAvailable = true
          createsEvent = true
          recordedAt = 4L }

    let retainedBytes = [| 1uy; 2uy; 3uy |]
    let collectedBytes = [| 4uy; 5uy; 6uy |]

    let missingBytes = [| 10uy; 11uy; 12uy |]

    let missingReference =
        ContentDigest.compute missingBytes.LongLength missingBytes
        |> requireOk "missing digest"
        |> fun digest -> ExactContentRef.tryCreate digest "application/octet-stream" missingBytes.LongLength None
        |> requireOk "missing reference"

    Expect.isError
        (AgentInbox.admit
            contentLimits
            workLimits
            store
            (EventId.derive [ "missing-content-event" ] |> requireOk "missing content event")
            thread
            source
            EventKind.Input
            [ AgentContent.Reference missingReference ]
            6L)
        "an event cannot create a dangling exact-content reference"

    let retained =
        AgentContentStore.publish 1024L 6L store "application/octet-stream" retainedBytes
        |> requireOk "retained content"

    let collected =
        AgentContentStore.publish 1024L 7L store "application/octet-stream" collectedBytes
        |> requireOk "unreferenced content"

    let profile =
        StateContent.tryCreate contentLimits [ AgentContent.Reference retained ]
        |> requireOk "reference profile"
        |> Profile.create

    let views =
        CurrentViews.tryCreate viewLimits profile [] [] |> requireOk "reference views"

    let stateRow = AgentStore.readState store |> requireOk "state row"

    AgentStore.updateState store stateRow.revision (Codec.encode (AgentState.withViews views state)) 8L
    |> requireOk "reference state"

    let orphanBytes = [| 7uy; 8uy; 9uy |]

    let orphanDigest =
        ContentDigest.compute orphanBytes.LongLength orphanBytes
        |> requireOk "orphan digest"
        |> ContentDigest.toText

    let contentDirectory = AgentContentStore.contentDirectory store
    Directory.CreateDirectory contentDirectory |> ignore
    let orphanPath = Path.Combine(contentDirectory, orphanDigest)
    File.WriteAllBytes(orphanPath, orphanBytes)

    AgentStore.reservePositions 16L store |> requireOk "advance history" |> ignore

    let first =
        AgentRetention.compact retentionLimits [] store |> requireOk "first compact"

    Expect.isTrue (readObservation store outcomeId).detailAvailable "a pending derived event keeps the observation"
    Expect.equal first.contentObjectsCollected 1 "one unreferenced catalog object is collected"
    Expect.equal first.orphanFilesCollected 1 "one crash orphan is collected"

    Expect.equal
        (AgentContentStore.read 1024L store retained |> requireOk "retained bytes")
        retainedBytes
        "state refs remain"

    Expect.isError (AgentContentStore.read 1024L store collected) "unreferenced bytes are no longer addressable"
    Expect.isFalse (File.Exists orphanPath) "the orphan file is removed"

    let historyPosition = AgentStore.nextPosition store |> requireOk "history position"

    execute
        store
        "UPDATE events SET state = 'settled', history_position = @history_position WHERE id = @id;"
        [ "@history_position", box historyPosition; "@id", box outcomeId ]

    AgentRetention.compact retentionLimits [] store
    |> requireOk "second compact"
    |> ignore

    Expect.isFalse (readObservation store outcomeId).detailAvailable "the observation retires after its event settles"

let tests =
    testList
        "Galatea.Runtime.AgentRetentionTests"
        [ testList
              "integration"
              [ testCase
                    "settled event detail retires without weakening admission identity"
                    ``settled event detail retires without weakening admission identity``
                testCase
                    "recovery evidence and explicit handles block retirement"
                    ``recovery evidence and explicit handles block retirement``
                testCase
                    "observation waits for its event and unreferenced content is collected"
                    ``observation waits for its event and unreferenced content is collected`` ] ]
