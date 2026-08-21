namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type AgentWorkLimit =
    | PendingEvents
    | ActiveOperations
    | Reminders

type AgentWorkLimits =
    private
        { pendingEventsValue: int
          activeOperationsValue: int
          remindersValue: int }

module AgentWorkLimits =

    let tryCreate maximumPendingEvents maximumActiveOperations maximumReminders =
        if maximumPendingEvents < 1 then
            Error AgentWorkLimit.PendingEvents
        elif maximumActiveOperations < 1 then
            Error AgentWorkLimit.ActiveOperations
        elif maximumReminders < 1 || maximumReminders > maximumActiveOperations then
            Error AgentWorkLimit.Reminders
        else
            Ok
                { pendingEventsValue = maximumPendingEvents
                  activeOperationsValue = maximumActiveOperations
                  remindersValue = maximumReminders }

    let maximumPendingEvents limits = limits.pendingEventsValue
    let maximumActiveOperations limits = limits.activeOperationsValue
    let maximumReminders limits = limits.remindersValue

[<RequireQualifiedAccess>]
type AgentStoreFailure =
    | InvalidPath
    | Missing
    | AlreadyExists
    | Busy
    | InvalidSchema of string
    | LimitExceeded of AgentWorkLimit
    | InvalidReference
    | Conflict
    | Storage of string

type AgentStoreError =
    { databasePath: string
      reason: AgentStoreFailure }

type AgentStore =
    private
        { databasePathValue: string
          ownerLock: FileStream
          contentGate: obj }

    interface IDisposable with
        member store.Dispose() = store.ownerLock.Dispose()

type EventAdmission = { event: EventRow; created: bool }

[<RequireQualifiedAccess>]
type ThreadAdmission =
    | Created of ThreadRow
    | Existing of ThreadRow
    | LimitExceeded

[<RequireQualifiedAccess>]
type internal DecisionCommitRejection =
    | StateChanged
    | ThreadChanged
    | ReminderChanged
    | DecisionBlocked
    | InvalidReference
    | WorkLimit of AgentWorkLimit

[<RequireQualifiedAccess>]
type internal DecisionCommitResult =
    | Committed
    | Rejected of DecisionCommitRejection

[<RequireQualifiedAccess>]
type internal AgentWork =
    | Event of EventRow
    | Operation of OperationRow

[<RequireQualifiedAccess>]
type internal HistoryFact =
    | Event of EventRow
    | Operation of OperationRow
    | Observation of ObservationRow * OperationRow

type internal HistoryFactReference =
    { category: string
      id: string
      position: int64 }

type internal HistoryWindow =
    { facts: HistoryFact list
      omittedCount: int64 }

type internal HistoryRangeWindow =
    { facts: HistoryFact list
      nextPosition: int64
      hasMore: bool }

type internal HistoryCeiling =
    { events: int64
      operations: int64
      observations: int64 }

type internal AgentRecallSnapshot =
    { state: StateRow
      history: HistoryCeiling }

