namespace Galatea.Runtime

open System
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

type AgentWorkUsage =
    { pendingEventSlots: int64
      activeOperations: int64
      reminders: int64 }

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

[<RequireQualifiedAccess>]
type internal HistoryFact =
    | Event of EventRow
    | Operation of OperationRow
    | Attempt of AttemptRow * OperationRow

type internal HistoryWindow =
    { facts: HistoryFact list
      omittedCount: int64 }

type internal HistoryRangeWindow =
    { facts: HistoryFact list
      nextPosition: int64
      hasMore: bool }

type internal HistoryCeiling = { position: int64 }

type internal AgentRecallSnapshot =
    { state: StateRow
      history: HistoryCeiling }

[<RequireQualifiedAccess>]
type internal OperationCompletion =
    | Settle
    | RetryAt of int64
    | Block of byte[]

type internal DecisionWrite =
    { statePayload: byte[] option
      threadId: string
      threadRevision: int64
      threadPayload: byte[]
      calls: OperationRow list
      continuation: EventRow option
      contentReferences: ExactContentRef list }

[<RequireQualifiedAccess>]
type internal DecisionCommitRejection =
    | Stale
    | DecisionBlocked
    | InvalidReference
    | WorkLimit of AgentWorkLimit

[<RequireQualifiedAccess>]
type internal DecisionCommitResult =
    | Applied
    | NotApplied of DecisionCommitRejection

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

    let private execute (connection: SqliteConnection) transaction sql parameters =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        command.ExecuteNonQuery()

    let private scalarInt64 (connection: SqliteConnection) transaction sql parameters =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- sql

        for name, value in parameters do
            command.Parameters.AddWithValue(name, value) |> ignore

        command.ExecuteScalar() |> Convert.ToInt64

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

    let private reservePositionsIn (connection: SqliteConnection) (transaction: SqliteTransaction) count =
        if count < 1L then
            Error AgentStoreFailure.Conflict
        else
            let first =
                scalarInt64 connection transaction "SELECT next_position FROM state WHERE id = 'current';" []

            if first < 1L || first > Int64.MaxValue - count then
                Error AgentStoreFailure.Conflict
            else
                let changed =
                    execute
                        connection
                        transaction
                        "UPDATE state SET next_position = @next WHERE id = 'current' AND next_position = @first;"
                        [ "@next", box (first + count); "@first", box first ]

                if changed = 1 then
                    Ok first
                else
                    Error AgentStoreFailure.Conflict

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

    let reservePositions count store =
        protect store (fun connection transaction -> reservePositionsIn connection transaction count)

    let nextPosition store = reservePositions 1L store

    let private createState (connection: SqliteConnection) payload threads updatedAt =
        use transaction = connection.BeginTransaction()

        insert<StateRow>
            "state"
            connection
            transaction
            { id = "current"
              revision = 0L
              nextPosition = 1L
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
                | Ok ownerLock when File.Exists databasePath || Directory.Exists databasePath ->
                    ownerLock.Dispose()
                    error databasePath AgentStoreFailure.AlreadyExists
                | Ok ownerLock ->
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
        | Ok(_, databasePath, _) when not (File.Exists databasePath) -> error databasePath AgentStoreFailure.Missing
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

    let readState store =
        readSnapshot store (fun connection transaction -> readById<StateRow> "state" connection transaction "current")

    let readThread store id =
        readSnapshot store (fun connection transaction -> tryReadById<ThreadRow> "threads" connection transaction id)

    let readThreads maximumItems store =
        if maximumItems < 0 then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            readSnapshot store (fun connection transaction ->
                let total = scalarInt64 connection transaction "SELECT COUNT(*) FROM threads;" []
                use command = connection.CreateCommand()
                command.Transaction <- transaction
                command.CommandText <- RowCodec.selectSql<ThreadRow> "threads" + " ORDER BY id LIMIT @limit;"
                command.Parameters.AddWithValue("@limit", maximumItems) |> ignore
                use reader = command.ExecuteReader()
                let rows = ResizeArray<ThreadRow>()

                while reader.Read() do
                    rows.Add(RowCodec.read<ThreadRow> reader)

                total, List.ofSeq rows)

    let admitThread store (thread: ThreadRow) =
        protect store (fun connection transaction ->
            if thread.revision <> 0L then
                Error AgentStoreFailure.Conflict
            else
                match tryReadById<ThreadRow> "threads" connection transaction thread.id with
                | Some row -> Ok(ThreadAdmission.Existing row)
                | None ->
                    insert<ThreadRow> "threads" connection transaction thread
                    Ok(ThreadAdmission.Created thread))

    let updateThread store id expectedRevision payload =
        protect store (fun connection transaction ->
            let changed =
                execute
                    connection
                    transaction
                    "UPDATE threads SET revision = revision + 1, payload = @payload WHERE id = @id AND revision = @expected;"
                    [ "@id", box id; "@expected", box expectedRevision; "@payload", box payload ]

            if changed = 1 then
                Ok()
            else
                Error AgentStoreFailure.Conflict)

    let updateState store expectedRevision payload updatedAt =
        protect store (fun connection transaction ->
            let changed =
                execute
                    connection
                    transaction
                    "UPDATE state SET revision = revision + 1, payload = @payload, updated_at = @updated_at WHERE id = 'current' AND revision = @expected;"
                    [ "@payload", box payload
                      "@updated_at", box updatedAt
                      "@expected", box expectedRevision ]

            if changed = 1 then
                Ok()
            else
                Error AgentStoreFailure.Conflict)

    let readContentObject store digest =
        readSnapshot store (fun connection transaction ->
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                RowCodec.selectSql<ContentObjectRow> "content_objects"
                + " WHERE digest = @digest;"

            command.Parameters.AddWithValue("@digest", digest) |> ignore
            use reader = command.ExecuteReader()

            if reader.Read() then
                Some(RowCodec.read<ContentObjectRow> reader)
            else
                None)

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
            | Some row when row.mediaType = mediaType && row.byteLength = byteLength -> Ok row
            | Some _ -> Error AgentStoreFailure.Conflict
            | None ->
                reservePositionsIn connection transaction 1L
                |> Result.map (fun position ->
                    let row =
                        { position = position
                          digest = digest
                          mediaType = mediaType
                          byteLength = byteLength
                          createdAt = createdAt }

                    insert<ContentObjectRow> "content_objects" connection transaction row
                    row))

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

    let private contentReferencesExist connection transaction references =
        references
        |> List.distinct
        |> List.forall (contentReferenceExists connection transaction)

    let private modelOperationId eventId =
        OperationId.derive [ eventId; "model" ]
        |> Result.map OperationId.toText
        |> Result.mapError (fun _ -> AgentStoreFailure.Conflict)

    let private modelOperation (event: EventRow) position createdAt =
        modelOperationId event.id
        |> Result.map (fun id ->
            { id = id
              position = position
              threadId = event.threadId
              eventId = event.id
              subjectId = None
              parentAttemptId = None
              parentPosition = None
              kind = OperationKind.Model
              payload = None
              state = OperationState.Open
              problem = None
              readyAt = createdAt
              adapter = None
              fingerprint = None
              replayPolicy = ReplayPolicy.Repeatable
              createsResultEvent = false
              reservesReminderSlot = false
              exclusionKey = None
              createdAt = createdAt
              updatedAt = createdAt })

    let internal workUsageSql =
        "SELECT "
        + "COUNT(*) FILTER (WHERE kind = 'model' OR (kind = 'capability' AND creates_result_event = 1)), "
        + "COUNT(*) FILTER (WHERE kind = 'capability'), "
        + "COUNT(*) FILTER (WHERE reserves_reminder_slot = 1) "
        + "FROM operations WHERE state <> 'settled';"

    let internal readWorkUsage (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- workUsageSql

        use reader = command.ExecuteReader()
        reader.Read() |> ignore

        { pendingEventSlots = reader.GetInt64 0
          activeOperations = reader.GetInt64 1
          reminders = reader.GetInt64 2 }

    let private ensureCapacity limits pendingChange activeChange reminderChange connection transaction =
        let usage = readWorkUsage connection transaction

        if usage.pendingEventSlots + int64 pendingChange > int64 (AgentWorkLimits.maximumPendingEvents limits) then
            Error AgentWorkLimit.PendingEvents
        elif usage.activeOperations + int64 activeChange > int64 (AgentWorkLimits.maximumActiveOperations limits) then
            Error AgentWorkLimit.ActiveOperations
        elif usage.reminders + int64 reminderChange > int64 (AgentWorkLimits.maximumReminders limits) then
            Error AgentWorkLimit.Reminders
        else
            Ok()

    let private sameEvent threadId kind source digest (row: EventRow) =
        row.threadId = threadId
        && row.kind = kind
        && row.source = source
        && row.payloadDigest = digest

    let private admitEventIn limits id threadId kind source payload references createdAt connection transaction =
        let digest = PayloadDigest.compute payload

        match tryReadById<EventRow> "events" connection transaction id with
        | Some row when sameEvent threadId kind source digest row -> Ok { event = row; created = false }
        | Some _ -> Error AgentStoreFailure.Conflict
        | None when
            tryReadById<ThreadRow> "threads" connection transaction threadId
            |> Option.isNone
            ->
            Error AgentStoreFailure.InvalidReference
        | None when not (contentReferencesExist connection transaction references) ->
            Error AgentStoreFailure.InvalidReference
        | None ->
            ensureCapacity limits 1 0 0 connection transaction
            |> Result.mapError AgentStoreFailure.LimitExceeded
            |> Result.bind (fun () -> reservePositionsIn connection transaction 2L)
            |> Result.bind (fun first ->
                let event: EventRow =
                    { id = id
                      position = first
                      threadId = threadId
                      kind = kind
                      source = source
                      payloadDigest = digest
                      payload = Some payload
                      createdAt = createdAt }

                modelOperation event (first + 1L) createdAt
                |> Result.map (fun operation ->
                    insert<EventRow> "events" connection transaction event
                    insert<OperationRow> "operations" connection transaction operation
                    { event = event; created = true }))

    let admitEvent limits store id threadId kind source payload references createdAt =
        protect store (admitEventIn limits id threadId kind source payload references createdAt)

    let admitDerivedEvent store id threadId kind source payload references createdAt =
        let unlimited =
            AgentWorkLimits.tryCreate Int32.MaxValue Int32.MaxValue Int32.MaxValue
            |> Result.defaultWith (fun _ -> invalidOp "unbounded work limits are invalid")

        protect store (admitEventIn unlimited id threadId kind source payload references createdAt)

    let admitExternalEvent limits directory id threadId kind source payload references createdAt =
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
                        admitEventIn limits id threadId kind source payload references createdAt connection transaction
                    with
                    | Error reason -> error databasePath reason
                    | Ok admitted ->
                        transaction.Commit()
                        Ok admitted
            with
            | :? SqliteException as failure when failure.SqliteErrorCode = 19 ->
                error databasePath AgentStoreFailure.Conflict
            | :? SqliteException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? IOException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error databasePath (AgentStoreFailure.Storage failure.Message)

    let readExternalState directory =
        match paths directory with
        | Error reason -> error (if isNull directory then "" else directory) reason
        | Ok(_, databasePath, _) when not (File.Exists databasePath) -> error databasePath AgentStoreFailure.Missing
        | Ok(_, databasePath, _) ->
            try
                use connection = openConnection SqliteOpenMode.ReadOnly databasePath

                match TypedSchema.validate connection with
                | Error reason -> error databasePath (AgentStoreFailure.InvalidSchema reason)
                | Ok() -> Ok(readById<StateRow> "state" connection null "current")
            with
            | :? SqliteException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? IOException as failure -> error databasePath (AgentStoreFailure.Storage failure.Message)
            | :? UnauthorizedAccessException as failure ->
                error databasePath (AgentStoreFailure.Storage failure.Message)

    let appendEvent store (event: EventRow) =
        protect store (fun connection transaction ->
            retainPosition connection transaction event.position
            |> Result.map (fun () -> insert<EventRow> "events" connection transaction event))

    let appendOperation store (operation: OperationRow) =
        protect store (fun connection transaction ->
            retainPosition connection transaction operation.position
            |> Result.map (fun () -> insert<OperationRow> "operations" connection transaction operation))

    let readEvent store id =
        readSnapshot store (fun connection transaction -> tryReadById<EventRow> "events" connection transaction id)
        |> Result.bind (function
            | Some row -> Ok row
            | None -> error store.databasePathValue AgentStoreFailure.Missing)

    let tryReadEvent store id =
        readSnapshot store (fun connection transaction -> tryReadById<EventRow> "events" connection transaction id)

    let readOperation store id =
        readSnapshot store (fun connection transaction ->
            tryReadById<OperationRow> "operations" connection transaction id)
        |> Result.bind (function
            | Some row -> Ok row
            | None -> error store.databasePathValue AgentStoreFailure.Missing)

    let readAttempt store id =
        readSnapshot store (fun connection transaction -> tryReadById<AttemptRow> "attempts" connection transaction id)
        |> Result.bind (function
            | Some row -> Ok row
            | None -> error store.databasePathValue AgentStoreFailure.Missing)

    let attemptsByOperation store operationId =
        readSnapshot store (fun connection transaction ->
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                RowCodec.selectSql<AttemptRow> "attempts"
                + " WHERE operation_id = @id ORDER BY number;"

            command.Parameters.AddWithValue("@id", operationId) |> ignore
            use reader = command.ExecuteReader()
            let rows = ResizeArray<AttemptRow>()

            while reader.Read() do
                rows.Add(RowCodec.read<AttemptRow> reader)

            List.ofSeq rows)

    let hasReturnedAttempt store operationId =
        attemptsByOperation store operationId
        |> Result.bind (fun attempts ->
            attempts
            |> List.rev
            |> List.tryPick _.outcome
            |> Option.map (fun payload ->
                Codec.decode<CallOutcome<RecordedOutput>> payload
                |> Result.mapError AgentStoreFailure.Storage
                |> Result.map (function
                    | CallOutcome.Returned _ -> true
                    | _ -> false))
            |> Option.defaultValue (Ok false)
            |> Result.mapError (fun reason ->
                { databasePath = store.databasePathValue
                  reason = reason }))

    let runningAttempts store =
        readSnapshot store (fun connection transaction ->
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                RowCodec.selectSql<AttemptRow> "attempts"
                + " WHERE completed_at IS NULL ORDER BY position;"

            use reader = command.ExecuteReader()
            let rows = ResizeArray<AttemptRow>()

            while reader.Read() do
                rows.Add(RowCodec.read<AttemptRow> reader)

            List.ofSeq rows)

    let private excludedThreadParameters excluded =
        excluded
        |> List.mapi (fun index value ->
            "@excluded_" + index.ToString(Globalization.CultureInfo.InvariantCulture), value)

    let internal eligibleOperationSql (threadId: string option) capabilityOnly excludedParameterNames =
        let filters =
            [ yield "o.state = 'open'"
              yield "o.ready_at <= @now"
              yield
                  "NOT EXISTS (SELECT 1 FROM attempts running WHERE running.operation_id = o.id AND running.completed_at IS NULL)"
              yield
                  "(o.exclusion_key IS NULL OR NOT EXISTS (SELECT 1 FROM operations prior WHERE prior.id <> o.id AND prior.exclusion_key = o.exclusion_key AND prior.state <> 'settled' AND prior.position < o.position))"

              match threadId with
              | Some _ -> yield "o.thread_id = @thread_id"
              | None -> ()

              if capabilityOnly then
                  yield "o.kind = 'capability'"

              for name in excludedParameterNames do
                  yield "o.thread_id <> " + name ]

        RowCodec.selectSql<OperationRow> "operations"
        + " o INDEXED BY "
        + TypedSchema.operationsReadyIndex
        + " WHERE "
        + String.concat " AND " filters
        + " ORDER BY o.ready_at, o.position LIMIT 1;"

    let private nextEligibleIn threadId capabilityOnly excluded now store =
        readSnapshot store (fun connection transaction ->
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            let excludedParameters = excludedThreadParameters excluded
            command.CommandText <- eligibleOperationSql threadId capabilityOnly (excludedParameters |> List.map fst)

            command.Parameters.AddWithValue("@now", now) |> ignore

            threadId
            |> Option.iter (fun value -> command.Parameters.AddWithValue("@thread_id", value) |> ignore)

            for name, value in excludedParameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            use reader = command.ExecuteReader()

            if reader.Read() then
                Some(RowCodec.read<OperationRow> reader)
            else
                None)

    let nextEligible store now = nextEligibleIn None false [] now store

    let nextEligibleExcluding store excluded now =
        nextEligibleIn None false excluded now store

    let nextEligibleInThread store threadId now =
        nextEligibleIn (Some threadId) false [] now store

    let nextCapabilityInThread store threadId now =
        nextEligibleIn (Some threadId) true [] now store

    let nextDueAtExcluding excluded store =
        readSnapshot store (fun connection transaction ->
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            let excludedParameters = excludedThreadParameters excluded

            command.CommandText <-
                "SELECT MIN(ready_at) FROM operations WHERE state = 'open'"
                + (excludedParameters
                   |> List.map (fun (name, _) -> " AND thread_id <> " + name)
                   |> String.concat "")
                + ";"

            for name, value in excludedParameters do
                command.Parameters.AddWithValue(name, value) |> ignore

            let value = command.ExecuteScalar()

            if isNull value || Convert.IsDBNull value then
                None
            else
                Some(Convert.ToInt64 value))

    let nextDueAt store = nextDueAtExcluding [] store

    let private insertAttemptIn
        connection
        transaction
        (operation: OperationRow)
        kind
        adapter
        startedAt
        deadline
        completedAt
        outcome
        modelRequest
        =
        let number =
            scalarInt64
                connection
                transaction
                "SELECT COALESCE(MAX(number), 0) + 1 FROM attempts WHERE operation_id = @id;"
                [ "@id", box operation.id ]

        reservePositionsIn connection transaction 1L
        |> Result.bind (fun position ->
            OperationId.tryParse operation.id
            |> Result.mapError (fun _ -> AgentStoreFailure.Conflict)
            |> Result.bind (fun operationIdentity ->
                AttemptId.derive operationIdentity number
                |> Result.mapError (fun _ -> AgentStoreFailure.Conflict)
                |> Result.map (fun attemptIdentity ->
                    let attempt =
                        { id = AttemptId.toText attemptIdentity
                          position = position
                          operationId = operation.id
                          number = number
                          kind = kind
                          adapter = adapter
                          modelThreadId = modelRequest |> Option.map (fun _ -> operation.threadId)
                          exclusionKey = operation.exclusionKey
                          startedAt = startedAt
                          deadline = deadline
                          completedAt = completedAt
                          outcome = outcome
                          modelRequest = modelRequest
                          decision = None
                          decisionOutcome = None }

                    insert<AttemptRow> "attempts" connection transaction attempt
                    attempt)))

    let startAttempt store operationId kind adapter startedAt deadline modelRequest =
        if String.IsNullOrWhiteSpace adapter || deadline < startedAt then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            protect store (fun connection transaction ->
                match tryReadById<OperationRow> "operations" connection transaction operationId with
                | None -> Error AgentStoreFailure.Missing
                | Some operation when operation.state <> OperationState.Open || operation.readyAt > startedAt ->
                    Error AgentStoreFailure.Conflict
                | Some operation ->
                    let running =
                        scalarInt64
                            connection
                            transaction
                            "SELECT COUNT(*) FROM attempts WHERE operation_id = @id AND completed_at IS NULL;"
                            [ "@id", box operationId ]

                    if running <> 0L then
                        Error AgentStoreFailure.Conflict
                    elif operation.kind = OperationKind.Model && Option.isNone modelRequest then
                        Error AgentStoreFailure.Conflict
                    elif operation.kind = OperationKind.Capability && Option.isSome modelRequest then
                        Error AgentStoreFailure.Conflict
                    elif operation.kind = OperationKind.Capability && operation.adapter <> Some adapter then
                        Error AgentStoreFailure.Conflict
                    else
                        insertAttemptIn
                            connection
                            transaction
                            operation
                            kind
                            adapter
                            startedAt
                            deadline
                            None
                            None
                            modelRequest
                        |> Result.map (fun attempt -> operation, attempt))

    let private completeAttemptIn
        connection
        transaction
        attemptId
        completedAt
        outcome
        decision
        decisionOutcome
        completion
        =
        match tryReadById<AttemptRow> "attempts" connection transaction attemptId with
        | None -> Error AgentStoreFailure.Missing
        | Some row when Option.isSome row.completedAt -> Error AgentStoreFailure.Conflict
        | Some row ->
            let attemptChanged =
                execute
                    connection
                    transaction
                    "UPDATE attempts SET completed_at = @completed_at, outcome = @outcome, decision = @decision, decision_outcome = @decision_outcome WHERE id = @id AND completed_at IS NULL;"
                    [ "@completed_at", box completedAt
                      "@outcome", box outcome
                      "@decision", decision |> Option.map box |> Option.defaultValue (box DBNull.Value)
                      "@decision_outcome", decisionOutcome |> Option.map box |> Option.defaultValue (box DBNull.Value)
                      "@id", box attemptId ]

            if attemptChanged <> 1 then
                Error AgentStoreFailure.Conflict
            else
                let state, problem, readyAt =
                    match completion with
                    | OperationCompletion.Settle -> "settled", box DBNull.Value, completedAt
                    | OperationCompletion.RetryAt readyAt -> "open", box DBNull.Value, readyAt
                    | OperationCompletion.Block problem -> "blocked", box problem, completedAt

                let operationChanged =
                    execute
                        connection
                        transaction
                        "UPDATE operations SET state = @state, problem = @problem, ready_at = @ready_at, updated_at = @updated_at WHERE id = @id AND state = 'open';"
                        [ "@state", box state
                          "@problem", problem
                          "@ready_at", box readyAt
                          "@updated_at", box completedAt
                          "@id", box row.operationId ]

                if operationChanged = 1 then
                    Ok row
                else
                    Error AgentStoreFailure.Conflict

    let internal completeAttempt store attemptId completedAt outcome decision decisionOutcome completion =
        protect store (fun connection transaction ->
            completeAttemptIn connection transaction attemptId completedAt outcome decision decisionOutcome completion
            |> Result.map ignore)

    let private insertDerivedEvent connection transaction (draft: EventRow) createdAt =
        reservePositionsIn connection transaction 2L
        |> Result.bind (fun position ->
            let event = { draft with position = position }

            modelOperation event (position + 1L) createdAt
            |> Result.map (fun operation ->
                insert<EventRow> "events" connection transaction event
                insert<OperationRow> "operations" connection transaction operation
                event))

    let internal resolveBlockedOperation
        store
        operationId
        adapter
        resolvedAt
        outcome
        completion
        references
        resultEvent
        =
        let target =
            match completion with
            | OperationCompletion.Settle -> Ok("settled", resolvedAt)
            | OperationCompletion.RetryAt readyAt -> Ok("open", readyAt)
            | OperationCompletion.Block _ -> Error AgentStoreFailure.Conflict

        if String.IsNullOrWhiteSpace adapter then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            match target with
            | Error failure -> error store.databasePathValue failure
            | Ok(state, readyAt) ->
                protect store (fun connection transaction ->
                    match tryReadById<OperationRow> "operations" connection transaction operationId with
                    | None -> Error AgentStoreFailure.Missing
                    | Some operation when operation.state <> OperationState.Blocked -> Error AgentStoreFailure.Conflict
                    | Some operation ->
                        let running =
                            scalarInt64
                                connection
                                transaction
                                "SELECT COUNT(*) FROM attempts WHERE operation_id = @id AND completed_at IS NULL;"
                                [ "@id", box operationId ]

                        let expectsResult =
                            operation.kind = OperationKind.Capability
                            && operation.createsResultEvent
                            && completion = OperationCompletion.Settle

                        if running <> 0L || Option.isSome resultEvent <> expectsResult then
                            Error AgentStoreFailure.Conflict
                        elif not (contentReferencesExist connection transaction references) then
                            Error AgentStoreFailure.InvalidReference
                        else
                            insertAttemptIn
                                connection
                                transaction
                                operation
                                AttemptKind.Reconcile
                                adapter
                                resolvedAt
                                resolvedAt
                                (Some resolvedAt)
                                (Some outcome)
                                None
                            |> Result.bind (fun _ ->
                                let changed =
                                    execute
                                        connection
                                        transaction
                                        "UPDATE operations SET state = @state, problem = NULL, ready_at = @ready_at, updated_at = @at WHERE id = @id AND state = 'blocked' AND NOT EXISTS (SELECT 1 FROM attempts WHERE operation_id = @id AND completed_at IS NULL);"
                                        [ "@state", box state
                                          "@ready_at", box readyAt
                                          "@at", box resolvedAt
                                          "@id", box operationId ]

                                if changed <> 1 then
                                    Error AgentStoreFailure.Conflict
                                else
                                    match resultEvent with
                                    | Some event ->
                                        insertDerivedEvent connection transaction event resolvedAt |> Result.map Some
                                    | None -> Ok None))

    let private cancelReminders connection transaction ids completedAt =
        ids
        |> List.fold
            (fun result id ->
                result
                |> Result.bind (fun () ->
                    let changed =
                        execute
                            connection
                            transaction
                            "UPDATE operations SET state = 'settled', ready_at = @at, updated_at = @at WHERE subject_id = @id AND state = 'open';"
                            [ "@id", box id; "@at", box completedAt ]

                    if changed = 1 then
                        Ok()
                    else
                        Error AgentStoreFailure.InvalidReference))
            (Ok())

    let internal completeCapability
        store
        attemptId
        completedAt
        outcome
        completion
        references
        canceledReminder
        resultEvent
        =
        protect store (fun connection transaction ->
            if not (contentReferencesExist connection transaction references) then
                Error AgentStoreFailure.InvalidReference
            else
                Ok()
                |> Result.bind (fun () ->
                    match canceledReminder, completion with
                    | Some id, OperationCompletion.Settle -> cancelReminders connection transaction [ id ] completedAt
                    | None, _ -> Ok()
                    | Some _, _ -> Error AgentStoreFailure.Conflict)
                |> Result.bind (fun () ->
                    completeAttemptIn connection transaction attemptId completedAt outcome None None completion)
                |> Result.bind (fun _ ->
                    match resultEvent, completion with
                    | Some event, OperationCompletion.Settle ->
                        insertDerivedEvent connection transaction event completedAt |> Result.map Some
                    | None, _ -> Ok None
                    | Some _, _ -> Error AgentStoreFailure.Conflict))

    let internal commitDecision
        limits
        store
        attemptId
        completedAt
        returnedOutcome
        decision
        appliedOutcome
        rejectionOutcome
        prepare
        =
        protect store (fun connection transaction ->
            match tryReadById<AttemptRow> "attempts" connection transaction attemptId with
            | None -> Error AgentStoreFailure.Missing
            | Some attempt when Option.isSome attempt.completedAt -> Error AgentStoreFailure.Conflict
            | Some attempt ->
                let operation =
                    readById<OperationRow> "operations" connection transaction attempt.operationId

                if operation.kind <> OperationKind.Model || operation.state <> OperationState.Open then
                    Error AgentStoreFailure.Conflict
                else
                    let state = readById<StateRow> "state" connection transaction "current"
                    let thread = readById<ThreadRow> "threads" connection transaction operation.threadId

                    match prepare state thread with
                    | Error rejection ->
                        let encodedOutcome, retryAt = rejectionOutcome rejection

                        completeAttemptIn
                            connection
                            transaction
                            attemptId
                            completedAt
                            returnedOutcome
                            (Some decision)
                            (Some encodedOutcome)
                            (OperationCompletion.RetryAt retryAt)
                        |> Result.map (fun _ -> DecisionCommitResult.NotApplied rejection)
                    | Ok write when write.threadId <> operation.threadId -> Error AgentStoreFailure.Conflict
                    | Ok write ->
                        let reject rejection =
                            let encodedOutcome, retryAt = rejectionOutcome rejection

                            completeAttemptIn
                                connection
                                transaction
                                attemptId
                                completedAt
                                returnedOutcome
                                (Some decision)
                                (Some encodedOutcome)
                                (OperationCompletion.RetryAt retryAt)
                            |> Result.map (fun _ -> DecisionCommitResult.NotApplied rejection)

                        let activeCalls =
                            write.calls
                            |> List.filter (fun row -> row.state <> OperationState.Settled)
                            |> List.length

                        let reminderSlots =
                            write.calls
                            |> List.filter (fun row -> row.reservesReminderSlot && row.state <> OperationState.Settled)
                            |> List.length

                        let resultEvents = write.calls |> List.filter _.createsResultEvent |> List.length

                        let validation =
                            if not (contentReferencesExist connection transaction write.contentReferences) then
                                Error DecisionCommitRejection.InvalidReference
                            else
                                ensureCapacity
                                    limits
                                    (resultEvents + (if Option.isSome write.continuation then 1 else 0) - 1)
                                    activeCalls
                                    reminderSlots
                                    connection
                                    transaction
                                |> Result.mapError DecisionCommitRejection.WorkLimit

                        match validation with
                        | Error rejection -> reject rejection
                        | Ok() ->
                            let stateResult =
                                match write.statePayload with
                                | None -> Ok()
                                | Some payload ->
                                    let changed =
                                        execute
                                            connection
                                            transaction
                                            "UPDATE state SET revision = revision + 1, payload = @payload, updated_at = @at WHERE id = 'current';"
                                            [ "@payload", box payload; "@at", box completedAt ]

                                    if changed = 1 then
                                        Ok()
                                    else
                                        Error AgentStoreFailure.Conflict

                            stateResult
                            |> Result.bind (fun () ->
                                let changed =
                                    execute
                                        connection
                                        transaction
                                        "UPDATE threads SET revision = revision + 1, payload = @payload WHERE id = @id AND revision = @revision;"
                                        [ "@payload", box write.threadPayload
                                          "@id", box write.threadId
                                          "@revision", box write.threadRevision ]

                                if changed = 1 then
                                    Ok()
                                else
                                    Error AgentStoreFailure.Conflict)
                            |> Result.bind (fun () ->
                                let factCount =
                                    int64 write.calls.Length + (if Option.isSome write.continuation then 2L else 0L)

                                if factCount = 0L then
                                    Ok 0L
                                else
                                    reservePositionsIn connection transaction factCount)
                            |> Result.bind (fun firstPosition ->
                                write.calls
                                |> List.iteri (fun index draft ->
                                    let row =
                                        { draft with
                                            position = firstPosition + int64 index }

                                    insert<OperationRow> "operations" connection transaction row)

                                match write.continuation with
                                | None -> Ok()
                                | Some draft ->
                                    let eventPosition = firstPosition + int64 write.calls.Length
                                    let event: EventRow = { draft with position = eventPosition }

                                    modelOperation event (eventPosition + 1L) completedAt
                                    |> Result.map (fun model ->
                                        insert<EventRow> "events" connection transaction event
                                        insert<OperationRow> "operations" connection transaction model))
                            |> Result.bind (fun () ->
                                completeAttemptIn
                                    connection
                                    transaction
                                    attemptId
                                    completedAt
                                    returnedOutcome
                                    (Some decision)
                                    (Some appliedOutcome)
                                    OperationCompletion.Settle)
                            |> Result.map (fun _ -> DecisionCommitResult.Applied))

    [<Literal>]
    let private historyFacts =
        "SELECT category, id, position FROM ("
        + "SELECT 'event' AS category, e.id, e.position FROM events e WHERE e.thread_id = @thread_id "
        + "UNION ALL SELECT 'operation', o.id, o.position FROM operations o WHERE o.thread_id = @thread_id AND o.kind = 'capability' "
        + "UNION ALL SELECT 'attempt', a.id, a.position FROM attempts a JOIN operations o ON o.id = a.operation_id WHERE o.thread_id = @thread_id AND a.completed_at IS NOT NULL"
        + ") WHERE position <= @through"

    let private historyReference (reader: SqliteDataReader) =
        reader.GetString 0, reader.GetString 1, reader.GetInt64 2

    let private readHistoryFact connection transaction (category, id, _) =
        match category with
        | "event" -> readById<EventRow> "events" connection transaction id |> HistoryFact.Event
        | "operation" ->
            readById<OperationRow> "operations" connection transaction id
            |> HistoryFact.Operation
        | "attempt" ->
            let attempt = readById<AttemptRow> "attempts" connection transaction id

            let operation =
                readById<OperationRow> "operations" connection transaction attempt.operationId

            HistoryFact.Attempt(attempt, operation)
        | value -> invalidOp ("unknown history fact " + value)

    let internal recallSnapshot store =
        readSnapshot store (fun connection transaction ->
            let state = readById<StateRow> "state" connection transaction "current"

            { state = state
              history = { position = state.nextPosition - 1L } })

    let internal historyWindow maximumFacts threadId store =
        if maximumFacts < 0 then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            readSnapshot store (fun connection transaction ->
                let state = readById<StateRow> "state" connection transaction "current"
                let through = state.nextPosition - 1L

                let count =
                    scalarInt64
                        connection
                        transaction
                        ("SELECT COUNT(*) FROM (" + historyFacts + ");")
                        [ "@thread_id", box threadId; "@through", box through ]

                use command = connection.CreateCommand()
                command.Transaction <- transaction
                command.CommandText <- historyFacts + " ORDER BY position DESC, category, id LIMIT @limit;"
                command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
                command.Parameters.AddWithValue("@through", through) |> ignore
                command.Parameters.AddWithValue("@limit", maximumFacts) |> ignore
                use reader = command.ExecuteReader()
                let selected = ResizeArray<string * string * int64>()

                while reader.Read() do
                    selected.Add(historyReference reader)

                reader.Close()

                let facts =
                    selected
                    |> Seq.rev
                    |> Seq.map (readHistoryFact connection transaction)
                    |> List.ofSeq

                { facts = facts
                  omittedCount = max 0L (count - int64 facts.Length) })

    let internal historyRange maximumFacts threadId afterPosition through store =
        if maximumFacts < 1 || afterPosition < 0L || through.position < afterPosition then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            readSnapshot store (fun connection transaction ->
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    historyFacts
                    + " AND position > @after ORDER BY position, category, id LIMIT @limit;"

                command.Parameters.AddWithValue("@thread_id", threadId) |> ignore
                command.Parameters.AddWithValue("@through", through.position) |> ignore
                command.Parameters.AddWithValue("@after", afterPosition) |> ignore
                command.Parameters.AddWithValue("@limit", int64 maximumFacts + 1L) |> ignore
                use reader = command.ExecuteReader()
                let selected = ResizeArray<string * string * int64>()

                while reader.Read() do
                    selected.Add(historyReference reader)

                reader.Close()
                let hasMore = selected.Count > maximumFacts
                let page = selected |> Seq.truncate maximumFacts |> List.ofSeq
                let facts = page |> List.map (readHistoryFact connection transaction)

                { facts = facts
                  nextPosition =
                    page
                    |> List.tryLast
                    |> Option.map (fun (_, _, value) -> value)
                    |> Option.defaultValue afterPosition
                  hasMore = hasMore })

    let operationIdsByAdapter maximumItems adapter store =
        if maximumItems < 0 || String.IsNullOrWhiteSpace adapter then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            readSnapshot store (fun connection transaction ->
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "SELECT operation_id FROM attempts WHERE adapter = @adapter GROUP BY operation_id ORDER BY MIN(position) LIMIT @limit;"

                command.Parameters.AddWithValue("@adapter", adapter) |> ignore
                command.Parameters.AddWithValue("@limit", maximumItems) |> ignore
                use reader = command.ExecuteReader()
                let values = ResizeArray<string>()

                while reader.Read() do
                    values.Add(reader.GetString 0)

                List.ofSeq values)

    let activeThreadsByFirstEventAdapter adapter store =
        if String.IsNullOrWhiteSpace adapter then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            readSnapshot store (fun connection transaction ->
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "SELECT e.thread_id, e.source FROM events e JOIN (SELECT thread_id, MIN(position) AS first_position FROM events GROUP BY thread_id) first ON first.thread_id = e.thread_id AND first.first_position = e.position WHERE EXISTS (SELECT 1 FROM operations o WHERE o.thread_id = e.thread_id AND o.state <> 'settled') ORDER BY e.thread_id;"

                use reader = command.ExecuteReader()
                let values = ResizeArray<string * EventSource>()

                while reader.Read() do
                    match Codec.decode<EventSource> (reader.GetFieldValue<byte[]> 1) with
                    | Ok source when String.Equals(EventSource.adapter source, adapter, StringComparison.Ordinal) ->
                        values.Add(reader.GetString 0, source)
                    | Ok _ -> ()
                    | Error failure -> invalidOp failure

                List.ofSeq values)

    let bindOperationSubject store operationId subjectId =
        if String.IsNullOrWhiteSpace operationId || String.IsNullOrWhiteSpace subjectId then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            protect store (fun connection transaction ->
                let changed =
                    execute
                        connection
                        transaction
                        "UPDATE operations SET subject_id = @subject WHERE id = @id AND (subject_id IS NULL OR subject_id = @subject);"
                        [ "@subject", box subjectId; "@id", box operationId ]

                if changed = 1 then
                    Ok()
                else
                    Error AgentStoreFailure.Conflict)

    let unresolvedOperationIdsByAdapter adapter store =
        if String.IsNullOrWhiteSpace adapter then
            error store.databasePathValue AgentStoreFailure.Conflict
        else
            readSnapshot store (fun connection transaction ->
                use command = connection.CreateCommand()
                command.Transaction <- transaction

                command.CommandText <-
                    "SELECT o.id FROM operations o WHERE o.adapter = @adapter AND o.subject_id IS NOT NULL AND o.state <> 'settled' ORDER BY o.position;"

                command.Parameters.AddWithValue("@adapter", adapter) |> ignore
                use reader = command.ExecuteReader()
                let values = ResizeArray<string>()

                while reader.Read() do
                    values.Add(reader.GetString 0)

                List.ofSeq values)

    let closeThreadModelWork store threadId updatedAt =
        protect store (fun connection transaction ->
            execute
                connection
                transaction
                "UPDATE operations SET state = 'settled', ready_at = @at, updated_at = @at WHERE thread_id = @thread AND kind = 'model' AND state = 'open' AND NOT EXISTS (SELECT 1 FROM attempts a WHERE a.operation_id = operations.id AND a.completed_at IS NULL);"
                [ "@thread", box threadId; "@at", box updatedAt ]
            |> ignore

            Ok())

    let internal capabilityWorkInThreadSql =
        "SELECT EXISTS(SELECT 1 FROM operations INDEXED BY "
        + TypedSchema.operationsReadyIndex
        + " WHERE thread_id = @thread AND kind = 'capability' AND state = 'open' AND ready_at <= @now);"

    let hasCapabilityWorkInThread store threadId now =
        readSnapshot store (fun connection transaction ->
            (scalarInt64 connection transaction capabilityWorkInThreadSql [ "@thread", box threadId; "@now", box now ]) = 1L)

    let threadNeedsTerminalCleanup store threadId =
        readSnapshot store (fun connection transaction ->
            (scalarInt64
                connection
                transaction
                "SELECT EXISTS(SELECT 1 FROM operations WHERE thread_id = @thread AND state <> 'settled');"
                [ "@thread", box threadId ]) = 1L)

    let hasWaitingReminder store reminderId =
        readSnapshot store (fun connection transaction ->
            (scalarInt64
                connection
                transaction
                "SELECT EXISTS(SELECT 1 FROM operations WHERE subject_id = @id AND state = 'open');"
                [ "@id", box reminderId ]) = 1L)

    let blockOperation store operationId problem updatedAt =
        protect store (fun connection transaction ->
            let changed =
                execute
                    connection
                    transaction
                    "UPDATE operations SET state = 'blocked', problem = @problem, ready_at = @at, updated_at = @at WHERE id = @id AND state = 'open' AND NOT EXISTS (SELECT 1 FROM attempts WHERE operation_id = @id AND completed_at IS NULL);"
                    [ "@problem", box problem; "@at", box updatedAt; "@id", box operationId ]

            if changed = 1 then
                Ok()
            else
                Error AgentStoreFailure.Conflict)
