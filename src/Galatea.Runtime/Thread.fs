namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type ThreadLimitsError =
    | InvalidWorkingDirectoryLimit
    | InvalidStorageLimit

type ThreadLimits =
    private
        { maximumWorkingDirectoryUtf8BytesValue: int64
          totalCapacityUnitsValue: int64 }

module ThreadLimits =

    let tryCreate maximumWorkingDirectoryUtf8Bytes totalCapacityUnits =
        if maximumWorkingDirectoryUtf8Bytes <= 0L then
            Error ThreadLimitsError.InvalidWorkingDirectoryLimit
        elif totalCapacityUnits < 0L then
            Error ThreadLimitsError.InvalidStorageLimit
        else
            Ok
                { maximumWorkingDirectoryUtf8BytesValue = maximumWorkingDirectoryUtf8Bytes
                  totalCapacityUnitsValue = totalCapacityUnits }

    let maximumWorkingDirectoryUtf8Bytes limits =
        limits.maximumWorkingDirectoryUtf8BytesValue

    let internal totalCapacityUnits limits = limits.totalCapacityUnitsValue

[<RequireQualifiedAccess>]
type ThreadFailure =
    | InvalidWorkingDirectory
    | Missing
    | StorageCapacityExhausted
    | RevisionExhausted
    | IdentityFailure of IdentityError
    | CorruptStore of message: string
    | StorageFailure of message: string

type ThreadError =
    { threadId: ThreadId option
      reason: ThreadFailure }

module internal ThreadActivity =

    let private capacityPredicates =
        [ "EXISTS (SELECT 1 FROM events e WHERE e.thread_id = t.thread_id AND e.status = 'pending')"
          "EXISTS (SELECT 1 FROM model_calls m WHERE m.thread_id = t.thread_id AND m.status = 'recorded')"
          "EXISTS (SELECT 1 FROM actions a WHERE a.thread_id = t.thread_id AND a.status IN ('recorded', 'authorized', 'open'))"
          "EXISTS (SELECT 1 FROM subagents s WHERE s.child_thread_id = t.thread_id AND s.status IN ('running', 'cancel_requested'))" ]

    let private capacityPredicate = String.concat " OR " capacityPredicates

    let statusPredicate =
        String.concat
            " OR "
            (capacityPredicates
             @ [ "EXISTS (SELECT 1 FROM reminders r WHERE r.thread_id = t.thread_id AND r.status = 'active' AND r.next_scheduled_at <= @active_at)" ])

    let statusParameters (Instant activeAt) = [ "@active_at", box activeAt ]

    let countExcluding connection transaction thread =
        Rows.scalarInt64
            connection
            transaction
            ("SELECT COUNT(*) FROM threads t WHERE t.thread_id <> @excluded_thread_id AND ("
             + capacityPredicate
             + ");")
            [ "@excluded_thread_id", box (ThreadId.toText thread) ]