module AgentStore =

    [<Literal>]
    let private databaseFile = "agent.sqlite"

    [<Literal>]
    let private lockFile = "agent.lock"

    let private error path reason =
        Error { databasePath = path; reason = reason }

    let private paths (directory: string) =
        if String.IsNullOrWhiteSpace directory then
            Error AgentStoreFailure.InvalidPath
        else
            try
                let root = Path.GetFullPath directory
                Ok(root, Path.Combine(root, databaseFile), Path.Combine(root, lockFile))
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> Error AgentStoreFailure.InvalidPath

    let private acquire path =
        try
            Ok(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        with
        | :? IOException
        | :? UnauthorizedAccessException -> Error AgentStoreFailure.Busy

    let private openConnection mode path =
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- path
        builder.Mode <- mode
        builder.Pooling <- false
        builder.Cache <- SqliteCacheMode.Private
        let connection = new SqliteConnection(builder.ToString())
        connection.Open()

        use configuration = connection.CreateCommand()

        configuration.CommandText <-
            "PRAGMA foreign_keys = ON; PRAGMA trusted_schema = OFF; PRAGMA busy_timeout = 5000;"

        configuration.ExecuteNonQuery() |> ignore
        connection

    let private insert<'row> table (connection: SqliteConnection) (transaction: SqliteTransaction) (row: 'row) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- RowCodec.insertSql<'row> table
        RowCodec.bind command row
        command.ExecuteNonQuery() |> ignore

    let private tryReadById<'row> table (connection: SqliteConnection) (transaction: SqliteTransaction) id =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- RowCodec.selectSql<'row> table + " WHERE id = @id;"
        command.Parameters.AddWithValue("@id", id) |> ignore
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let row = RowCodec.read<'row> reader

            if reader.Read() then
                invalidOp "duplicate row identity"

            Some row

    let private readById<'row> table connection transaction id =
        tryReadById<'row> table connection transaction id
        |> Option.defaultWith (fun () -> invalidOp "selected row disappeared")

    let private readAllById<'row> table (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- RowCodec.selectSql<'row> table + " ORDER BY id;"
        use reader = command.ExecuteReader()
        let rows = ResizeArray<'row>()

        while reader.Read() do
            rows.Add(RowCodec.read<'row> reader)

        List.ofSeq rows

    let private execute (connection: SqliteConnection) transaction sql parameters =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        command.ExecuteNonQuery()

    let private runningAttempt (connection: SqliteConnection) (transaction: SqliteTransaction) operationId number =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            RowCodec.selectSql<AttemptRow> "attempts"
            + " WHERE operation_id = @operation_id AND number = @number AND state = 'running';"

        command.Parameters.AddWithValue("@operation_id", operationId) |> ignore
        command.Parameters.AddWithValue("@number", number) |> ignore
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let attempt = RowCodec.read<AttemptRow> reader

            if reader.Read() then
                invalidOp "duplicate attempt identity"

            Some attempt

    let private stateAfterUnknown =
        function
        | AttemptPolicy.Repeatable -> OperationState.Ready
        | AttemptPolicy.AtMostOnce -> OperationState.Uncertain

    let private validEffectEvent (observation: ObservationRow) =
        function
        | None -> not observation.createsEvent
        | Some(event: EventRow) ->
            observation.createsEvent
            && event.id = observation.id
            && event.kind = EventKind.OperationChange
            && event.state = EventState.Ready

    let private exists (connection: SqliteConnection) (transaction: SqliteTransaction) (sql: string) (parameter: obj) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql
        command.Parameters.AddWithValue("@reference", parameter) |> ignore
        Convert.ToInt64(command.ExecuteScalar()) = 1L

    let private contentReferenceExists
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (reference: ExactContentRef)
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT EXISTS(SELECT 1 FROM content_objects WHERE digest = @digest AND media_type = @media_type AND byte_length = @byte_length);"

        command.Parameters.AddWithValue("@digest", reference |> ExactContentRef.digest |> ContentDigest.toText)
        |> ignore

        command.Parameters.AddWithValue("@media_type", ExactContentRef.mediaType reference)
        |> ignore

        command.Parameters.AddWithValue("@byte_length", ExactContentRef.byteLength reference)
        |> ignore

        Convert.ToInt64(command.ExecuteScalar()) = 1L

    let private contentReferencesExist
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (references: ExactContentRef list)
        =
        references
        |> List.distinct
        |> List.forall (contentReferenceExists connection transaction)

    let private evidenceReferenceExists (connection: SqliteConnection) (transaction: SqliteTransaction) =
        function
        | EvidenceRef.Event id ->
            exists
                connection
                transaction
                "SELECT EXISTS(SELECT 1 FROM events WHERE id = @reference);"
                (EventId.toText id)
        | EvidenceRef.Content digest ->
            exists
                connection
                transaction
                "SELECT EXISTS(SELECT 1 FROM content_objects WHERE digest = @reference);"
                (ContentDigest.toText digest)
        | EvidenceRef.History id ->
            match HistoryId.record id with
            | HistoryRecord.Event eventId ->
                exists
                    connection
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM events WHERE id = @reference AND state = 'settled' AND kind <> 'operation_change');"
                    (EventId.toText eventId)
            | HistoryRecord.Operation operationId ->
                exists
                    connection
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM operations WHERE id = @reference AND kind <> 'model');"
                    (OperationId.toText operationId)
            | HistoryRecord.Observation observationId ->
                exists
                    connection
                    transaction
                    "SELECT EXISTS(SELECT 1 FROM observations x JOIN operations o ON o.id = x.operation_id WHERE x.id = @reference AND o.kind <> 'model' AND x.outcome <> 'notification' AND (x.creates_event = 0 OR EXISTS(SELECT 1 FROM events e WHERE e.id = x.id AND e.state = 'settled')));"
                    (EventId.toText observationId)

    let private evidenceReferencesExist
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (references: EvidenceRef list)
        =
        references
        |> List.distinct
        |> List.forall (evidenceReferenceExists connection transaction)

    let private protect (store: AgentStore) work =
        try
            use connection = openConnection SqliteOpenMode.ReadWrite store.databasePathValue
            use transaction = connection.BeginTransaction()

            match work connection transaction with
            | Error reason -> error store.databasePathValue reason
            | Ok value ->
                transaction.Commit()
                Ok value
        with
        | :? SqliteException as failure when failure.SqliteErrorCode = 19 ->
            error store.databasePathValue AgentStoreFailure.Conflict
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? IOException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? UnauthorizedAccessException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let internal readSnapshot (store: AgentStore) work =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use transaction = connection.BeginTransaction()
            let value = work connection transaction
            transaction.Commit()
            Ok value
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? IOException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? UnauthorizedAccessException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let internal writeTransaction store work = protect store work

    let private createState
        (connection: SqliteConnection)
        (payload: byte[])
        (threads: ThreadRow list)
        (updatedAt: int64)
        =
        use transaction = connection.BeginTransaction()

        insert<StateRow>
            "state"
            connection
            transaction
            { id = "current"
              revision = 0L
              nextPosition = 1L
              nextPublicationPosition = 1L
              lastScheduledKind = None
              eventSchedulePosition = 0L
              eventScheduleCeiling = 0L
              operationSchedulePosition = 0L
              operationScheduleCeiling = 0L
              reminderSchedulePosition = 0L
              reminderScheduleCeiling = 0L
              payload = payload
              updatedAt = updatedAt }

        for thread in threads do
            insert<ThreadRow> "threads" connection transaction thread

        transaction.Commit()

    let private createStore directory payload threads updatedAt =
        match paths directory with
        | Error reason -> error (if isNull directory then "" else directory) reason
        | Ok(root, databasePath, lockPath) ->
            try
                Directory.CreateDirectory root |> ignore

                match acquire lockPath with
                | Error reason -> error databasePath reason
                | Ok ownerLock ->
                    if File.Exists databasePath || Directory.Exists databasePath then
                        ownerLock.Dispose()
                        error databasePath AgentStoreFailure.AlreadyExists
                    else
                        try
                            use connection = openConnection SqliteOpenMode.ReadWriteCreate databasePath
                            TypedSchema.create connection
                            createState connection payload threads updatedAt

                            Ok
                                { databasePathValue = databasePath
                                  ownerLock = ownerLock
                                  contentGate = obj () }
                        with failure ->
                            ownerLock.Dispose()

                            try
                                if File.Exists databasePath then
                                    File.Delete databasePath
                            with _ ->
                                ()

                            error databasePath (AgentStoreFailure.Storage failure.Message)
            with
            | :? IOException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error databasePath (AgentStoreFailure.Storage failure.Message)

    let create directory payload updatedAt =
        createStore directory payload [] updatedAt

    let internal createWithThreads directory payload threads updatedAt =
        createStore directory payload threads updatedAt

    let openExisting directory =
        match paths directory with
        | Error reason -> error (if isNull directory then "" else directory) reason
        | Ok(_, databasePath, lockPath) when not (File.Exists databasePath) ->
            error databasePath AgentStoreFailure.Missing
        | Ok(_, databasePath, lockPath) ->
            match acquire lockPath with
            | Error reason -> error databasePath reason
            | Ok ownerLock ->
                try
                    use connection = openConnection SqliteOpenMode.ReadWrite databasePath

                    match TypedSchema.validate connection with
                    | Error reason ->
                        ownerLock.Dispose()
                        error databasePath (AgentStoreFailure.InvalidSchema reason)
                    | Ok() ->
                        Ok
                            { databasePathValue = databasePath
                              ownerLock = ownerLock
                              contentGate = obj () }
                with
                | :? SqliteException as failure ->
                    ownerLock.Dispose()
                    error databasePath (AgentStoreFailure.Storage failure.Message)
                | :? IOException as failure ->
                    ownerLock.Dispose()
                    error databasePath (AgentStoreFailure.Storage failure.Message)
                | :? UnauthorizedAccessException as failure ->
                    ownerLock.Dispose()
                    error databasePath (AgentStoreFailure.Storage failure.Message)

    let databasePath store = store.databasePathValue

    let internal withContentLock store work = lock store.contentGate work

    [<Literal>]
    let private historyFacts =
        "SELECT 'event' AS category, id, position FROM events WHERE thread_id = @thread_id AND state = 'settled' AND kind <> 'operation_change' AND history_position <= @events_through UNION ALL SELECT 'operation' AS category, id, position FROM operations WHERE thread_id = @thread_id AND kind <> 'model' AND operations.rowid <= @operations_through UNION ALL SELECT 'observation' AS category, observations.id, observations.position FROM observations JOIN operations ON operations.id = observations.operation_id WHERE operations.thread_id = @thread_id AND operations.kind <> 'model' AND observations.outcome <> 'notification' AND observations.rowid <= @observations_through AND (observations.creates_event = 0 OR EXISTS (SELECT 1 FROM events WHERE events.id = observations.id AND events.state = 'settled' AND events.history_position <= @events_through))"

    let private bindHistoryCeiling (command: SqliteCommand) threadId (through: HistoryCeiling) =
        command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
        command.Parameters.AddWithValue("@events_through", through.events) |> ignore

        command.Parameters.AddWithValue("@operations_through", through.operations)
        |> ignore

        command.Parameters.AddWithValue("@observations_through", through.observations)
        |> ignore

    let private historyReference (reader: SqliteDataReader) =
        { category = reader.GetString 0
          id = reader.GetString 1
          position = reader.GetInt64 2 }

    let internal recallSnapshot store =
        readSnapshot store (fun connection transaction ->
            let state = readById<StateRow> "state" connection transaction "current"
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT COALESCE((SELECT MAX(rowid) FROM operations), 0), COALESCE((SELECT MAX(rowid) FROM observations), 0);"

            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                invalidOp "history ceiling query returned no row"

            { state = state
              history =
                { events = state.nextPublicationPosition - 1L
                  operations = reader.GetInt64 0
                  observations = reader.GetInt64 1 } })

    let private readHistoryFact
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (reference: HistoryFactReference)
        =
        match reference.category with
        | "event" ->
            readById<EventRow> "events" connection transaction reference.id
            |> HistoryFact.Event
        | "operation" ->
            readById<OperationRow> "operations" connection transaction reference.id
            |> HistoryFact.Operation
        | "observation" ->
            let observation =
                readById<ObservationRow> "observations" connection transaction reference.id

            let operation =
                readById<OperationRow> "operations" connection transaction observation.operationId

            HistoryFact.Observation(observation, operation)
        | value -> invalidOp ("invalid history fact category " + value)

    let internal historyWindow maximumFacts threadId store =
        if maximumFacts < 0 then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            try
                use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
                use transaction = connection.BeginTransaction()

                let through: HistoryCeiling =
                    { events = Int64.MaxValue
                      operations = Int64.MaxValue
                      observations = Int64.MaxValue }

                use count = connection.CreateCommand()
                count.Transaction <- transaction
                count.CommandText <- "WITH facts AS (" + historyFacts + ") SELECT COUNT(*) FROM facts;"
                bindHistoryCeiling count threadId through
                let total = count.ExecuteScalar() |> Convert.ToInt64

                use latest = connection.CreateCommand()
                latest.Transaction <- transaction

                latest.CommandText <-
                    "WITH facts AS ("
                    + historyFacts
                    + ") SELECT category, id, position FROM facts ORDER BY position DESC, category, id LIMIT @limit;"

                bindHistoryCeiling latest threadId through
                latest.Parameters.AddWithValue("@limit", maximumFacts) |> ignore
                use reader = latest.ExecuteReader()
                let selected = ResizeArray<HistoryFactReference>()

                while reader.Read() do
                    selected.Add(historyReference reader)

                reader.Close()
                let selectedDescending = List.ofSeq selected
                let omittedCount = total - int64 selectedDescending.Length

                let facts =
                    selectedDescending
                    |> List.rev
                    |> List.map (readHistoryFact connection transaction)

                transaction.Commit()

                Ok
                    { facts = facts
                      omittedCount = omittedCount }
            with
            | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure ->
                error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let internal historyRange maximumFacts threadId afterPosition (through: HistoryCeiling) store =
        if
            maximumFacts < 1
            || afterPosition < 0L
            || through.events < 0L
            || through.operations < 0L
            || through.observations < 0L
        then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            try
                use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
                use transaction = connection.BeginTransaction()
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "WITH facts AS ("
                    + historyFacts
                    + ") SELECT category, id, position FROM facts WHERE position > @after ORDER BY position, category, id LIMIT @limit;"

                bindHistoryCeiling command threadId through
                command.Parameters.AddWithValue("@after", afterPosition) |> ignore
                command.Parameters.AddWithValue("@limit", int64 maximumFacts + 1L) |> ignore
                use reader = command.ExecuteReader()
                let selected = ResizeArray<HistoryFactReference>()

                while reader.Read() do
                    selected.Add(historyReference reader)

                reader.Close()
                let hasMore = selected.Count > maximumFacts
                let page = selected |> Seq.truncate maximumFacts |> List.ofSeq

                let facts = page |> List.map (readHistoryFact connection transaction)

                let nextPosition =
                    page
                    |> List.tryLast
                    |> Option.map _.position
                    |> Option.defaultValue afterPosition

                transaction.Commit()

                Ok
                    { facts = facts
                      nextPosition = nextPosition
                      hasMore = hasMore }
            with
            | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure ->
                error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let private reservePositionsIn (connection: SqliteConnection) (transaction: SqliteTransaction) count =
        if count < 1L then
            Error AgentStoreFailure.Conflict
        else
            use read = connection.CreateCommand()
            read.Transaction <- transaction
            read.CommandText <- "SELECT next_position FROM state WHERE id = 'current';"
            let first = read.ExecuteScalar() |> Convert.ToInt64

            if first < 1L || first > Int64.MaxValue - count then
                Error AgentStoreFailure.Conflict
            else
                let updated =
                    execute
                        connection
                        transaction
                        "UPDATE state SET next_position = @next WHERE id = 'current' AND next_position = @first;"
                        [ "@next", box (first + count); "@first", box first ]

                if updated = 1 then
                    Ok first
                else
                    Error AgentStoreFailure.Conflict

    let reservePositions count store =
        protect store (fun connection transaction -> reservePositionsIn connection transaction count)

    let nextPosition store = reservePositions 1L store

    let private reservePublicationPositionIn (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use read = connection.CreateCommand()
        read.Transaction <- transaction
        read.CommandText <- "SELECT next_publication_position FROM state WHERE id = 'current';"
        let position = read.ExecuteScalar() |> Convert.ToInt64

        if position < 1L || position = Int64.MaxValue then
            Error AgentStoreFailure.Conflict
        else
            let updated =
                execute
                    connection
                    transaction
                    "UPDATE state SET next_publication_position = @next WHERE id = 'current' AND next_publication_position = @position;"
                    [ "@next", box (position + 1L); "@position", box position ]

            if updated = 1 then
                Ok position
            else
                Error AgentStoreFailure.Conflict

    let private settleEventIn (connection: SqliteConnection) (transaction: SqliteTransaction) id expectedState =
        if expectedState = EventState.Settled then
            Error AgentStoreFailure.Conflict
        else
            reservePublicationPositionIn connection transaction
            |> Result.bind (fun historyPosition ->
                let updated =
                    execute
                        connection
                        transaction
                        "UPDATE events SET state = 'settled', history_position = @history_position WHERE id = @id AND state = @expected_state AND history_position IS NULL;"
                        [ "@history_position", box historyPosition
                          "@id", box id
                          "@expected_state", box (RowCodec.unionText expectedState) ]

                if updated = 1 then
                    Ok()
                else
                    Error AgentStoreFailure.Conflict)

    let private retainPosition connection transaction position =
        if position < 1L || position = Int64.MaxValue then
            Error AgentStoreFailure.Conflict
        else
            execute
                connection
                transaction
                "UPDATE state SET next_position = MAX(next_position, @next) WHERE id = 'current';"
                [ "@next", box (position + 1L) ]
            |> ignore

            Ok()

    let private retainPositions connection transaction positions =
        positions
        |> List.fold
            (fun retained position ->
                retained
                |> Result.bind (fun () -> retainPosition connection transaction position))
            (Ok())

    let readState store =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()
            command.CommandText <- RowCodec.selectSql<StateRow> "state" + " WHERE id = 'current';"
            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                error store.databasePathValue AgentStoreFailure.Conflict
            else
                let state = RowCodec.read<StateRow> reader

                if reader.Read() then
                    error store.databasePathValue AgentStoreFailure.Conflict
                else
                    Ok state
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let readThread store id =
        readSnapshot store (fun connection transaction -> tryReadById<ThreadRow> "threads" connection transaction id)

    let readThreads store =
        readSnapshot store (fun connection transaction -> readAllById<ThreadRow> "threads" connection transaction)

    let admitThread store maximumThreads (thread: ThreadRow) =
        protect store (fun connection transaction ->
            if maximumThreads < 1 || thread.revision <> 0L then
                Error AgentStoreFailure.Conflict
            else
                use existing = connection.CreateCommand()
                existing.Transaction <- transaction
                existing.CommandText <- RowCodec.selectSql<ThreadRow> "threads" + " WHERE id = @id;"
                existing.Parameters.AddWithValue("@id", thread.id) |> ignore
                use reader = existing.ExecuteReader()

                let current =
                    if reader.Read() then
                        Some(RowCodec.read<ThreadRow> reader)
                    else
                        None

                reader.Close()

                match current with
                | Some row -> Ok(ThreadAdmission.Existing row)
                | None ->
                    use count = connection.CreateCommand()
                    count.Transaction <- transaction
                    count.CommandText <- "SELECT COUNT(*) FROM threads;"

                    if Convert.ToInt64(count.ExecuteScalar()) >= int64 maximumThreads then
                        Ok ThreadAdmission.LimitExceeded
                    else
                        insert<ThreadRow> "threads" connection transaction thread
                        Ok(ThreadAdmission.Created thread))

    let updateThread store id expectedRevision payload =
        protect store (fun connection transaction ->
            let updated =
                execute
                    connection
                    transaction
                    "UPDATE threads SET revision = revision + 1, payload = @payload WHERE id = @id AND revision = @expected_revision;"
                    [ "@id", box id
                      "@expected_revision", box expectedRevision
                      "@payload", box payload ]

            if updated = 1 then
                Ok()
            else
                Error AgentStoreFailure.Conflict)

    let readContentObject store digest =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<ContentObjectRow> "content_objects"
                + " WHERE digest = @digest;"

            command.Parameters.AddWithValue("@digest", digest) |> ignore
            use reader = command.ExecuteReader()

            Ok(
                if reader.Read() then
                    Some(RowCodec.read<ContentObjectRow> reader)
                else
                    None
            )
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let retainContentObject store digest mediaType byteLength createdAt =
        protect store (fun connection transaction ->
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                RowCodec.selectSql<ContentObjectRow> "content_objects"
                + " WHERE digest = @digest;"

            command.Parameters.AddWithValue("@digest", digest) |> ignore
            use reader = command.ExecuteReader()

            let existing =
                if reader.Read() then
                    Some(RowCodec.read<ContentObjectRow> reader)
                else
                    None

            reader.Close()

            match existing with
            | Some value when
                value.digest = digest
                && value.mediaType = mediaType
                && value.byteLength = byteLength
                ->
                Ok value
            | Some _ -> Error AgentStoreFailure.Conflict
            | None ->
                reservePublicationPositionIn connection transaction
                |> Result.map (fun position ->
                    let row: ContentObjectRow =
                        { position = position
                          digest = digest
                          mediaType = mediaType
                          byteLength = byteLength
                          createdAt = createdAt }

                    insert<ContentObjectRow> "content_objects" connection transaction row
                    row))

    let updateState store expectedRevision payload updatedAt =
        protect store (fun connection transaction ->
            let updated =
                execute
                    connection
                    transaction
                    "UPDATE state SET revision = revision + 1, payload = @payload, updated_at = @updated_at WHERE id = 'current' AND revision = @expected_revision;"
                    [ "@payload", box payload
                      "@updated_at", box updatedAt
                      "@expected_revision", box expectedRevision ]

            if updated = 1 then
                Ok()
            else
                Error AgentStoreFailure.Conflict)

    let appendEvent store (event: EventRow) =
        protect store (fun connection transaction ->
            retainPosition connection transaction event.position
            |> Result.bind (fun () ->
                match event.state, event.historyPosition with
                | EventState.Settled, None ->
                    reservePublicationPositionIn connection transaction
                    |> Result.map (fun historyPosition ->
                        { event with
                            historyPosition = Some historyPosition })
                | (EventState.Ready | EventState.Running), None -> Ok event
                | _ -> Error AgentStoreFailure.Conflict)
            |> Result.map (insert<EventRow> "events" connection transaction))

    let private admitEventIn
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        maximumPendingEvents
        id
        threadId
        kind
        source
        payload
        contentReferences
        createdAt
        =
        let payloadDigest = PayloadDigest.compute payload
        use existingCommand = connection.CreateCommand()
        existingCommand.Transaction <- transaction
        existingCommand.CommandText <- RowCodec.selectSql<EventRow> "events" + " WHERE id = @id;"
        existingCommand.Parameters.AddWithValue("@id", id) |> ignore
        use reader = existingCommand.ExecuteReader()

        let existing =
            if reader.Read() then
                Some(RowCodec.read<EventRow> reader)
            else
                None

        let duplicate = reader.Read()
        reader.Close()

        match existing with
        | _ when duplicate -> Error AgentStoreFailure.Conflict
        | Some event when
            event.threadId = threadId
            && event.kind = kind
            && event.source.AsSpan().SequenceEqual((source: byte[]).AsSpan())
            && event.payloadDigest = payloadDigest
            ->
            Ok { event = event; created = false }
        | Some _ -> Error AgentStoreFailure.Conflict
        | None ->
            let pendingLimit =
                maximumPendingEvents
                |> Option.bind (fun maximum ->
                    use command = connection.CreateCommand()
                    command.Transaction <- transaction
                    command.CommandText <- "SELECT COUNT(*) FROM events WHERE state <> 'settled';"
                    let pending = command.ExecuteScalar() |> Convert.ToInt64

                    if pending >= int64 maximum then
                        Some AgentWorkLimit.PendingEvents
                    else
                        None)

            match pendingLimit with
            | Some limit -> Error(AgentStoreFailure.LimitExceeded limit)
            | None ->
                if not (contentReferencesExist connection transaction contentReferences) then
                    Error AgentStoreFailure.InvalidReference
                else
                    use positionCommand = connection.CreateCommand()
                    positionCommand.Transaction <- transaction
                    positionCommand.CommandText <- "SELECT next_position FROM state WHERE id = 'current';"
                    let position = positionCommand.ExecuteScalar() |> Convert.ToInt64

                    if position < 1L || position = Int64.MaxValue then
                        Error AgentStoreFailure.Conflict
                    else
                        let updated =
                            execute
                                connection
                                transaction
                                "UPDATE state SET next_position = @next WHERE id = 'current' AND next_position = @position;"
                                [ "@next", box (position + 1L); "@position", box position ]

                        if updated <> 1 then
                            Error AgentStoreFailure.Conflict
                        else
                            let event: EventRow =
                                { id = id
                                  position = position
                                  historyPosition = None
                                  threadId = threadId
                                  kind = kind
                                  source = source
                                  payloadDigest = payloadDigest
                                  payload = payload
                                  detailAvailable = true
                                  state = EventState.Ready
                                  createdAt = createdAt }

                            insert<EventRow> "events" connection transaction event
                            Ok { event = event; created = true }

    let admitEvent limits store id threadId kind source payload contentReferences createdAt =
        protect store (fun connection transaction ->
            admitEventIn
                connection
                transaction
                (Some(AgentWorkLimits.maximumPendingEvents limits))
                id
                threadId
                kind
                source
                payload
                contentReferences
                createdAt)

    let admitDerivedEvent store id threadId kind source payload contentReferences createdAt =
        protect store (fun connection transaction ->
            admitEventIn connection transaction None id threadId kind source payload contentReferences createdAt)

    let admitExternalEvent limits directory id threadId kind source payload contentReferences createdAt =
        match paths directory with
        | Error reason -> error (if isNull directory then "" else directory) reason
        | Ok(_, databasePath, _) when not (File.Exists databasePath) -> error databasePath AgentStoreFailure.Missing
        | Ok(_, databasePath, _) ->
            try
                use connection = openConnection SqliteOpenMode.ReadWrite databasePath

                match TypedSchema.validate connection with
                | Error reason -> error databasePath (AgentStoreFailure.InvalidSchema reason)
                | Ok() ->
                    use transaction = connection.BeginTransaction()

                    match
                        admitEventIn
                            connection
                            transaction
                            (Some(AgentWorkLimits.maximumPendingEvents limits))
                            id
                            threadId
                            kind
                            source
                            payload
                            contentReferences
                            createdAt
                    with
                    | Error reason -> error databasePath reason
                    | Ok value ->
                        transaction.Commit()
                        Ok value
            with
            | :? SqliteException as failure when failure.SqliteErrorCode = 19 ->
                error databasePath AgentStoreFailure.Conflict
            | :? SqliteException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? IOException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)

    let readExternalState directory =
        match paths directory with
        | Error reason -> error (if isNull directory then "" else directory) reason
        | Ok(_, databasePath, _) when not (File.Exists databasePath) -> error databasePath AgentStoreFailure.Missing
        | Ok(_, databasePath, _) ->
            try
                use connection = openConnection SqliteOpenMode.ReadOnly databasePath

                match TypedSchema.validate connection with
                | Error reason -> error databasePath (AgentStoreFailure.InvalidSchema reason)
                | Ok() ->
                    use command = connection.CreateCommand()
                    command.CommandText <- RowCodec.selectSql<StateRow> "state" + " WHERE id = 'current';"
                    use reader = command.ExecuteReader()

                    if not (reader.Read()) then
                        error databasePath AgentStoreFailure.Conflict
                    else
                        let state = RowCodec.read<StateRow> reader

                        if reader.Read() then
                            error databasePath AgentStoreFailure.Conflict
                        else
                            Ok state
            with
            | :? SqliteException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? IOException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)

    let private scheduledKinds =
        [ ScheduledWorkKind.Event
          ScheduledWorkKind.Operation
          ScheduledWorkKind.Reminder ]

    let private kindsAfter =
        function
        | None -> scheduledKinds
        | Some last ->
            let index = scheduledKinds |> List.findIndex ((=) last)

            scheduledKinds[index + 1 ..] @ scheduledKinds[..index]

    let private scheduleCursor (state: StateRow) =
        function
        | ScheduledWorkKind.Event -> state.eventSchedulePosition, state.eventScheduleCeiling
        | ScheduledWorkKind.Operation -> state.operationSchedulePosition, state.operationScheduleCeiling
        | ScheduledWorkKind.Reminder -> state.reminderSchedulePosition, state.reminderScheduleCeiling

    let private excludedThreadParameters threadIds =
        threadIds
        |> List.distinct
        |> List.sort
        |> List.mapi (fun index value -> "@excluded_thread_" + index.ToString(CultureInfo.InvariantCulture), value)

    let private excludedThreadClause parameters =
        match parameters with
        | [] -> ""
        | values -> " AND thread_id NOT IN (" + (values |> List.map fst |> String.concat ", ") + ")"

    let private scheduledCandidate
        kind
        cursor
        ceiling
        threadId
        excludedThreadIds
        now
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        =
        let table, predicate =
            match kind with
            | ScheduledWorkKind.Event -> "events", "state = 'ready'"
            | ScheduledWorkKind.Operation -> "operations", "state = 'ready'"
            | ScheduledWorkKind.Reminder -> "operations", "state = 'waiting' AND due_at <= @now"

        let excludedParameters = excludedThreadParameters excludedThreadIds
        let excludedClause = excludedThreadClause excludedParameters

        let query range =
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT id, position, MAX(position) OVER () FROM "
                + table
                + " WHERE "
                + predicate
                + " AND (@thread_id IS NULL OR thread_id = @thread_id)"
                + excludedClause
                + range
                + " ORDER BY position, id LIMIT 1;"

            command.Parameters.AddWithValue("@now", now) |> ignore

            command.Parameters.AddWithValue(
                "@thread_id",
                threadId |> Option.map box |> Option.defaultValue (box DBNull.Value)
            )
            |> ignore

            command.Parameters.AddWithValue("@cursor", cursor) |> ignore
            command.Parameters.AddWithValue("@ceiling", ceiling) |> ignore

            for name, value in excludedParameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                None
            else
                let value = reader.GetString 0, reader.GetInt64 1, reader.GetInt64 2

                if reader.Read() then
                    invalidOp "scheduled work identity is duplicated"

                Some value

        if ceiling = 0L then
            query ""
        else
            match query " AND position > @cursor AND position <= @ceiling" with
            | Some(id, position, _) -> Some(id, position, ceiling)
            | None -> query ""

    let private updateScheduleCursor
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (state: StateRow)
        kind
        position
        ceiling
        =
        let next =
            match kind with
            | ScheduledWorkKind.Event ->
                { state with
                    lastScheduledKind = Some kind
                    eventSchedulePosition = position
                    eventScheduleCeiling = ceiling }
            | ScheduledWorkKind.Operation ->
                { state with
                    lastScheduledKind = Some kind
                    operationSchedulePosition = position
                    operationScheduleCeiling = ceiling }
            | ScheduledWorkKind.Reminder ->
                { state with
                    lastScheduledKind = Some kind
                    reminderSchedulePosition = position
                    reminderScheduleCeiling = ceiling }

        execute
            connection
            transaction
            "UPDATE state SET last_scheduled_kind = @kind, event_schedule_position = @event_position, event_schedule_ceiling = @event_ceiling, operation_schedule_position = @operation_position, operation_schedule_ceiling = @operation_ceiling, reminder_schedule_position = @reminder_position, reminder_schedule_ceiling = @reminder_ceiling WHERE id = 'current';"
            [ "@kind", box (RowCodec.unionText kind)
              "@event_position", box next.eventSchedulePosition
              "@event_ceiling", box next.eventScheduleCeiling
              "@operation_position", box next.operationSchedulePosition
              "@operation_ceiling", box next.operationScheduleCeiling
              "@reminder_position", box next.reminderSchedulePosition
              "@reminder_ceiling", box next.reminderScheduleCeiling ]

    let private claimNextWorkIn threadId excludedThreadIds now store =
        protect store (fun connection transaction ->
            let state = readById<StateRow> "state" connection transaction "current"

            let rec choose =
                function
                | [] -> None
                | kind :: tail ->
                    let cursor, ceiling = scheduleCursor state kind

                    match
                        scheduledCandidate kind cursor ceiling threadId excludedThreadIds now connection transaction
                    with
                    | Some(id, position, nextCeiling) -> Some(kind, id, position, nextCeiling)
                    | None -> choose tail

            match choose (kindsAfter state.lastScheduledKind) with
            | None -> Ok None
            | Some(kind, id, position, ceiling) ->
                if updateScheduleCursor connection transaction state kind position ceiling <> 1 then
                    Error AgentStoreFailure.Conflict
                else
                    let work =
                        match kind with
                        | ScheduledWorkKind.Event ->
                            readById<EventRow> "events" connection transaction id |> AgentWork.Event
                        | ScheduledWorkKind.Operation
                        | ScheduledWorkKind.Reminder ->
                            readById<OperationRow> "operations" connection transaction id
                            |> AgentWork.Operation

                    Ok(Some work))

    let internal claimNextWork store (now: int64) = claimNextWorkIn None [] now store

    let internal claimNextWorkExcluding store excludedThreadIds (now: int64) =
        claimNextWorkIn None excludedThreadIds now store

    let internal claimNextWorkInThread store (threadId: string) (now: int64) =
        claimNextWorkIn (Some threadId) [] now store

    let internal claimNextEffectInThread store (threadId: string) (now: int64) =
        protect store (fun connection transaction ->
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                RowCodec.selectSql<OperationRow> "operations"
                + " WHERE thread_id = @thread_id AND kind <> 'model' AND (state = 'ready' OR (state = 'waiting' AND due_at <= @now)) ORDER BY position, id LIMIT 1;"

            command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
            command.Parameters.AddWithValue("@now", now) |> ignore
            use reader = command.ExecuteReader()

            Ok(
                if reader.Read() then
                    Some(AgentWork.Operation(RowCodec.read<OperationRow> reader))
                else
                    None
            ))

    let nextReadyEvent store =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<EventRow> "events"
                + " WHERE state = 'ready' ORDER BY position LIMIT 1;"

            use reader = command.ExecuteReader()

            Ok(
                if reader.Read() then
                    Some(RowCodec.read<EventRow> reader)
                else
                    None
            )
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let nextReadyEventInThread store threadId =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<EventRow> "events"
                + " WHERE state = 'ready' AND thread_id = @thread_id ORDER BY position LIMIT 1;"

            command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
            use reader = command.ExecuteReader()

            Ok(
                if reader.Read() then
                    Some(RowCodec.read<EventRow> reader)
                else
                    None
            )
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let readEvent store (id: string) =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()
            command.CommandText <- RowCodec.selectSql<EventRow> "events" + " WHERE id = @id;"
            command.Parameters.AddWithValue("@id", id) |> ignore
            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                error store.databasePathValue AgentStoreFailure.Missing
            else
                let event = RowCodec.read<EventRow> reader

                if reader.Read() then
                    error store.databasePathValue AgentStoreFailure.Conflict
                else
                    Ok event
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let tryReadEvent store id =
        match readEvent store id with
        | Ok event -> Ok(Some event)
        | Error { reason = AgentStoreFailure.Missing } -> Ok None
        | Error failure -> Error failure

    let appendOperation store (operation: OperationRow) =
        protect store (fun connection transaction ->
            retainPosition connection transaction operation.position
            |> Result.map (fun () -> insert<OperationRow> "operations" connection transaction operation))

    let nextReadyOperation store =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<OperationRow> "operations"
                + " WHERE state = 'ready' ORDER BY position LIMIT 1;"

            use reader = command.ExecuteReader()

            Ok(
                if reader.Read() then
                    Some(RowCodec.read<OperationRow> reader)
                else
                    None
            )
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let nextReadyOperationInThread store threadId =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<OperationRow> "operations"
                + " WHERE state = 'ready' AND thread_id = @thread_id ORDER BY position LIMIT 1;"

            command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
            use reader = command.ExecuteReader()

            Ok(
                if reader.Read() then
                    Some(RowCodec.read<OperationRow> reader)
                else
                    None
            )
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let nextDueOperation store now =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<OperationRow> "operations"
                + " WHERE state = 'waiting' AND due_at <= @now ORDER BY due_at, position LIMIT 1;"

            command.Parameters.AddWithValue("@now", now) |> ignore
            use reader = command.ExecuteReader()

            Ok(
                if reader.Read() then
                    Some(RowCodec.read<OperationRow> reader)
                else
                    None
            )
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let nextDueOperationInThread store threadId now =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<OperationRow> "operations"
                + " WHERE state = 'waiting' AND due_at <= @now AND thread_id = @thread_id ORDER BY due_at, position LIMIT 1;"

            command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
            command.Parameters.AddWithValue("@now", now) |> ignore
            use reader = command.ExecuteReader()

            Ok(
                if reader.Read() then
                    Some(RowCodec.read<OperationRow> reader)
                else
                    None
            )
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let operationIdsByAdapter maximumItems adapter store =
        if maximumItems < 0 || String.IsNullOrWhiteSpace adapter then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            try
                use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
                use command = connection.CreateCommand()

                command.CommandText <-
                    "SELECT operation_id FROM attempts WHERE adapter = @adapter GROUP BY operation_id ORDER BY MIN(started_at), operation_id LIMIT @limit;"

                command.Parameters.AddWithValue("@adapter", adapter) |> ignore
                command.Parameters.AddWithValue("@limit", maximumItems) |> ignore
                use reader = command.ExecuteReader()
                let values = ResizeArray<string>()

                while reader.Read() do
                    values.Add(reader.GetString 0)

                Ok(List.ofSeq values)
            with
            | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure ->
                error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let threadsByFirstEventAdapter maximumItems adapter store =
        if maximumItems < 0 || String.IsNullOrWhiteSpace adapter then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            try
                use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
                use command = connection.CreateCommand()

                command.CommandText <-
                    "SELECT events.thread_id, events.source FROM events JOIN (SELECT thread_id, MIN(position) AS first_position FROM events GROUP BY thread_id) first_events ON first_events.thread_id = events.thread_id AND first_events.first_position = events.position ORDER BY events.thread_id LIMIT @limit;"

                command.Parameters.AddWithValue("@limit", int64 maximumItems + 1L) |> ignore

                use reader = command.ExecuteReader()
                let rows = ResizeArray<string * byte[]>()

                while reader.Read() do
                    rows.Add(reader.GetString 0, reader.GetFieldValue<byte[]>(1))

                reader.Close()

                if rows.Count > maximumItems then
                    error store.databasePathValue AgentStoreFailure.Conflict
                else
                    rows
                    |> Seq.fold
                        (fun result (threadId, encodedSource) ->
                            result
                            |> Result.bind (fun threads ->
                                Codec.decode<EventSource> encodedSource
                                |> Result.mapError (fun failure ->
                                    { databasePath = store.databasePathValue
                                      reason = AgentStoreFailure.InvalidSchema failure })
                                |> Result.map (fun source ->
                                    if
                                        String.Equals(EventSource.adapter source, adapter, StringComparison.Ordinal)
                                    then
                                        (threadId, source) :: threads
                                    else
                                        threads)))
                        (Ok [])
                    |> Result.map List.rev
            with
            | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure ->
                error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let bindOperationSubject store operationId subjectId =
        if String.IsNullOrWhiteSpace operationId || String.IsNullOrWhiteSpace subjectId then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            protect store (fun connection transaction ->
                let updated =
                    execute
                        connection
                        transaction
                        "UPDATE operations SET subject_id = @subject_id WHERE id = @operation_id AND (subject_id IS NULL OR subject_id = @subject_id);"
                        [ "@subject_id", box subjectId; "@operation_id", box operationId ]

                if updated = 1 then
                    Ok()
                else
                    Error AgentStoreFailure.Conflict)

    let unresolvedOperationIdsByAdapter adapter store =
        if String.IsNullOrWhiteSpace adapter then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            try
                use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
                use command = connection.CreateCommand()

                command.CommandText <-
                    "SELECT o.id FROM operations o WHERE o.subject_id IS NOT NULL AND EXISTS (SELECT 1 FROM attempts a WHERE a.operation_id = o.id AND a.adapter = @adapter) AND NOT EXISTS (SELECT 1 FROM events e WHERE e.id = o.subject_id) ORDER BY o.created_at, o.id;"

                command.Parameters.AddWithValue("@adapter", adapter) |> ignore
                use reader = command.ExecuteReader()
                let values = ResizeArray<string>()

                while reader.Read() do
                    values.Add(reader.GetString 0)

                Ok(List.ofSeq values)
            with
            | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure ->
                error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let private nextDueAtIn excludedThreadIds store =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            let excludedParameters = excludedThreadParameters excludedThreadIds
            let excludedClause = excludedThreadClause excludedParameters

            command.CommandText <-
                "SELECT MIN(due_at) FROM operations WHERE state = 'waiting'"
                + excludedClause
                + ";"

            for name, value in excludedParameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            let value = command.ExecuteScalar()

            Ok(
                if isNull value || Convert.IsDBNull value then
                    None
                else
                    Some(Convert.ToInt64 value)
            )
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let nextDueAt store = nextDueAtIn [] store

    let nextDueAtExcluding excludedThreadIds store = nextDueAtIn excludedThreadIds store

    let closeThreadModelWork store threadId updatedAt =
        if String.IsNullOrWhiteSpace threadId then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            protect store (fun connection transaction ->
                use invalid = connection.CreateCommand()
                invalid.Transaction <- transaction

                invalid.CommandText <-
                    "SELECT EXISTS(SELECT 1 FROM operations WHERE thread_id = @thread_id AND state = 'running') OR EXISTS(SELECT 1 FROM attempts JOIN operations ON operations.id = attempts.operation_id WHERE operations.thread_id = @thread_id AND attempts.state = 'running') OR EXISTS(SELECT 1 FROM operations WHERE thread_id = @thread_id AND kind = 'model' AND state NOT IN ('ready', 'settled'));"

                invalid.Parameters.AddWithValue("@thread_id", threadId) |> ignore

                if Convert.ToInt64(invalid.ExecuteScalar()) = 1L then
                    Error AgentStoreFailure.Conflict
                else
                    use pending = connection.CreateCommand()
                    pending.Transaction <- transaction

                    pending.CommandText <-
                        "SELECT id, state FROM events WHERE thread_id = @thread_id AND state IN ('ready', 'running') ORDER BY position;"

                    pending.Parameters.AddWithValue("@thread_id", threadId) |> ignore
                    use reader = pending.ExecuteReader()
                    let pendingEvents = ResizeArray<string * EventState>()

                    while reader.Read() do
                        pendingEvents.Add(
                            reader.GetString 0,
                            match reader.GetString 1 with
                            | "ready" -> EventState.Ready
                            | "running" -> EventState.Running
                            | value -> invalidOp ("invalid pending event state " + value)
                        )

                    reader.Close()

                    let models =
                        execute
                            connection
                            transaction
                            "UPDATE operations SET state = 'settled', updated_at = @updated_at WHERE thread_id = @thread_id AND kind = 'model' AND state = 'ready';"
                            [ "@updated_at", box updatedAt; "@thread_id", box threadId ]

                    pendingEvents
                    |> Seq.fold
                        (fun result (id, state) ->
                            result
                            |> Result.bind (fun count ->
                                settleEventIn connection transaction id state
                                |> Result.map (fun () -> count + 1)))
                        (Ok 0)
                    |> Result.map (fun events -> models + events))

    let hasEffectWorkInThread store threadId now =
        if String.IsNullOrWhiteSpace threadId then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            try
                use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
                use command = connection.CreateCommand()

                command.CommandText <-
                    "SELECT EXISTS(SELECT 1 FROM operations WHERE thread_id = @thread_id AND kind <> 'model' AND (state = 'ready' OR (state = 'waiting' AND due_at <= @now)));"

                command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
                command.Parameters.AddWithValue("@now", now) |> ignore
                Ok(Convert.ToInt64(command.ExecuteScalar()) = 1L)
            with
            | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure ->
                error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let threadNeedsTerminalCleanup store threadId =
        if String.IsNullOrWhiteSpace threadId then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            try
                use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
                use command = connection.CreateCommand()

                command.CommandText <-
                    "SELECT EXISTS(SELECT 1 FROM events WHERE thread_id = @thread_id AND state <> 'settled') OR EXISTS(SELECT 1 FROM operations WHERE thread_id = @thread_id AND kind = 'model' AND state <> 'settled') OR EXISTS(SELECT 1 FROM operations WHERE thread_id = @thread_id AND kind <> 'model' AND state IN ('ready', 'running', 'waiting'));"

                command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
                Ok(Convert.ToInt64(command.ExecuteScalar()) = 1L)
            with
            | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
            | :? InvalidOperationException as failure ->
                error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let hasWaitingReminder store reminderId =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT EXISTS(SELECT 1 FROM operations WHERE subject_id = @id AND kind = 'schedule_reminder' AND state = 'waiting');"

            command.Parameters.AddWithValue("@id", reminderId) |> ignore
            Ok(Convert.ToInt64(command.ExecuteScalar()) = 1L)
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let private decisionLimitIn
        limits
        canceledReminders
        addedActiveOperations
        addedReminders
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        =
        let count condition =
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- "SELECT COUNT(*) FROM operations WHERE " + condition + ";"
            command.ExecuteScalar() |> Convert.ToInt64

        let active = count "kind <> 'model' AND state <> 'settled'"
        let reminders = count "kind = 'schedule_reminder' AND state = 'waiting'"
        let canceled = int64 canceledReminders

        let exceeds maximum current removed added =
            let maximum = int64 maximum
            let added = int64 added

            current < removed || added > maximum || current - removed > maximum - added

        if exceeds (AgentWorkLimits.maximumReminders limits) reminders canceled addedReminders then
            Some AgentWorkLimit.Reminders
        elif exceeds (AgentWorkLimits.maximumActiveOperations limits) active canceled addedActiveOperations then
            Some AgentWorkLimit.ActiveOperations
        else
            None

    let decisionLimit limits canceledReminders addedActiveOperations addedReminders store =
        if canceledReminders < 0 || addedActiveOperations < 0 || addedReminders < 0 then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            readSnapshot store (decisionLimitIn limits canceledReminders addedActiveOperations addedReminders)

    let beginModel store eventId (operation: OperationRow) =
        protect store (fun connection transaction ->
            let claimed =
                execute
                    connection
                    transaction
                    "UPDATE events SET state = 'running' WHERE id = @id AND state = 'ready';"
                    [ "@id", box eventId ]

            if
                claimed <> 1
                || operation.state <> OperationState.Ready
                || operation.eventId <> eventId
                || operation.parentId.IsSome
            then
                Error AgentStoreFailure.Conflict
            else
                retainPosition connection transaction operation.position
                |> Result.map (fun () -> insert<OperationRow> "operations" connection transaction operation))

    let internal discardStaleModel store eventId modelId updatedAt =
        protect store (fun connection transaction ->
            let modelUpdated =
                execute
                    connection
                    transaction
                    "UPDATE operations SET state = 'settled', updated_at = @updated_at WHERE id = @id AND kind = 'model' AND state = 'ready';"
                    [ "@updated_at", box updatedAt; "@id", box modelId ]

            let eventUpdated =
                execute
                    connection
                    transaction
                    "UPDATE events SET state = 'ready' WHERE id = @id AND state = 'running';"
                    [ "@id", box eventId ]

            if modelUpdated = 1 && eventUpdated = 1 then
                Ok()
            else
                Error AgentStoreFailure.Conflict)

    let private orderedEffects eventId modelId (effects: OperationRow list) =
        effects
        |> List.mapi (fun index effect ->
            effect.eventId = eventId
            && effect.parentId = Some modelId
            && effect.parentPosition = Some(int64 index))
        |> List.forall id

    let internal commitDecision
        store
        limits
        decisionBlocker
        eventId
        modelId
        expectedStateRevision
        statePayload
        threadId
        expectedThreadRevision
        threadPayload
        updatedAt
        (modelObservation: ObservationRow)
        (effects: OperationRow list)
        (continuation: EventRow option)
        (canceledOperations: string list)
        (contentReferences: ExactContentRef list)
        (evidenceReferences: EvidenceRef list)
        =
        protect store (fun connection transaction ->
            match modelObservation.attemptNumber with
            | Some attemptNumber when
                modelObservation.operationId = modelId
                && modelObservation.outcome = ObservationOutcome.Returned
                && not modelObservation.createsEvent
                && orderedEffects eventId modelId effects
                ->
                use revision = connection.CreateCommand()
                revision.Transaction <- transaction
                revision.CommandText <- "SELECT revision FROM state WHERE id = 'current';"
                let currentRevision = revision.ExecuteScalar() |> Convert.ToInt64

                use threadRevision = connection.CreateCommand()
                threadRevision.Transaction <- transaction
                threadRevision.CommandText <- "SELECT revision FROM threads WHERE id = @id;"
                threadRevision.Parameters.AddWithValue("@id", threadId) |> ignore

                let currentThreadRevision =
                    threadRevision.ExecuteScalar() |> Option.ofObj |> Option.map Convert.ToInt64

                let distinctCancellations = canceledOperations |> List.distinct

                let decisionIsBlocked =
                    decisionBlocker
                    |> Option.exists (fun blockerId ->
                        use command = connection.CreateCommand()
                        command.Transaction <- transaction
                        command.CommandText <- "SELECT EXISTS(SELECT 1 FROM events WHERE id = @id);"
                        command.Parameters.AddWithValue("@id", blockerId) |> ignore
                        Convert.ToInt64(command.ExecuteScalar()) = 1L)

                let cancellationsRemainActive =
                    distinctCancellations.Length = canceledOperations.Length
                    && (distinctCancellations
                        |> List.forall (fun reminderId ->
                            use command = connection.CreateCommand()
                            command.Transaction <- transaction

                            command.CommandText <-
                                "SELECT EXISTS(SELECT 1 FROM operations WHERE subject_id = @id AND kind = 'schedule_reminder' AND state = 'waiting');"

                            command.Parameters.AddWithValue("@id", reminderId) |> ignore
                            Convert.ToInt64(command.ExecuteScalar()) = 1L))

                let addedActiveOperations =
                    effects
                    |> List.filter (fun effect ->
                        effect.kind <> OperationKind.Model && effect.state <> OperationState.Settled)
                    |> List.length

                let addedReminders =
                    effects
                    |> List.filter (fun effect ->
                        effect.kind = OperationKind.ScheduleReminder
                        && effect.state = OperationState.Waiting)
                    |> List.length

                if decisionIsBlocked then
                    Ok(DecisionCommitResult.Rejected DecisionCommitRejection.DecisionBlocked)
                elif expectedStateRevision |> Option.exists ((<>) currentRevision) then
                    Ok(DecisionCommitResult.Rejected DecisionCommitRejection.StateChanged)
                elif currentThreadRevision <> Some expectedThreadRevision then
                    Ok(DecisionCommitResult.Rejected DecisionCommitRejection.ThreadChanged)
                elif not cancellationsRemainActive then
                    Ok(DecisionCommitResult.Rejected DecisionCommitRejection.ReminderChanged)
                elif
                    not (contentReferencesExist connection transaction contentReferences)
                    || not (evidenceReferencesExist connection transaction evidenceReferences)
                then
                    Ok(DecisionCommitResult.Rejected DecisionCommitRejection.InvalidReference)
                else
                    match
                        decisionLimitIn
                            limits
                            distinctCancellations.Length
                            addedActiveOperations
                            addedReminders
                            connection
                            transaction
                    with
                    | Some limit -> Ok(DecisionCommitResult.Rejected(DecisionCommitRejection.WorkLimit limit))
                    | None ->
                        let attemptUpdated =
                            execute
                                connection
                                transaction
                                "UPDATE attempts SET state = 'returned', completed_at = @completed_at WHERE operation_id = @operation_id AND number = @number AND state = 'running';"
                                [ "@completed_at", box updatedAt
                                  "@operation_id", box modelId
                                  "@number", box attemptNumber ]

                        let stateUpdated =
                            match statePayload, expectedStateRevision with
                            | None, _ -> 1
                            | Some payload, Some expectedRevision ->
                                execute
                                    connection
                                    transaction
                                    "UPDATE state SET revision = revision + 1, payload = @payload, updated_at = @updated_at WHERE id = 'current' AND revision = @expected_revision;"
                                    [ "@payload", box payload
                                      "@updated_at", box updatedAt
                                      "@expected_revision", box expectedRevision ]
                            | Some _, None -> 0

                        let threadUpdated =
                            execute
                                connection
                                transaction
                                "UPDATE threads SET revision = revision + 1, payload = @payload WHERE id = @id AND revision = @expected_revision;"
                                [ "@payload", box threadPayload
                                  "@id", box threadId
                                  "@expected_revision", box expectedThreadRevision ]

                        let eventSettled = settleEventIn connection transaction eventId EventState.Running

                        let modelUpdated =
                            execute
                                connection
                                transaction
                                "UPDATE operations SET state = 'settled', updated_at = @updated_at WHERE id = @id AND state = 'running';"
                                [ "@id", box modelId; "@updated_at", box updatedAt ]

                        match eventSettled with
                        | Error reason -> Error reason
                        | Ok() when
                            attemptUpdated <> 1
                            || stateUpdated <> 1
                            || threadUpdated <> 1
                            || modelUpdated <> 1
                            ->
                            Error AgentStoreFailure.Conflict
                        | Ok() ->
                            let positions =
                                modelObservation.position
                                :: ((effects |> List.map _.position)
                                    @ (continuation
                                       |> Option.map (fun event -> [ event.position ])
                                       |> Option.defaultValue []))

                            retainPositions connection transaction positions
                            |> Result.bind (fun () ->
                                insert<ObservationRow> "observations" connection transaction modelObservation

                                for effect in effects do
                                    insert<OperationRow> "operations" connection transaction effect

                                let mutable canceled = true

                                for operationId in distinctCancellations do
                                    let updated =
                                        execute
                                            connection
                                            transaction
                                            "UPDATE operations SET state = 'settled', due_at = NULL, updated_at = @updated_at WHERE subject_id = @id AND kind = 'schedule_reminder' AND state = 'waiting';"
                                            [ "@updated_at", box updatedAt; "@id", box operationId ]

                                    canceled <- canceled && updated = 1

                                if not canceled then
                                    Error AgentStoreFailure.Conflict
                                else
                                    continuation |> Option.iter (insert<EventRow> "events" connection transaction)

                                    Ok DecisionCommitResult.Committed)
            | _ -> Error AgentStoreFailure.Conflict)

    let recordModelObservation store eventId completedAt (observation: ObservationRow) =
        protect store (fun connection transaction ->
            match observation.attemptNumber with
            | Some attemptNumber when not observation.createsEvent ->
                let states =
                    runningAttempt connection transaction observation.operationId attemptNumber
                    |> Option.bind (fun attempt ->
                        match observation.outcome with
                        | ObservationOutcome.Refused ->
                            Some(AttemptState.Returned, OperationState.Settled, EventState.Ready)
                        | ObservationOutcome.Failed ->
                            Some(AttemptState.Failed, OperationState.Settled, EventState.Ready)
                        | ObservationOutcome.Unknown ->
                            Some(AttemptState.Unknown, stateAfterUnknown attempt.policy, EventState.Running)
                        | _ -> None)

                match states with
                | None -> Error AgentStoreFailure.Conflict
                | Some(attemptState, operationState, eventState) ->
                    let attemptUpdated =
                        execute
                            connection
                            transaction
                            "UPDATE attempts SET state = @state, completed_at = @completed_at WHERE operation_id = @operation_id AND number = @number AND state = 'running';"
                            [ "@state", box (RowCodec.unionText attemptState)
                              "@completed_at", box completedAt
                              "@operation_id", box observation.operationId
                              "@number", box attemptNumber ]

                    let operationUpdated =
                        execute
                            connection
                            transaction
                            "UPDATE operations SET state = @state, updated_at = @completed_at WHERE id = @operation_id AND event_id = @event_id AND kind = 'model' AND state = 'running';"
                            [ "@state", box (RowCodec.unionText operationState)
                              "@completed_at", box completedAt
                              "@operation_id", box observation.operationId
                              "@event_id", box eventId ]

                    let eventUpdated =
                        execute
                            connection
                            transaction
                            "UPDATE events SET state = @state WHERE id = @event_id AND state = 'running';"
                            [ "@state", box (RowCodec.unionText eventState); "@event_id", box eventId ]

                    if attemptUpdated <> 1 || operationUpdated <> 1 || eventUpdated <> 1 then
                        Error AgentStoreFailure.Conflict
                    else
                        retainPosition connection transaction observation.position
                        |> Result.map (fun () ->
                            insert<ObservationRow> "observations" connection transaction observation)
            | _ -> Error AgentStoreFailure.Conflict)

    let readOperation store (id: string) =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()
            command.CommandText <- RowCodec.selectSql<OperationRow> "operations" + " WHERE id = @id;"
            command.Parameters.AddWithValue("@id", id) |> ignore
            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                error store.databasePathValue AgentStoreFailure.Missing
            else
                let operation = RowCodec.read<OperationRow> reader

                if reader.Read() then
                    error store.databasePathValue AgentStoreFailure.Conflict
                else
                    Ok operation
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let attemptsByOperation store (operationId: string) =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<AttemptRow> "attempts"
                + " WHERE operation_id = @operation_id ORDER BY number;"

            command.Parameters.AddWithValue("@operation_id", operationId) |> ignore
            use reader = command.ExecuteReader()
            let rows = ResizeArray<AttemptRow>()

            while reader.Read() do
                rows.Add(RowCodec.read<AttemptRow> reader)

            Ok(List.ofSeq rows)
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let runningAttempts store =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<AttemptRow> "attempts"
                + " WHERE state = 'running' ORDER BY started_at, operation_id, number;"

            use reader = command.ExecuteReader()
            let rows = ResizeArray<AttemptRow>()

            while reader.Read() do
                rows.Add(RowCodec.read<AttemptRow> reader)

            Ok(List.ofSeq rows)
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let uncertainAttempts store =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                RowCodec.selectSql<AttemptRow> "attempts"
                + " WHERE state = 'unknown' AND EXISTS (SELECT 1 FROM operations WHERE operations.id = attempts.operation_id AND operations.state = 'uncertain') AND number = (SELECT MAX(latest.number) FROM attempts latest WHERE latest.operation_id = attempts.operation_id) ORDER BY started_at, operation_id;"

            use reader = command.ExecuteReader()
            let rows = ResizeArray<AttemptRow>()

            while reader.Read() do
                rows.Add(RowCodec.read<AttemptRow> reader)

            Ok(List.ofSeq rows)
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let startAttempt store (attempt: AttemptRow) =
        protect store (fun connection transaction ->
            if
                attempt.state <> AttemptState.Running
                || attempt.completedAt.IsSome
                || String.IsNullOrWhiteSpace attempt.adapter
                || (EventSource.tryCreate attempt.adapter "operation" None |> Result.isError)
            then
                Error AgentStoreFailure.Conflict
            else
                let updated =
                    execute
                        connection
                        transaction
                        "UPDATE operations SET state = 'running', updated_at = @started_at WHERE id = @id AND state = 'ready';"
                        [ "@id", box attempt.operationId; "@started_at", box attempt.startedAt ]

                if updated <> 1 then
                    Error AgentStoreFailure.Conflict
                else
                    insert<AttemptRow> "attempts" connection transaction attempt
                    Ok())

    let recoverAttempt
        store
        recoveredAt
        nextState
        (observation: ObservationRow)
        contentReferences
        (event: EventRow option)
        =
        protect store (fun connection transaction ->
            let validNextState =
                nextState = OperationState.Ready || nextState = OperationState.Uncertain

            if
                not validNextState
                || observation.outcome <> ObservationOutcome.Unknown
                || not (validEffectEvent observation event)
            then
                Error AgentStoreFailure.Conflict
            elif not (contentReferencesExist connection transaction contentReferences) then
                Error AgentStoreFailure.InvalidReference
            else
                match observation.attemptNumber with
                | None -> Error AgentStoreFailure.Conflict
                | Some attemptNumber ->
                    match runningAttempt connection transaction observation.operationId attemptNumber with
                    | Some attempt when stateAfterUnknown attempt.policy = nextState ->
                        let attemptUpdated =
                            execute
                                connection
                                transaction
                                "UPDATE attempts SET state = 'unknown', completed_at = @recovered_at WHERE operation_id = @operation_id AND number = @number AND state = 'running';"
                                [ "@recovered_at", box recoveredAt
                                  "@operation_id", box observation.operationId
                                  "@number", box attemptNumber ]

                        let operationUpdated =
                            execute
                                connection
                                transaction
                                "UPDATE operations SET state = @state, updated_at = @recovered_at WHERE id = @operation_id AND state = 'running';"
                                [ "@state", box (RowCodec.unionText nextState)
                                  "@recovered_at", box recoveredAt
                                  "@operation_id", box observation.operationId ]

                        if attemptUpdated <> 1 || operationUpdated <> 1 then
                            Error AgentStoreFailure.Conflict
                        else
                            let positions =
                                observation.position
                                :: (event |> Option.map (fun value -> [ value.position ]) |> Option.defaultValue [])

                            retainPositions connection transaction positions
                            |> Result.map (fun () ->
                                insert<ObservationRow> "observations" connection transaction observation

                                match event with
                                | Some value -> insert<EventRow> "events" connection transaction value
                                | None -> ())
                    | _ -> Error AgentStoreFailure.Conflict)

    let private settledStates policy outcome =
        match outcome with
        | ObservationOutcome.Unknown -> Some(AttemptState.Unknown, stateAfterUnknown policy)
        | ObservationOutcome.Returned
        | ObservationOutcome.Refused -> Some(AttemptState.Returned, OperationState.Settled)
        | ObservationOutcome.Failed -> Some(AttemptState.Failed, OperationState.Settled)
        | ObservationOutcome.Notification -> None

    let recordObservation store completedAt (observation: ObservationRow) contentReferences (event: EventRow option) =
        protect store (fun connection transaction ->
            if not (validEffectEvent observation event) then
                Error AgentStoreFailure.Conflict
            elif not (contentReferencesExist connection transaction contentReferences) then
                Error AgentStoreFailure.InvalidReference
            else
                match observation.attemptNumber with
                | Some attemptNumber ->
                    let states =
                        runningAttempt connection transaction observation.operationId attemptNumber
                        |> Option.bind (fun attempt -> settledStates attempt.policy observation.outcome)

                    match states with
                    | None -> Error AgentStoreFailure.Conflict
                    | Some(attemptState, operationState) ->
                        let attemptUpdated =
                            execute
                                connection
                                transaction
                                "UPDATE attempts SET state = @state, completed_at = @completed_at WHERE operation_id = @operation_id AND number = @number AND state = 'running';"
                                [ "@state", box (RowCodec.unionText attemptState)
                                  "@completed_at", box completedAt
                                  "@operation_id", box observation.operationId
                                  "@number", box attemptNumber ]

                        let operationUpdated =
                            execute
                                connection
                                transaction
                                "UPDATE operations SET state = @state, updated_at = @completed_at WHERE id = @operation_id AND state = 'running';"
                                [ "@state", box (RowCodec.unionText operationState)
                                  "@completed_at", box completedAt
                                  "@operation_id", box observation.operationId ]

                        if attemptUpdated <> 1 || operationUpdated <> 1 then
                            Error AgentStoreFailure.Conflict
                        else
                            let positions =
                                observation.position
                                :: (event |> Option.map (fun value -> [ value.position ]) |> Option.defaultValue [])

                            retainPositions connection transaction positions
                            |> Result.map (fun () ->
                                insert<ObservationRow> "observations" connection transaction observation

                                match event with
                                | Some value -> insert<EventRow> "events" connection transaction value
                                | None -> ())
                | _ -> Error AgentStoreFailure.Conflict)

    let recordReconciliation store completedAt (observation: ObservationRow) contentReferences (event: EventRow) =
        protect store (fun connection transaction ->
            if
                observation.outcome = ObservationOutcome.Unknown
                || observation.outcome = ObservationOutcome.Notification
                || not (validEffectEvent observation (Some event))
            then
                Error AgentStoreFailure.Conflict
            elif not (contentReferencesExist connection transaction contentReferences) then
                Error AgentStoreFailure.InvalidReference
            else
                match observation.attemptNumber with
                | None -> Error AgentStoreFailure.Conflict
                | Some attemptNumber ->
                    use command = connection.CreateCommand()
                    command.Transaction <- transaction

                    command.CommandText <-
                        RowCodec.selectSql<AttemptRow> "attempts"
                        + " WHERE operation_id = @operation_id AND number = @number AND state = 'unknown';"

                    command.Parameters.AddWithValue("@operation_id", observation.operationId)
                    |> ignore

                    command.Parameters.AddWithValue("@number", attemptNumber) |> ignore
                    use reader = command.ExecuteReader()
                    let attemptExists = reader.Read()
                    let duplicate = attemptExists && reader.Read()
                    reader.Close()

                    if not attemptExists || duplicate then
                        Error AgentStoreFailure.Conflict
                    else
                        let operationUpdated =
                            execute
                                connection
                                transaction
                                "UPDATE operations SET state = 'settled', updated_at = @completed_at WHERE id = @operation_id AND state = 'uncertain';"
                                [ "@completed_at", box completedAt
                                  "@operation_id", box observation.operationId ]

                        if operationUpdated <> 1 then
                            Error AgentStoreFailure.Conflict
                        else
                            retainPositions connection transaction [ observation.position; event.position ]
                            |> Result.map (fun () ->
                                insert<ObservationRow> "observations" connection transaction observation
                                insert<EventRow> "events" connection transaction event))

    let observationCount store (operationId: string) =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()
            command.CommandText <- "SELECT COUNT(*) FROM observations WHERE operation_id = @operation_id;"
            command.Parameters.AddWithValue("@operation_id", operationId) |> ignore
            Ok(command.ExecuteScalar() |> Convert.ToInt64)
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let hasReturnedObservation store (operationId: string) =
        try
            use connection = openConnection SqliteOpenMode.ReadOnly store.databasePathValue
            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT EXISTS(SELECT 1 FROM observations WHERE operation_id = @operation_id AND outcome = 'returned');"

            command.Parameters.AddWithValue("@operation_id", operationId) |> ignore
            Ok(Convert.ToInt64(command.ExecuteScalar()) = 1L)
        with
        | :? SqliteException as failure -> error store.databasePathValue (AgentStoreFailure.Storage failure.Message)
        | :? InvalidOperationException as failure ->
            error store.databasePathValue (AgentStoreFailure.Storage failure.Message)

    let deliverReminder
        store
        now
        (nextDue: int64 option)
        (observation: ObservationRow)
        contentReferences
        (event: EventRow)
        =
        protect store (fun connection transaction ->
            if
                observation.attemptNumber.IsSome
                || observation.outcome <> ObservationOutcome.Notification
                || not observation.createsEvent
                || event.state <> EventState.Ready
                || event.kind <> EventKind.Reminder
            then
                Error AgentStoreFailure.Conflict
            elif not (contentReferencesExist connection transaction contentReferences) then
                Error AgentStoreFailure.InvalidReference
            else
                let nextState =
                    if nextDue.IsSome then
                        OperationState.Waiting
                    else
                        OperationState.Settled

                let updated =
                    execute
                        connection
                        transaction
                        "UPDATE operations SET state = @state, due_at = @due_at, updated_at = @now WHERE id = @id AND kind = 'schedule_reminder' AND state = 'waiting' AND due_at <= @now;"
                        [ "@state", box (RowCodec.unionText nextState)
                          "@due_at", nextDue |> Option.map box |> Option.defaultValue (box DBNull.Value)
                          "@now", box now
                          "@id", box observation.operationId ]

                if updated <> 1 then
                    Error AgentStoreFailure.Conflict
                else
                    retainPositions connection transaction [ observation.position; event.position ]
                    |> Result.map (fun () ->
                        insert<ObservationRow> "observations" connection transaction observation
                        insert<EventRow> "events" connection transaction event))
