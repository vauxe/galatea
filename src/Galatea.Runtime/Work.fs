namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type WorkLimitsError = InvalidMaximumCandidates

type WorkLimits = private WorkLimits of int

module WorkLimits =
    let tryCreate maximumCandidates =
        if maximumCandidates < 1 || maximumCandidates >= Int32.MaxValue then
            Error WorkLimitsError.InvalidMaximumCandidates
        else
            Ok(WorkLimits maximumCandidates)

    let maximumCandidates (WorkLimits value) = value

[<RequireQualifiedAccess>]
type WorkFailure =
    | CandidateLimitExceeded
    | Reminder of ReminderError
    | Dispatcher of DispatcherFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type WorkError = { reason: WorkFailure }

[<RequireQualifiedAccess>]
type ActionWorkKind =
    | Reply
    | InternalContinuation
    | Tool of ToolContractKey

[<RequireQualifiedAccess>]
type ActionWorkStatus =
    | Recorded
    | Active
    | Complete

type ActionWork =
    private
        { kindValue: ActionWorkKind
          statusValue: ActionWorkStatus }

module ActionWork =
    let kind work = work.kindValue
    let status work = work.statusValue

module Work =

    let private error reason = Error { reason = reason }

    [<Literal>]
    let private eventWorkSql =
        "SELECT e.event_id AS work_identity, e.admission_position AS work_position, COALESCE((SELECT MAX(m.attempt_number) FROM model_calls m WHERE m.event_id = e.event_id), 0) AS work_version FROM events e WHERE e.status = 'pending' AND NOT EXISTS (SELECT 1 FROM subagents s WHERE s.child_thread_id = e.thread_id AND s.status IN ('running', 'cancel_requested')) AND NOT EXISTS (SELECT 1 FROM actions o WHERE o.thread_id = e.thread_id AND o.status IN ('recorded', 'authorized', 'open') ORDER BY o.history_position LIMIT 1 OFFSET @open_operation_limit)"

    [<Literal>]
    let private actionWorkSql =
        "SELECT action_id AS work_identity, history_position AS work_position, 0 AS work_version FROM actions WHERE status = 'recorded'"

    [<Literal>]
    let private reminderWorkSql =
        "SELECT r.reminder_id AS work_identity, r.reminder_position AS work_position, r.revision AS work_version FROM reminders r WHERE r.status = 'active' AND r.backlog_first_sequence IS NOT NULL AND NOT EXISTS (SELECT 1 FROM reminder_occurrences o WHERE o.reminder_id = r.reminder_id AND o.status = 'pending')"

    [<Literal>]
    let private recoveryWorkSql =
        "SELECT a.action_id AS work_identity, a.history_position AS work_position, COALESCE((SELECT MAX(t.attempt_number) FROM action_attempts t WHERE t.action_id = a.action_id), 0) AS work_version FROM actions a WHERE a.status IN ('authorized', 'open') AND NOT EXISTS (SELECT 1 FROM action_changes c WHERE c.action_id = a.action_id AND c.kind = 'recovery_exhausted')"

    let private pruneStaleBlockers connection transaction =
        Rows.execute
            connection
            transaction
            "DELETE FROM scheduler_turns WHERE status = 'blocked' AND NOT EXISTS (SELECT 1 FROM reminder_occurrences WHERE scheduler_turn_number = scheduler_turns.turn_number) AND NOT ((work_kind = 'event' AND EXISTS (SELECT 1 FROM events e WHERE e.event_id = scheduler_turns.work_identity AND e.admission_position = scheduler_turns.work_position AND e.status = 'pending' AND COALESCE((SELECT MAX(m.attempt_number) FROM model_calls m WHERE m.event_id = e.event_id), 0) = scheduler_turns.work_version)) OR (work_kind = 'action' AND scheduler_turns.work_version = 0 AND EXISTS (SELECT 1 FROM actions a WHERE a.action_id = scheduler_turns.work_identity AND a.history_position = scheduler_turns.work_position AND a.status = 'recorded')) OR (work_kind = 'reminder' AND EXISTS (SELECT 1 FROM reminders r WHERE r.reminder_id = scheduler_turns.work_identity AND r.reminder_position = scheduler_turns.work_position AND r.revision = scheduler_turns.work_version AND r.status = 'active' AND r.backlog_first_sequence IS NOT NULL AND NOT EXISTS (SELECT 1 FROM reminder_occurrences o WHERE o.reminder_id = r.reminder_id AND o.status = 'pending'))) OR (work_kind = 'recovery' AND EXISTS (SELECT 1 FROM actions a WHERE a.action_id = scheduler_turns.work_identity AND a.history_position = scheduler_turns.work_position AND a.status IN ('authorized', 'open') AND COALESCE((SELECT MAX(t.attempt_number) FROM action_attempts t WHERE t.action_id = a.action_id), 0) = scheduler_turns.work_version AND NOT EXISTS (SELECT 1 FROM action_changes c WHERE c.action_id = a.action_id AND c.kind = 'recovery_exhausted'))));"
            []
        |> ignore

    let private actionStatus =
        function
        | "recorded" -> ActionWorkStatus.Recorded
        | "authorized"
        | "open" -> ActionWorkStatus.Active
        | "settled"
        | "delivered" -> ActionWorkStatus.Complete
        | value -> invalidOp (sprintf "stored action status is invalid: %s" value)

    let openAction agent actionId =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use command = connection.CreateCommand()

            command.CommandText <-
                "SELECT intent_kind, tool_name, tool_digest, status FROM actions WHERE action_id = @action_id;"

            Rows.parameter command "@action_id" (ActionId.toText actionId)
            use reader = command.ExecuteReader()

            if not (reader.Read()) then
                Ok None
            else
                let kind =
                    match reader.GetString(0) with
                    | "reply" -> ActionWorkKind.Reply
                    | "internal_continuation" -> ActionWorkKind.InternalContinuation
                    | "tool_call" ->
                        let name =
                            ExactText.tryCreate 64L (reader.GetString(1))
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "stored action tool name is invalid: %A" failure))
                            |> NonBlankText.tryCreate
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "stored action tool name is invalid: %A" failure))

                        let digest =
                            ContentDigest.tryParse (reader.GetString(2))
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "stored action tool digest is invalid: %A" failure))

                        ActionWorkKind.Tool(ToolContractKey.create name digest)
                    | value -> invalidOp (sprintf "stored action kind is invalid: %s" value)

                let status = actionStatus (reader.GetString(3))

                if reader.Read() then
                    invalidOp "action work identity has duplicate rows"

                Ok(
                    Some
                        { kindValue = kind
                          statusValue = status }
                )
        with
        | :? InvalidOperationException as failure -> error (WorkFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error (WorkFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error (WorkFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error (WorkFailure.StorageFailure failure.Message)

    let requiredOpenOperations limits stateLimits agent thread =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT action_id, content_id FROM actions WHERE thread_id = @thread_id AND status IN ('recorded', 'authorized', 'open') ORDER BY history_position LIMIT @limit;"

            Rows.parameter command "@thread_id" (ThreadId.toText thread)
            Rows.parameter command "@limit" (WorkLimits.maximumCandidates limits + 1)

            let rows =
                use reader = command.ExecuteReader()
                let values = ResizeArray<string * string>()

                while reader.Read() do
                    values.Add(reader.GetString(0), reader.GetString(1))

                List.ofSeq values

            if rows.Length > WorkLimits.maximumCandidates limits then
                error WorkFailure.CandidateLimitExceeded
            else
                let contentLimits = StateLimits.content stateLimits

                let items =
                    rows
                    |> List.map (fun (actionIdentity, contentIdentity) ->
                        let action =
                            ActionId.tryParse actionIdentity
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "stored open action identity is invalid: %A" failure))

                        let content =
                            Rows.loadContent connection transaction contentLimits contentIdentity
                            |> StateContent.tryCreate contentLimits
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "stored open action content is invalid: %A" failure))

                        RequiredContextItem.create (RequiredContextRef.OpenOperation action) Revision.initial content)

                transaction.Commit()
                Ok items
        with
        | :? InvalidOperationException as failure -> error (WorkFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error (WorkFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error (WorkFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error (WorkFailure.StorageFailure failure.Message)

    let private compareKey (leftPosition, leftIdentity) (rightPosition, rightIdentity) =
        let position = compare leftPosition rightPosition

        if position <> 0 then
            position
        else
            StringComparer.Ordinal.Compare(leftIdentity, rightIdentity)

    let private candidateKey candidate =
        SchedulerCandidate.position candidate, SchedulerCandidate.identity candidate

    let private readCandidates
        openOperationLimit
        maximum
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        kind
        sourceSql
        lower
        upper
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT work_identity, work_position, work_version FROM ("
            + sourceSql
            + ") AS work WHERE (@has_lower = 0 OR work_position > @lower_position OR (work_position = @lower_position AND work_identity > @lower_identity)) AND (@has_upper = 0 OR work_position < @upper_position OR (work_position = @upper_position AND work_identity <= @upper_identity)) ORDER BY work_position, work_identity LIMIT @limit;"

        let lowerPosition, lowerIdentity = lower |> Option.defaultValue (0L, "")
        let upperPosition, upperIdentity = upper |> Option.defaultValue (0L, "")
        Rows.parameter command "@has_lower" (if Option.isSome lower then 1 else 0)
        Rows.parameter command "@lower_position" lowerPosition
        Rows.parameter command "@lower_identity" lowerIdentity
        Rows.parameter command "@has_upper" (if Option.isSome upper then 1 else 0)
        Rows.parameter command "@upper_position" upperPosition
        Rows.parameter command "@upper_identity" upperIdentity
        Rows.parameter command "@open_operation_limit" openOperationLimit
        Rows.parameter command "@limit" maximum
        use reader = command.ExecuteReader()
        let candidates = ResizeArray<SchedulerCandidate>()

        while reader.Read() do
            candidates.Add(
                SchedulerCandidate.tryCreate kind (reader.GetString(0)) (reader.GetInt64(1)) (reader.GetInt64(2)) None
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored scheduler candidate is invalid: %A" failure))
            )

        List.ofSeq candidates

    let private candidateWindow maximum read cursor =
        let last = cursor.lastPosition, cursor.lastIdentity
        let ceiling = cursor.ceilingPosition, cursor.ceilingIdentity

        let afterCeiling limit =
            if cursor.ceilingPosition = 0L || limit = 0 then
                []
            else
                read limit (Some ceiling) None

        if cursor.ceilingPosition <> 0L && compareKey last ceiling < 0 then
            let activeLimit = if maximum = 1 then 1 else maximum - 1
            let active = read activeLimit (Some last) (Some ceiling)
            let after = afterCeiling (maximum - active.Length)
            let candidates = active @ after

            if List.isEmpty candidates then
                read maximum None None
            else
                candidates
        else
            let after = afterCeiling maximum

            if List.isEmpty after then read maximum None None else after

    let private inMemoryWindow maximum cursor candidates =
        let ordered =
            candidates
            |> List.sortWith (fun left right -> compareKey (candidateKey left) (candidateKey right))

        let read limit lower upper =
            ordered
            |> List.filter (fun candidate ->
                let key = candidateKey candidate

                lower |> Option.forall (fun boundary -> compareKey key boundary > 0)
                && upper |> Option.forall (fun boundary -> compareKey key boundary <= 0))
            |> List.truncate limit

        candidateWindow maximum read cursor

    let private interleave maximum cursor byKind =
        let queues =
            ScheduledWorkKind.after cursor.lastKind
            |> List.map (fun kind -> Map.find kind byKind |> List.toArray)
            |> List.toArray

        [ let mutable offset = 0
          let mutable remaining = maximum
          let mutable found = true

          while remaining > 0 && found do
              found <- false

              for queue in queues do
                  if remaining > 0 && offset < queue.Length then
                      yield queue[offset]
                      remaining <- remaining - 1
                      found <- true

              offset <- offset + 1 ]

    let candidates limits reminderLimits dispatcher now =
        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> error (WorkFailure.Dispatcher failure.reason)
        | Ok operationLease ->
            use _operationLease = operationLease

            match Reminders.refresh reminderLimits dispatcher now with
            | Error failure -> error (WorkFailure.Reminder failure)
            | Ok reminders ->
                try
                    let agent = Dispatcher.agent dispatcher

                    use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                    use transaction = connection.BeginTransaction(false)

                    if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
                        error (WorkFailure.Dispatcher DispatcherFailure.NotActive)
                    else
                        pruneStaleBlockers connection transaction
                        let cursor = Scheduler.collectionCursorInTransaction connection transaction
                        let maximum = WorkLimits.maximumCandidates limits

                        let collect kind sourceSql =
                            let kindCursor = Map.find kind cursor.byKind

                            candidateWindow
                                maximum
                                (fun limit lower upper ->
                                    readCandidates maximum limit connection transaction kind sourceSql lower upper)
                                kindCursor

                        let events = collect ScheduledWorkKind.Event eventWorkSql

                        let actions = collect ScheduledWorkKind.Action actionWorkSql

                        let recovery = collect ScheduledWorkKind.Recovery recoveryWorkSql

                        let reminderCursor = Map.find ScheduledWorkKind.Reminder cursor.byKind
                        let reminders = inMemoryWindow maximum reminderCursor reminders

                        let combined =
                            Map.ofList
                                [ ScheduledWorkKind.Event, events
                                  ScheduledWorkKind.Action, actions
                                  ScheduledWorkKind.Reminder, reminders
                                  ScheduledWorkKind.Recovery, recovery ]
                            |> interleave maximum cursor

                        transaction.Commit()
                        Ok combined
                with
                | :? InvalidOperationException as failure -> error (WorkFailure.CorruptStore failure.Message)
                | :? SqliteException as failure -> error (WorkFailure.StorageFailure failure.Message)
                | :? IOException as failure -> error (WorkFailure.StorageFailure failure.Message)
                | :? UnauthorizedAccessException as failure -> error (WorkFailure.StorageFailure failure.Message)

    let nextWakeAt limits agent =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use command = connection.CreateCommand()

            let tagged kind source =
                "SELECT '"
                + kind
                + "' AS work_kind, work_identity, work_position, work_version FROM ("
                + source
                + ")"

            command.CommandText <-
                "WITH current_work AS ("
                + tagged "event" eventWorkSql
                + " UNION ALL "
                + tagged "action" actionWorkSql
                + " UNION ALL "
                + tagged "reminder" reminderWorkSql
                + " UNION ALL "
                + tagged "recovery" recoveryWorkSql
                + "), latest_retries AS (SELECT s.work_kind, s.work_identity, s.work_position, s.work_version, s.retry_at FROM scheduler_turns s WHERE s.status = 'blocked' AND s.retry_at IS NOT NULL AND NOT EXISTS (SELECT 1 FROM scheduler_turns later WHERE later.work_kind = s.work_kind AND later.work_identity = s.work_identity AND later.turn_number > s.turn_number)) SELECT MIN(due_at) FROM (SELECT r.next_scheduled_at AS due_at FROM reminders r WHERE r.status = 'active' AND r.next_scheduled_at IS NOT NULL AND NOT EXISTS (SELECT 1 FROM reminder_occurrences o WHERE o.reminder_id = r.reminder_id AND o.status = 'pending') UNION ALL SELECT s.retry_at AS due_at FROM latest_retries s JOIN current_work w ON w.work_kind = s.work_kind AND w.work_identity = s.work_identity AND w.work_position = s.work_position AND w.work_version = s.work_version);"

            Rows.parameter command "@open_operation_limit" (WorkLimits.maximumCandidates limits)

            match command.ExecuteScalar() with
            | :? int64 as value -> Ok(Some(Instant value))
            | _ -> Ok None
        with
        | :? InvalidOperationException as failure -> error (WorkFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error (WorkFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error (WorkFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error (WorkFailure.StorageFailure failure.Message)
