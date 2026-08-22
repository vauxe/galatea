namespace Galatea.Runtime

open System
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type EventProgress =
    | Pending
    | Blocked
    | Handled

[<RequireQualifiedAccess>]
type AttemptProgress =
    | Running
    | Completed

type AgentEventStatus =
    { event: EventRow
      progress: EventProgress }

type AgentStoreStatus =
    { stateRevision: int64
      nextPosition: int64
      stateUpdatedAt: int64
      eventCounts: Map<EventProgress, int64>
      operationCounts: Map<OperationState, int64>
      attemptCounts: Map<AttemptProgress, int64>
      contentObjectCount: int64
      pendingEventCount: int64
      openOperationCount: int64
      activeOperationCount: int64
      activeReminderCount: int64
      pendingEvents: AgentEventStatus list
      openOperations: OperationRow list
      latestEvent: AgentEventStatus option }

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

    let private scalar (connection: SqliteConnection) (transaction: SqliteTransaction) (sql: string) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql
        command.ExecuteScalar() |> Convert.ToInt64

    let private operationCount (connection: SqliteConnection) (transaction: SqliteTransaction) (state: OperationState) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT COUNT(*) FROM operations WHERE state = @state;"
        command.Parameters.AddWithValue("@state", RowCodec.unionText state) |> ignore
        command.ExecuteScalar() |> Convert.ToInt64

    let private eventCount (connection: SqliteConnection) (transaction: SqliteTransaction) state =
        let condition =
            match state with
            | EventProgress.Pending -> "o.state = 'open'"
            | EventProgress.Blocked -> "o.state = 'blocked'"
            | EventProgress.Handled -> "o.state = 'settled'"

        scalar
            connection
            transaction
            ("SELECT COUNT(*) FROM events e JOIN operations o ON o.event_id = e.id AND o.kind = 'model' WHERE "
             + condition
             + ";")

    let private attemptCount (connection: SqliteConnection) (transaction: SqliteTransaction) state =
        let condition =
            match state with
            | AttemptProgress.Running -> "completed_at IS NULL"
            | AttemptProgress.Completed -> "completed_at IS NOT NULL"

        scalar connection transaction ("SELECT COUNT(*) FROM attempts WHERE " + condition + ";")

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

    let private pendingEvents (connection: SqliteConnection) (transaction: SqliteTransaction) maximum =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT e.*, o.state AS operation_state FROM events e JOIN operations o ON o.event_id = e.id AND o.kind = 'model' WHERE o.state <> 'settled' ORDER BY e.position LIMIT @limit;"

        command.Parameters.AddWithValue("@limit", maximum) |> ignore
        use reader = command.ExecuteReader()
        let selected = ResizeArray<AgentEventStatus>()

        while reader.Read() do
            let progress =
                match reader.GetString(reader.GetOrdinal "operation_state") with
                | "open" -> EventProgress.Pending
                | "blocked" -> EventProgress.Blocked
                | value -> invalidOp ("invalid pending event operation state " + value)

            selected.Add
                { event = RowCodec.read<EventRow> reader
                  progress = progress }

        List.ofSeq selected

    let private latestEvent (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT e.*, o.state AS operation_state FROM events e JOIN operations o ON o.event_id = e.id AND o.kind = 'model' ORDER BY e.position DESC LIMIT 1;"

        use reader = command.ExecuteReader()

        if reader.Read() then
            let progress =
                match reader.GetString(reader.GetOrdinal "operation_state") with
                | "open" -> EventProgress.Pending
                | "blocked" -> EventProgress.Blocked
                | "settled" -> EventProgress.Handled
                | value -> invalidOp ("invalid event operation state " + value)

            Some
                { event = RowCodec.read<EventRow> reader
                  progress = progress }
        else
            None

    let read maximumItems store =
        if maximumItems < 0 then
            Error AgentInspectionFailure.InvalidLimit
        else
            AgentStore.readSnapshot store (fun connection transaction ->
                use stateCommand = connection.CreateCommand()
                stateCommand.Transaction <- transaction
                stateCommand.CommandText <- RowCodec.selectSql<StateRow> "state" + " WHERE id = 'current';"
                use stateReader = stateCommand.ExecuteReader()

                if not (stateReader.Read()) then
                    invalidOp "current state is missing"

                let state = RowCodec.read<StateRow> stateReader
                stateReader.Close()

                let eventStates =
                    [ EventProgress.Pending; EventProgress.Blocked; EventProgress.Handled ]

                let operationStates =
                    [ OperationState.Open; OperationState.Settled; OperationState.Blocked ]

                let attemptStates = [ AttemptProgress.Running; AttemptProgress.Completed ]

                let openOperations =
                    rows<OperationRow> connection transaction "operations" "state <> 'settled'" "position" maximumItems

                { stateRevision = state.revision
                  nextPosition = state.nextPosition
                  stateUpdatedAt = state.updatedAt
                  eventCounts =
                    eventStates
                    |> List.map (fun value -> value, eventCount connection transaction value)
                    |> Map.ofList
                  operationCounts =
                    operationStates
                    |> List.map (fun value -> value, operationCount connection transaction value)
                    |> Map.ofList
                  attemptCounts =
                    attemptStates
                    |> List.map (fun value -> value, attemptCount connection transaction value)
                    |> Map.ofList
                  contentObjectCount = scalar connection transaction "SELECT COUNT(*) FROM content_objects;"
                  pendingEventCount = eventCount connection transaction EventProgress.Pending
                  openOperationCount =
                    scalar connection transaction "SELECT COUNT(*) FROM operations WHERE state <> 'settled';"
                  activeOperationCount =
                    scalar
                        connection
                        transaction
                        "SELECT COUNT(*) FROM operations WHERE kind = 'capability' AND state <> 'settled';"
                  activeReminderCount =
                    scalar
                        connection
                        transaction
                        "SELECT COUNT(*) FROM operations WHERE subject_id IS NOT NULL AND state = 'open';"
                  pendingEvents = pendingEvents connection transaction maximumItems
                  openOperations = openOperations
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
