module Galatea.Runtime.TypedSchemaTests

open System
open Expecto
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private openMemory () =
    let connection = new SqliteConnection("Data Source=:memory:")
    connection.Open()
    connection

let ``schema creates the seven typed application tables`` () =
    use connection = openMemory ()
    TypedSchema.create connection

    use command = connection.CreateCommand()

    command.CommandText <-
        "SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;"

    use reader = command.ExecuteReader()
    let actual = ResizeArray<string>()

    while reader.Read() do
        actual.Add(reader.GetString 0)

    Expect.sequenceEqual
        actual
        [ "attempts"
          "content_objects"
          "events"
          "observations"
          "operations"
          "state"
          "threads" ]
        "the generated catalog has one table per durable fact"

    Expect.equal (TypedSchema.validate connection) (Ok()) "the generated catalog validates from the same definition"

let ``schema validation compares the exact generated catalog`` () =
    use connection = openMemory ()
    TypedSchema.create connection

    use command = connection.CreateCommand()
    command.CommandText <- "CREATE TABLE unexpected (id INTEGER PRIMARY KEY) STRICT;"
    command.ExecuteNonQuery() |> ignore

    Expect.isError (TypedSchema.validate connection) "an unexpected catalog entry changes the structural contract"

let ``generated tables contain only their owned facts`` () =
    use connection = openMemory ()
    TypedSchema.create connection

    let columns table =
        use command = connection.CreateCommand()
        command.CommandText <- sprintf "PRAGMA table_info('%s');" table
        use reader = command.ExecuteReader()
        let names = ResizeArray<string>()

        while reader.Read() do
            names.Add(reader.GetString 1)

        List.ofSeq names

    Expect.sequenceEqual
        (columns "state")
        [ "id"
          "revision"
          "next_position"
          "next_publication_position"
          "last_scheduled_kind"
          "event_schedule_position"
          "event_schedule_ceiling"
          "operation_schedule_position"
          "operation_schedule_ceiling"
          "reminder_schedule_position"
          "reminder_schedule_ceiling"
          "payload"
          "updated_at" ]
        "the singleton row owns semantic state and the durable scheduling cursor"

    Expect.sequenceEqual
        (columns "threads")
        [ "id"; "revision"; "payload" ]
        "each thread owns its context and concurrency revision"

    Expect.sequenceEqual
        (columns "events")
        [ "id"
          "position"
          "history_position"
          "thread_id"
          "kind"
          "source"
          "payload_digest"
          "payload"
          "detail_available"
          "state"
          "created_at" ]
        "event metadata used for ordering and dispatch is stored once"

    Expect.sequenceEqual
        (columns "attempts")
        [ "operation_id"
          "number"
          "adapter"
          "policy"
          "state"
          "started_at"
          "completed_at" ]
        "an attempt refers to the request already owned by its operation"

    Expect.sequenceEqual
        (columns "content_objects")
        [ "position"; "digest"; "media_type"; "byte_length"; "created_at" ]
        "content paths are derived from their digest"

let ``record types generate columns binding and reading`` () =
    use connection = openMemory ()
    TypedSchema.create connection

    let row: OperationRow =
        { id = "operation-1"
          position = 7L
          threadId = "thread-1"
          eventId = "event-1"
          subjectId = None
          parentId = Some "model-1"
          parentPosition = Some 2L
          kind = OperationKind.CallTool
          payload = [| 1uy; 2uy; 3uy |]
          detailAvailable = true
          state = OperationState.Ready
          dueAt = None
          createdAt = 10L
          updatedAt = 11L }

    let parent =
        { row with
            id = "model-1"
            position = 6L
            parentId = None
            parentPosition = None
            kind = OperationKind.Model }

    use insertEvent = connection.CreateCommand()
    insertEvent.CommandText <- RowCodec.insertSql<EventRow> "events"

    RowCodec.bind
        insertEvent
        { id = "event-1"
          position = 5L
          historyPosition = Some 7L
          threadId = "thread-1"
          kind = Galatea.Core.EventKind.Input
          source = [| 1uy |]
          payloadDigest = PayloadDigest.compute [||]
          payload = [||]
          detailAvailable = true
          state = EventState.Settled
          createdAt = 5L }

    insertEvent.ExecuteNonQuery() |> ignore

    use insertParent = connection.CreateCommand()
    insertParent.CommandText <- RowCodec.insertSql<OperationRow> "operations"
    RowCodec.bind insertParent parent
    Expect.equal (insertParent.ExecuteNonQuery()) 1 "the parent operation is inserted"

    use insert = connection.CreateCommand()
    insert.CommandText <- RowCodec.insertSql<OperationRow> "operations"
    RowCodec.bind insert row
    Expect.equal (insert.ExecuteNonQuery()) 1 "the generated parameters insert one row"

    use select = connection.CreateCommand()
    select.CommandText <- RowCodec.selectSql<OperationRow> "operations" + " WHERE id = 'operation-1';"
    use reader = select.ExecuteReader()

    Expect.isTrue (reader.Read()) "the inserted row is readable"
    Expect.equal (RowCodec.read<OperationRow> reader) row "the generated reader preserves option and blob fields"
    Expect.isFalse (reader.Read()) "the identity selects one row"

