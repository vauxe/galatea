module Galatea.Runtime.AgentStoreSchemaTests

open System
open Expecto
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private openMemory () =
    let connection = new SqliteConnection("Data Source=:memory:")
    connection.Open()
    connection

let private stringsAt ordinal sql (connection: SqliteConnection) =
    use command = connection.CreateCommand()
    command.CommandText <- sql
    use reader = command.ExecuteReader()
    let values = ResizeArray<string>()

    while reader.Read() do
        values.Add(reader.GetString ordinal)

    List.ofSeq values

let private indexColumns name connection =
    stringsAt 2 (sprintf "PRAGMA index_info('%s');" name) connection

let private uniqueIndexColumns table (connection: SqliteConnection) =
    use command = connection.CreateCommand()
    command.CommandText <- sprintf "PRAGMA index_list('%s');" table
    use reader = command.ExecuteReader()
    let names = ResizeArray<string>()

    while reader.Read() do
        if reader.GetInt64 2 = 1L then
            names.Add(reader.GetString 1)

    reader.Close()

    names
    |> Seq.map (fun name -> indexColumns name connection)
    |> Seq.sort
    |> List.ofSeq

let private queryPlan parameters sql (connection: SqliteConnection) =
    use command = connection.CreateCommand()
    command.CommandText <- "EXPLAIN QUERY PLAN " + sql

    for name, value in parameters do
        command.Parameters.AddWithValue(name, value) |> ignore

    use reader = command.ExecuteReader()
    let details = ResizeArray<string>()

    while reader.Read() do
        details.Add(reader.GetString 3)

    List.ofSeq details

let private usesPlanDetail (expected: string) (plan: string list) =
    plan
    |> List.exists (fun detail -> detail.Contains(expected, StringComparison.Ordinal))

let ``schema creates the six durable-fact tables`` () =
    use connection = openMemory ()
    AgentStoreSchema.create connection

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

    Expect.equal
        (AgentStoreSchema.validate connection)
        (Ok())
        "the generated catalog validates from the same definition"

let ``schema validation compares the exact generated catalog`` () =
    use connection = openMemory ()
    AgentStoreSchema.create connection

    use command = connection.CreateCommand()
    command.CommandText <- "CREATE TABLE unexpected (id INTEGER PRIMARY KEY) STRICT;"
    command.ExecuteNonQuery() |> ignore

    Expect.isError (AgentStoreSchema.validate connection) "an unexpected catalog entry changes the structural contract"

let ``generated rows contain only their owned facts`` () =
    use connection = openMemory ()
    AgentStoreSchema.create connection

    let columns table =
        stringsAt 1 (sprintf "PRAGMA table_info('%s');" table) connection

    Expect.sequenceEqual
        (columns "state")
        [ "id"; "revision"; "next_position"; "payload"; "updated_at" ]
        "state owns semantic state and the global causal position allocator"

    Expect.sequenceEqual
        (columns "threads")
        [ "id"; "revision"; "payload" ]
        "a thread owns its current context and concurrency revision"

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
        (columns "operations")
        [ "id"
          "position"
          "thread_id"
          "event_id"
          "subject_id"
          "parent_attempt_id"
          "parent_position"
          "kind"
          "payload"
          "state"
          "problem"
          "ready_at"
          "adapter"
          "fingerprint"
          "replay_policy"
          "creates_result_event"
          "reserves_reminder_slot"
          "exclusion_key"
          "created_at"
          "updated_at" ]
        "an operation owns one logical intent and its lifecycle"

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

    Expect.sequenceEqual
        (columns "content_objects")
        [ "position"; "digest"; "media_type"; "byte_length"; "created_at" ]
        "content object paths derive from their catalogued digest"

let ``schema keeps only uniqueness that protects independent facts`` () =
    use connection = openMemory ()
    AgentStoreSchema.create connection

    Expect.sequenceEqual
        (uniqueIndexColumns "operations" connection)
        [ [ "id" ]
          [ "parent_attempt_id"; "parent_position" ]
          [ "position" ]
          [ "subject_id" ] ]
        "the operation identity already makes an identity-event-thread unique constraint redundant"

let ``schema indexes bounded work and per-thread history access`` () =
    use connection = openMemory ()
    AgentStoreSchema.create connection

    [ AgentStoreSchema.operationsReadyIndex, [ "ready_at"; "position" ]
      "operations_unsettled_facts", [ "position"; "kind"; "creates_result_event"; "reserves_reminder_slot" ]
      "events_thread_position", [ "thread_id"; "position" ]
      "operations_thread_position", [ "thread_id"; "position" ] ]
    |> List.iter (fun (name, expected) ->
        Expect.sequenceEqual (indexColumns name connection) expected $"{name} follows its query shape")

    [ "capacity", AgentStore.workUsageSql, "operations_unsettled_facts", None
      "unsettled retention",
      "SELECT id FROM operations WHERE state <> 'settled' ORDER BY position LIMIT 10;",
      "operations_unsettled_facts",
      Some "TEMP B-TREE"
      "event history",
      "SELECT id FROM events WHERE thread_id = 'thread' AND position <= 100 ORDER BY position DESC LIMIT 10;",
      "events_thread_position",
      None
      "operation history",
      "SELECT id FROM operations WHERE thread_id = 'thread' AND kind = 'capability' AND position <= 100 ORDER BY position DESC LIMIT 10;",
      "operations_thread_position",
      None ]
    |> List.iter (fun (useCase, sql, expected, forbidden) ->
        let plan = queryPlan [] sql connection
        Expect.isTrue (usesPlanDetail expected plan) $"{useCase} uses {expected}"

        forbidden
        |> Option.iter (fun detail -> Expect.isFalse (usesPlanDetail detail plan) $"{useCase} avoids {detail}"))

    [ "global", None, false, []
      "excluded-thread", None, false, [ "@excluded_0" ]
      "thread", Some "thread", false, []
      "thread capability", Some "thread", true, [] ]
    |> List.iter (fun (useCase, threadId, capabilityOnly, excludedParameterNames) ->
        let sql =
            AgentStore.eligibleOperationSql threadId capabilityOnly excludedParameterNames

        let parameters =
            [ yield "@now", box 0L

              match threadId with
              | Some value -> yield "@thread_id", box value
              | None -> ()

              for name in excludedParameterNames do
                  yield name, box "excluded" ]

        let plan = queryPlan parameters sql connection

        Expect.isTrue
            (usesPlanDetail AgentStoreSchema.operationsReadyIndex plan)
            $"{useCase} scheduling stays within the bounded open working set"

        Expect.isFalse (usesPlanDetail "TEMP B-TREE" plan) $"{useCase} scheduling follows ready order directly")

    let capabilityWorkPlan =
        queryPlan [ "@thread", box "thread"; "@now", box 0L ] AgentStore.capabilityWorkInThreadSql connection

    Expect.isTrue
        (usesPlanDetail AgentStoreSchema.operationsReadyIndex capabilityWorkPlan)
        "capability polling stays within the bounded open working set"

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
    AgentStoreSchema.create connection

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
    AgentStoreSchema.create connection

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
        "Galatea.Runtime.AgentStoreSchemaTests"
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
                    "schema keeps only uniqueness that protects independent facts"
                    ``schema keeps only uniqueness that protects independent facts``
                testCase
                    "schema indexes bounded work and per-thread history access"
                    ``schema indexes bounded work and per-thread history access``
                testCase
                    "record types generate columns binding and reading"
                    ``record types generate columns binding and reading``
                testCase
                    "attempt completion and causal relations are enforced by SQLite"
                    ``attempt completion and causal relations are enforced by SQLite`` ] ]
