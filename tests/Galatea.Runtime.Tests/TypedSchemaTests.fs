module Galatea.Runtime.TypedSchemaTests

open System
open Expecto
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private openMemory () =
    let connection = new SqliteConnection("Data Source=:memory:")
    connection.Open()
    connection

let ``schema creates the six durable-fact tables`` () =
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
        [ "attempts"; "content_objects"; "events"; "operations"; "state"; "threads" ]
        "each table owns one durable fact with a distinct lifecycle"

    Expect.equal (TypedSchema.validate connection) (Ok()) "the generated catalog validates from the same definition"

let ``schema validation compares the exact generated catalog`` () =
    use connection = openMemory ()
    TypedSchema.create connection

    use command = connection.CreateCommand()
    command.CommandText <- "CREATE TABLE unexpected (id INTEGER PRIMARY KEY) STRICT;"
    command.ExecuteNonQuery() |> ignore

    Expect.isError (TypedSchema.validate connection) "an unexpected catalog entry changes the structural contract"

let ``generated rows contain only their owned facts`` () =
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
        [ "id"; "revision"; "next_position"; "payload"; "updated_at" ]
        "state owns semantic state and the global causal position allocator"

    Expect.sequenceEqual
        (columns "events")
        [ "id"
          "position"
          "thread_id"
          "kind"
          "source"
          "payload_digest"
          "payload"
          "created_at" ]
        "an event is an immutable sourced input fact"

    Expect.sequenceEqual
        (columns "attempts")
        [ "id"
          "position"
          "operation_id"
          "number"
          "kind"
          "adapter"
          "model_thread_id"
          "exclusion_key"
          "started_at"
          "deadline"
          "completed_at"
          "outcome"
          "model_request"
          "decision"
          "decision_outcome" ]
        "an attempt owns both physical execution and immutable completion"

let private eventRow: EventRow =
    { id = "event-1"
      position = 1L
      threadId = "thread-1"
      kind = EventKind.Input
      source = [| 1uy |]
      payloadDigest = PayloadDigest.compute [||]
      payload = Some [| 1uy |]
      createdAt = 1L }

let private threadRow: ThreadRow =
    { id = eventRow.threadId
      revision = 0L
      payload = [| 1uy |] }

let private modelOperation: OperationRow =
    { id = "model-1"
      position = 2L
      threadId = eventRow.threadId
      eventId = eventRow.id
      subjectId = None
      parentAttemptId = None
      parentPosition = None
      kind = OperationKind.Model
      payload = None
      state = OperationState.Open
      problem = None
      readyAt = 1L
      adapter = None
      fingerprint = None
      replayPolicy = ReplayPolicy.Repeatable
      createsResultEvent = false
      reservesReminderSlot = false
      exclusionKey = None
      createdAt = 1L
      updatedAt = 1L }

let private insert<'row> table (connection: SqliteConnection) (row: 'row) =
    use command = connection.CreateCommand()
    command.CommandText <- RowCodec.insertSql<'row> table
    RowCodec.bind command row
    command.ExecuteNonQuery()

let ``record types generate columns binding and reading`` () =
    use connection = openMemory ()
    TypedSchema.create connection

    insert "threads" connection threadRow |> ignore
    insert "events" connection eventRow |> ignore
    insert "operations" connection modelOperation |> ignore

    use select = connection.CreateCommand()
    select.CommandText <- RowCodec.selectSql<OperationRow> "operations" + " WHERE id = 'model-1';"
    use reader = select.ExecuteReader()

    Expect.isTrue (reader.Read()) "the inserted row is readable"
    Expect.equal (RowCodec.read<OperationRow> reader) modelOperation "the generated reader preserves the row"
    Expect.isFalse (reader.Read()) "the identity selects one row"

let ``attempt completion and causal relations are enforced by SQLite`` () =
    use connection = openMemory ()
    TypedSchema.create connection

    let orphanEvent =
        { eventRow with
            id = "orphan-event"
            position = 9L
            threadId = "missing-thread" }

    Expect.throwsT<SqliteException>
        (fun () -> insert "events" connection orphanEvent |> ignore)
        "an event belongs to an existing thread"

    insert "threads" connection threadRow |> ignore
    insert "events" connection eventRow |> ignore
    insert "operations" connection modelOperation |> ignore

    let running: AttemptRow =
        { id = "attempt-1"
          position = 3L
          operationId = modelOperation.id
          number = 1L
          kind = AttemptKind.Execute
          adapter = "model"
          modelThreadId = Some eventRow.threadId
          exclusionKey = None
          startedAt = 2L
          deadline = 3L
          completedAt = None
          outcome = None
          modelRequest = Some [| 1uy |]
          decision = None
          decisionOutcome = None }

    insert "attempts" connection running |> ignore

    let secondRunning =
        { running with
            id = "attempt-2"
            position = 4L
            number = 2L }

    Expect.throwsT<SqliteException>
        (fun () -> insert "attempts" connection secondRunning |> ignore)
        "one operation has one running physical attempt"

    let invalidTerminal =
        { running with
            id = "attempt-invalid"
            position = 5L
            number = 3L
            completedAt = Some 3L }

    Expect.throwsT<SqliteException>
        (fun () -> insert "attempts" connection invalidTerminal |> ignore)
        "completion time and outcome are one fact"

    let child: OperationRow =
        { modelOperation with
            id = "operation-1"
            position = 6L
            parentAttemptId = Some running.id
            parentPosition = Some 0L
            kind = OperationKind.Capability
            payload = Some [| 1uy |]
            adapter = Some "tool"
            fingerprint = Some(String.replicate 64 "a")
            replayPolicy = ReplayPolicy.AtMostOnce
            createsResultEvent = true }

    insert "operations" connection child |> ignore

    let reminderWithoutSubject =
        { child with
            id = "operation-invalid-reminder"
            position = 7L
            reservesReminderSlot = true }

    Expect.throwsT<SqliteException>
        (fun () -> insert "operations" connection reminderWithoutSubject |> ignore)
        "a reminder reservation has a durable reminder subject"

    let orphan =
        { child with
            id = "operation-orphan"
            position = 8L
            parentAttemptId = Some "missing-attempt" }

    Expect.throwsT<SqliteException>
        (fun () -> insert "operations" connection orphan |> ignore)
        "a child operation names the exact model attempt that authorized it"

let tests =
    testList
        "Galatea.Runtime.TypedSchemaTests"
        [ testList
              "unit"
              [ testCase "schema creates the six durable-fact tables" ``schema creates the six durable-fact tables``
                testCase
                    "schema validation compares the exact generated catalog"
                    ``schema validation compares the exact generated catalog``
                testCase
                    "generated rows contain only their owned facts"
                    ``generated rows contain only their owned facts``
                testCase
                    "record types generate columns binding and reading"
                    ``record types generate columns binding and reading``
                testCase
                    "attempt completion and causal relations are enforced by SQLite"
                    ``attempt completion and causal relations are enforced by SQLite`` ] ]