let ``attempt and observation relations are enforced by SQLite`` () =
    use connection = openMemory ()
    TypedSchema.create connection

    let parent: OperationRow =
        { id = "model-1"
          position = 2L
          threadId = "thread-1"
          eventId = "event-1"
          subjectId = None
          parentId = None
          parentPosition = None
          kind = OperationKind.Model
          payload = [| 1uy |]
          detailAvailable = true
          state = OperationState.Settled
          dueAt = None
          createdAt = 1L
          updatedAt = 1L }

    let operation: OperationRow =
        { parent with
            id = "operation-1"
            position = 3L
            parentId = Some parent.id
            parentPosition = Some 0L
            kind = OperationKind.CallTool
            state = OperationState.Running }

    use insertEvent = connection.CreateCommand()
    insertEvent.CommandText <- RowCodec.insertSql<EventRow> "events"

    RowCodec.bind
        insertEvent
        { id = "event-1"
          position = 1L
          historyPosition = Some 4L
          threadId = "thread-1"
          kind = Galatea.Core.EventKind.Input
          source = [| 1uy |]
          payloadDigest = PayloadDigest.compute [||]
          payload = [||]
          detailAvailable = true
          state = EventState.Settled
          createdAt = 1L }

    insertEvent.ExecuteNonQuery() |> ignore

    use insertParent = connection.CreateCommand()
    insertParent.CommandText <- RowCodec.insertSql<OperationRow> "operations"
    RowCodec.bind insertParent parent
    insertParent.ExecuteNonQuery() |> ignore

    use insertOperation = connection.CreateCommand()
    insertOperation.CommandText <- RowCodec.insertSql<OperationRow> "operations"
    RowCodec.bind insertOperation operation
    insertOperation.ExecuteNonQuery() |> ignore

    let invalidRunningAttempt: AttemptRow =
        { operationId = operation.id
          number = 1L
          adapter = "tool"
          policy = AttemptPolicy.AtMostOnce
          state = AttemptState.Running
          startedAt = 2L
          completedAt = Some 3L }

    Expect.throwsT<SqliteException>
        (fun () ->
            use command = connection.CreateCommand()
            command.CommandText <- RowCodec.insertSql<AttemptRow> "attempts"
            RowCodec.bind command invalidRunningAttempt
            command.ExecuteNonQuery() |> ignore)
        "a running attempt cannot have a completion time"

    let attempt =
        { invalidRunningAttempt with
            completedAt = None }

    use insertAttempt = connection.CreateCommand()
    insertAttempt.CommandText <- RowCodec.insertSql<AttemptRow> "attempts"
    RowCodec.bind insertAttempt attempt
    insertAttempt.ExecuteNonQuery() |> ignore

    let orphanedObservation: ObservationRow =
        { id = "observation-1"
          position = 2L
          operationId = operation.id
          attemptNumber = Some 2L
          outcome = ObservationOutcome.Returned
          payload = [||]
          detailAvailable = true
          createsEvent = false
          recordedAt = 3L }

    Expect.throwsT<SqliteException>
        (fun () ->
            use command = connection.CreateCommand()
            command.CommandText <- RowCodec.insertSql<ObservationRow> "observations"
            RowCodec.bind command orphanedObservation
            command.ExecuteNonQuery() |> ignore)
        "an observation must reference its exact attempt"

let tests =
    testList
        "Galatea.Runtime.TypedSchemaTests"
        [ testList
              "unit"
              [ testCase
                    "schema creates the seven typed application tables"
                    ``schema creates the seven typed application tables``
                testCase
                    "schema validation compares the exact generated catalog"
                    ``schema validation compares the exact generated catalog``
                testCase
                    "generated tables contain only their owned facts"
                    ``generated tables contain only their owned facts``
                testCase
                    "record types generate columns binding and reading"
                    ``record types generate columns binding and reading``
                testCase
                    "attempt and observation relations are enforced by SQLite"
                    ``attempt and observation relations are enforced by SQLite`` ] ]
