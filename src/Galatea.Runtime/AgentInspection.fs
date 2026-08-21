namespace Galatea.Runtime

open System
open Microsoft.Data.Sqlite

type AgentStoreStatus =
    { stateRevision: int64
      nextPosition: int64
      stateUpdatedAt: int64
      eventCounts: Map<EventState, int64>
      operationCounts: Map<OperationState, int64>
      attemptCounts: Map<AttemptState, int64>
      observationCounts: Map<ObservationOutcome, int64>
      contentObjectCount: int64
      pendingEventCount: int64
      activeOperationCount: int64
      activeReminderCount: int64
      pendingEvents: EventRow list
      openOperations: OperationRow list
      latestEvent: EventRow option }

type AgentContentObjectItem =
    { position: int64
      digest: string
      mediaType: string
      byteLength: int64
      createdAt: int64 }

type AgentContentObjectRange =
    { items: AgentContentObjectItem list
      nextPosition: int64
      hasMore: bool }

[<RequireQualifiedAccess>]
type AgentInspectionFailure =
    | InvalidLimit
    | Store of AgentStoreError

module AgentInspection =

    let private count (connection: SqliteConnection) (transaction: SqliteTransaction) table column value =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sprintf "SELECT COUNT(*) FROM %s WHERE %s = @value;" table column
        command.Parameters.AddWithValue("@value", value) |> ignore
        command.ExecuteScalar() |> Convert.ToInt64

    let private counts connection transaction table column values =
        values
        |> List.map (fun value -> value, count connection transaction table column (RowCodec.unionText value))
        |> Map.ofList

    let private rows<'row>
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        table
        condition
        order
        maximum
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            RowCodec.selectSql<'row> table
            + " WHERE "
            + condition
            + " ORDER BY "
            + order
            + " LIMIT @limit;"

        command.Parameters.AddWithValue("@limit", maximum) |> ignore
        use reader = command.ExecuteReader()
        let selected = ResizeArray<'row>()

        while reader.Read() do
            selected.Add(RowCodec.read<'row> reader)

        List.ofSeq selected

    let private latestEvent (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- RowCodec.selectSql<EventRow> "events" + " ORDER BY position DESC LIMIT 1;"
        use reader = command.ExecuteReader()

        if reader.Read() then
            Some(RowCodec.read<EventRow> reader)
        else
            None

    let private state (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- RowCodec.selectSql<StateRow> "state" + " WHERE id = 'current';"
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "current state is missing"

        let value = RowCodec.read<StateRow> reader

        if reader.Read() then
            invalidOp "current state is duplicated"

        value

    let private contentCount (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT COUNT(*) FROM content_objects;"
        command.ExecuteScalar() |> Convert.ToInt64

    let private countWhere (connection: SqliteConnection) (transaction: SqliteTransaction) table condition =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sprintf "SELECT COUNT(*) FROM %s WHERE %s;" table condition
        command.ExecuteScalar() |> Convert.ToInt64

    let read maximumItems store =
        if maximumItems < 0 then
            Error AgentInspectionFailure.InvalidLimit
        else
            AgentStore.readSnapshot store (fun connection transaction ->
                let current = state connection transaction

                { stateRevision = current.revision
                  nextPosition = current.nextPosition
                  stateUpdatedAt = current.updatedAt
                  eventCounts =
                    counts
                        connection
                        transaction
                        "events"
                        "state"
                        [ EventState.Ready; EventState.Running; EventState.Settled ]
                  operationCounts =
                    counts
                        connection
                        transaction
                        "operations"
                        "state"
                        [ OperationState.Ready
                          OperationState.Running
                          OperationState.Waiting
                          OperationState.Settled
                          OperationState.Uncertain ]
                  attemptCounts =
                    counts
                        connection
                        transaction
                        "attempts"
                        "state"
                        [ AttemptState.Running
                          AttemptState.Returned
                          AttemptState.Failed
                          AttemptState.Unknown ]
                  observationCounts =
                    counts
                        connection
                        transaction
                        "observations"
                        "outcome"
                        [ ObservationOutcome.Returned
                          ObservationOutcome.Refused
                          ObservationOutcome.Failed
                          ObservationOutcome.Unknown
                          ObservationOutcome.Notification ]
                  contentObjectCount = contentCount connection transaction
                  pendingEventCount = countWhere connection transaction "events" "state <> 'settled'"
                  activeOperationCount =
                    countWhere connection transaction "operations" "kind <> 'model' AND state <> 'settled'"
                  activeReminderCount =
                    countWhere connection transaction "operations" "kind = 'schedule_reminder' AND state = 'waiting'"
                  pendingEvents =
                    rows<EventRow> connection transaction "events" "state <> 'settled'" "position" maximumItems
                  openOperations =
                    rows<OperationRow> connection transaction "operations" "state <> 'settled'" "position" maximumItems
                  latestEvent = latestEvent connection transaction })
            |> Result.mapError AgentInspectionFailure.Store

    let readContentRange maximumItems afterPosition throughPosition store =
        if maximumItems < 1 || afterPosition < 0L || throughPosition < afterPosition then
            Error AgentInspectionFailure.InvalidLimit
        else
            AgentStore.readSnapshot store (fun connection transaction ->
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "SELECT position, digest, media_type, byte_length, created_at FROM content_objects WHERE position > @after AND position <= @through ORDER BY position LIMIT @limit;"

                command.Parameters.AddWithValue("@after", afterPosition) |> ignore
                command.Parameters.AddWithValue("@through", throughPosition) |> ignore
                command.Parameters.AddWithValue("@limit", int64 maximumItems + 1L) |> ignore
                use reader = command.ExecuteReader()
                let selected = ResizeArray<AgentContentObjectItem>()

                while reader.Read() do
                    selected.Add
                        { position = reader.GetInt64 0
                          digest = reader.GetString 1
                          mediaType = reader.GetString 2
                          byteLength = reader.GetInt64 3
                          createdAt = reader.GetInt64 4 }

                let hasMore = selected.Count > maximumItems
                let items = selected |> Seq.truncate maximumItems |> List.ofSeq

                { items = items
                  nextPosition =
                    items
                    |> List.tryLast
                    |> Option.map _.position
                    |> Option.defaultValue afterPosition
                  hasMore = hasMore })
            |> Result.mapError AgentInspectionFailure.Store