module Thread =

    let private error threadId reason =
        Error { threadId = threadId; reason = reason }

    let private protect threadId work =
        try
            work ()
        with
        | :? InvalidOperationException as failure -> error threadId (ThreadFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error threadId (ThreadFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error threadId (ThreadFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error threadId (ThreadFailure.StorageFailure failure.Message)

    let private workingDirectory limits value =
        match ExactText.tryCreate (ThreadLimits.maximumWorkingDirectoryUtf8Bytes limits) value with
        | Error _ -> Error ThreadFailure.InvalidWorkingDirectory
        | Ok text ->
            match NonBlankText.tryCreate text with
            | Error _ -> Error ThreadFailure.InvalidWorkingDirectory
            | Ok directory -> Ok directory

    let private storageUsed (connection: SqliteConnection) (transaction: SqliteTransaction) =
        Rows.scalarInt64
            connection
            transaction
            "SELECT ordinary_admission_units + retained_record_units + open_reserve_units + protected_reserve_units FROM resource_usage WHERE singleton = 1;"
            []

    let private threadCapacity agent threadId workingDirectory =
        128L
        + int64 (Utf8.byteCount (AgentId.toText (Agent.id agent)))
        + int64 (Utf8.byteCount (ThreadId.toText threadId))
        + (workingDirectory |> NonBlankText.text |> ExactText.utf8ByteLength)

    let private loadInTransaction
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        threadId
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT revision, event_position, working_directory, working_directory_utf8_bytes FROM threads WHERE thread_id = @thread_id AND agent_id = @agent_id;"

        Rows.parameter command "@thread_id" (ThreadId.toText threadId)
        Rows.parameter command "@agent_id" (agent |> Agent.id |> AgentId.toText)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let revision =
                Revision.tryCreate (reader.GetInt64(0))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored thread revision: %A" failure))

            let position =
                EventPosition.tryCreate (reader.GetInt64(1))
                |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored event position: %A" failure))

            let directory =
                workingDirectory limits (reader.GetString(2))
                |> Result.defaultWith (fun _ -> invalidOp "invalid stored thread working directory")

            if ExactText.utf8ByteLength (NonBlankText.text directory) <> reader.GetInt64(3) then
                invalidOp "stored thread working-directory length is inconsistent"

            if reader.Read() then
                invalidOp "a thread identity has duplicate rows"

            Some(ThreadContext.create threadId revision position directory)

    let internal createInTransaction
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        threadId
        directory
        =
        match workingDirectory limits directory with
        | Error failure -> error (Some threadId) failure
        | Ok workingDirectory ->
            match loadInTransaction limits agent connection transaction threadId with
            | Some _ -> error (Some threadId) (ThreadFailure.CorruptStore "thread identity already exists")
            | None ->
                let capacityUnits = threadCapacity agent threadId workingDirectory
                let used = storageUsed connection transaction

                if
                    capacityUnits > ThreadLimits.totalCapacityUnits limits
                    || used > ThreadLimits.totalCapacityUnits limits - capacityUnits
                then
                    error (Some threadId) ThreadFailure.StorageCapacityExhausted
                else
                    Rows.execute
                        connection
                        transaction
                        "INSERT INTO threads(thread_id, agent_id, revision, event_position, history_count, working_directory, working_directory_utf8_bytes) VALUES (@thread_id, @agent_id, 0, 0, 0, @working_directory, @working_directory_utf8_bytes);"
                        [ "@thread_id", box (ThreadId.toText threadId)
                          "@agent_id", box (agent |> Agent.id |> AgentId.toText)
                          "@working_directory", box (workingDirectory |> NonBlankText.text |> ExactText.value)
                          "@working_directory_utf8_bytes",
                          box (workingDirectory |> NonBlankText.text |> ExactText.utf8ByteLength) ]
                    |> ignore

                    let usageUpdated =
                        Rows.execute
                            connection
                            transaction
                            "UPDATE resource_usage SET retained_record_units = retained_record_units + @capacity_units WHERE singleton = 1 AND retained_record_units <= @ceiling;"
                            [ "@capacity_units", box capacityUnits
                              "@ceiling", box (Int64.MaxValue - capacityUnits) ]

                    if usageUpdated <> 1 then
                        invalidOp "thread creation accounting could not be applied"

                    let initialPosition =
                        EventPosition.tryCreate 0L
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "invalid initial event position: %A" failure))

                    Ok(ThreadContext.create threadId Revision.initial initialPosition workingDirectory)

    let openExisting limits agent threadId =
        protect (Some threadId) (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (agent |> Agent.store)

            use transaction = connection.BeginTransaction(true)

            match loadInTransaction limits agent connection transaction threadId with
            | None -> error (Some threadId) ThreadFailure.Missing
            | Some thread ->
                transaction.Commit()
                Ok thread)

    let create limits agent directory =
        match workingDirectory limits directory with
        | Error failure -> error None failure
        | Ok _ ->
            let identity =
                ThreadId.derive [ agent |> Agent.id |> AgentId.toText; "thread"; Guid.NewGuid().ToString("N") ]

            match identity with
            | Error failure -> error None (ThreadFailure.IdentityFailure failure)
            | Ok threadId ->
                protect (Some threadId) (fun () ->
                    use connection =
                        Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

                    use transaction = connection.BeginTransaction(false)

                    match createInTransaction limits agent connection transaction threadId directory with
                    | Error failure -> Error failure
                    | Ok thread ->
                        transaction.Commit()
                        Ok thread)

    let setWorkingDirectory limits agent threadId directory =
        match workingDirectory limits directory with
        | Error failure -> error (Some threadId) failure
        | Ok nextDirectory ->
            protect (Some threadId) (fun () ->
                use connection =
                    Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

                use transaction = connection.BeginTransaction(false)

                match loadInTransaction limits agent connection transaction threadId with
                | None -> error (Some threadId) ThreadFailure.Missing
                | Some current when ThreadContext.workingDirectory current = nextDirectory ->
                    transaction.Commit()
                    Ok current
                | Some current ->
                    let priorBytes =
                        current
                        |> ThreadContext.workingDirectory
                        |> NonBlankText.text
                        |> ExactText.utf8ByteLength

                    let nextBytes = nextDirectory |> NonBlankText.text |> ExactText.utf8ByteLength

                    let increase = max 0L (nextBytes - priorBytes)
                    let used = storageUsed connection transaction

                    if
                        increase > 0L
                        && (increase > ThreadLimits.totalCapacityUnits limits
                            || used > ThreadLimits.totalCapacityUnits limits - increase)
                    then
                        error (Some threadId) ThreadFailure.StorageCapacityExhausted
                    else
                        match Revision.next (ThreadContext.revision current) with
                        | Error _ -> error (Some threadId) ThreadFailure.RevisionExhausted
                        | Ok nextRevision ->
                            let updated =
                                Rows.execute
                                    connection
                                    transaction
                                    "UPDATE threads SET revision = @next_revision, working_directory = @working_directory, working_directory_utf8_bytes = @working_directory_utf8_bytes WHERE thread_id = @thread_id AND agent_id = @agent_id AND revision = @current_revision;"
                                    [ "@next_revision", box (Revision.toInt64 nextRevision)
                                      "@working_directory", box (nextDirectory |> NonBlankText.text |> ExactText.value)
                                      "@working_directory_utf8_bytes", box nextBytes
                                      "@thread_id", box (ThreadId.toText threadId)
                                      "@agent_id", box (agent |> Agent.id |> AgentId.toText)
                                      "@current_revision", box (current |> ThreadContext.revision |> Revision.toInt64) ]

                            if updated <> 1 then
                                invalidOp "thread revision changed during working-directory update"

                            let delta = nextBytes - priorBytes

                            let usageUpdated =
                                if delta >= 0L then
                                    Rows.execute
                                        connection
                                        transaction
                                        "UPDATE resource_usage SET retained_record_units = retained_record_units + @increase WHERE singleton = 1 AND retained_record_units <= @ceiling;"
                                        [ "@increase", box delta; "@ceiling", box (Int64.MaxValue - delta) ]
                                else
                                    Rows.execute
                                        connection
                                        transaction
                                        "UPDATE resource_usage SET retained_record_units = retained_record_units - @decrease WHERE singleton = 1 AND retained_record_units >= @decrease;"
                                        [ "@decrease", box -delta ]

                            if usageUpdated <> 1 then
                                invalidOp "thread update accounting could not be applied"

                            transaction.Commit()

                            Ok(
                                ThreadContext.create
                                    threadId
                                    nextRevision
                                    (ThreadContext.position current)
                                    nextDirectory
                            ))
