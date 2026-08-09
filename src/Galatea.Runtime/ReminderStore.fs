namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open System.Text.Json
open Galatea.Core
open Microsoft.Data.Sqlite

module internal ReminderStore =

    exception private ReminderAbort of ReminderError

    let internal error action reminder turn reason =
        { actionId = action
          reminderId = reminder
          schedulerTurn = turn
          reason = reason }

    let internal abort action reminder turn reason =
        raise (ReminderAbort(error action reminder turn reason))

    let internal protect action reminder turn work =
        try
            work ()
        with
        | ReminderAbort failure -> Error failure
        | :? InvalidOperationException as failure ->
            Error(error action reminder turn (ReminderFailure.CorruptStore failure.Message))
        | :? SqliteException as failure ->
            Error(error action reminder turn (ReminderFailure.StorageFailure failure.Message))
        | :? IOException as failure ->
            Error(error action reminder turn (ReminderFailure.StorageFailure failure.Message))
        | :? UnauthorizedAccessException as failure ->
            Error(error action reminder turn (ReminderFailure.StorageFailure failure.Message))

    let internal withDispatcher dispatcher action reminder turn work =
        match Dispatcher.beginAuthorization dispatcher with
        | Error failure -> Error(error action reminder turn (ReminderFailure.Dispatcher failure.reason))
        | Ok operationLease ->
            use _operationLease = operationLease
            work (Dispatcher.agent dispatcher)

    let internal ensureCurrent dispatcher action reminder turn connection transaction =
        if not (Dispatcher.isCurrentInTransaction connection transaction dispatcher) then
            abort action reminder turn (ReminderFailure.Dispatcher DispatcherFailure.NotActive)

    let internal instantValue (Instant value) = value
    let internal optionalInstant = Option.map Instant

    let internal dbOptional value =
        value |> Option.map box |> Option.defaultValue (box DBNull.Value)

    let internal retain
        limits
        action
        reminder
        turn
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        units
        =
        let admission = ReminderLimits.admission limits

        let used =
            Rows.scalarInt64
                connection
                transaction
                "SELECT ordinary_admission_units + retained_record_units + open_reserve_units + protected_reserve_units FROM resource_usage WHERE singleton = 1;"
                []

        let available =
            AdmissionLimits.totalCapacityUnits admission
            - AdmissionLimits.recoveryReserveUnits admission

        if units < 0L || units > available || used > available - units then
            abort action reminder turn ReminderFailure.StorageCapacityExhausted

        let updated =
            Rows.execute
                connection
                transaction
                "UPDATE resource_usage SET retained_record_units = retained_record_units + @units WHERE singleton = 1 AND retained_record_units <= @ceiling;"
                [ "@units", box units; "@ceiling", box (Int64.MaxValue - units) ]

        if updated <> 1 then
            invalidOp "reminder storage accounting could not be applied"

    let internal creationUnits action reminder creation =
        256L
        + int64 (Utf8.byteCount (ActionId.toText action))
        + int64 (Utf8.byteCount (ReminderId.toText reminder))
        + (Codec.encode creation).LongLength

    let internal commandUnits action reminder =
        192L
        + int64 (Utf8.byteCount (ActionId.toText action))
        + int64 (Utf8.byteCount (ReminderId.toText reminder))

    let internal occurrenceUnits reminder occurrence event =
        256L
        + int64 (Utf8.byteCount (ReminderId.toText reminder))
        + int64 (Utf8.byteCount (ReminderOccurrenceId.toText occurrence))
        + int64 (Utf8.byteCount (EventId.toText event))

    let internal statusText =
        function
        | ReminderStatus.Active -> "active"
        | ReminderStatus.Completed -> "completed"
        | ReminderStatus.Cancelled -> "cancelled"

    let internal parseStatus =
        function
        | "active" -> ReminderStatus.Active
        | "completed" -> ReminderStatus.Completed
        | "cancelled" -> ReminderStatus.Cancelled
        | _ -> invalidOp "stored reminder status is invalid"

    let internal skippedText =
        function
        | ReminderSkippedTimeResolution.OffsetBefore -> "offset_before"
        | ReminderSkippedTimeResolution.OffsetAfter -> "offset_after"

    let internal parseSkipped =
        function
        | "offset_before" -> ReminderSkippedTimeResolution.OffsetBefore
        | "offset_after" -> ReminderSkippedTimeResolution.OffsetAfter
        | _ -> invalidOp "stored skipped local-time resolution is invalid"

    let internal repeatedText =
        function
        | ReminderRepeatedTimeResolution.Earlier -> "earlier"
        | ReminderRepeatedTimeResolution.Later -> "later"

    let internal parseRepeated =
        function
        | "earlier" -> ReminderRepeatedTimeResolution.Earlier
        | "later" -> ReminderRepeatedTimeResolution.Later
        | _ -> invalidOp "stored repeated local-time resolution is invalid"

    let internal commandKindText =
        function
        | ReminderCommandKind.Create -> "create"
        | ReminderCommandKind.Cancel -> "cancel"

    let internal parseCommandKind =
        function
        | "create" -> ReminderCommandKind.Create
        | "cancel" -> ReminderCommandKind.Cancel
        | _ -> invalidOp "stored reminder command kind is invalid"

    let internal commandOutcomeText =
        function
        | ReminderCommandOutcome.Created -> "created"
        | ReminderCommandOutcome.Cancelled -> "cancelled"
        | ReminderCommandOutcome.AlreadyInactive -> "already_inactive"

    let internal parseCommandOutcome =
        function
        | "created" -> ReminderCommandOutcome.Created
        | "cancelled" -> ReminderCommandOutcome.Cancelled
        | "already_inactive" -> ReminderCommandOutcome.AlreadyInactive
        | _ -> invalidOp "stored reminder command outcome is invalid"

    let internal readOptionalInt64 (reader: SqliteDataReader) index =
        if reader.IsDBNull index then
            None
        else
            Some(reader.GetInt64 index)

    let internal storedCalendar action reminder turn anchorTicks timeZone months days skipped repeated =
        let step =
            ReminderCalendarStep.tryCreate months days
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "stored calendar step is invalid: %A" failure))

        match
            ReminderCalendarRule.tryCreate
                (DateTime(anchorTicks, DateTimeKind.Unspecified))
                timeZone
                step
                (parseSkipped skipped)
                (parseRepeated repeated)
        with
        | Ok rule ->
            ReminderSchedule.tryCreateCalendar rule
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "stored calendar schedule is invalid: %A" failure))
        | Error ReminderCalendarRuleError.InvalidTimeZone ->
            abort
                action
                reminder
                turn
                (ReminderFailure.ScheduleResolution ReminderOccurrenceResolutionError.TimeZoneUnavailable)
        | Error failure -> invalidOp (sprintf "stored calendar rule is invalid: %A" failure)

    let internal loadSchedule action reminder turn (reader: SqliteDataReader) =
        match reader.GetString(6) with
        | "one_time" ->
            ReminderSchedule.tryCreateOneTime (Instant(reader.GetInt64(7)))
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "stored one-time schedule is invalid: %A" failure))
        | "elapsed" ->
            ReminderSchedule.tryCreateElapsed (Instant(reader.GetInt64(8))) (reader.GetInt64(9))
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "stored elapsed schedule is invalid: %A" failure))
        | "calendar" ->
            storedCalendar
                action
                reminder
                turn
                (reader.GetInt64(10))
                (reader.GetString(11))
                (reader.GetInt32(13))
                (reader.GetInt32(14))
                (reader.GetString(15))
                (reader.GetString(16))
        | _ -> invalidOp "stored reminder schedule kind is invalid"

    let internal loadReminderWith
        limits
        action
        reminderContext
        turn
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        whereClause
        parameterName
        parameterValue
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT r.reminder_id, r.reminder_position, r.thread_id, r.creating_action_id, r.revision, r.content_id, r.schedule_kind, r.one_time_at, r.elapsed_first_at, r.elapsed_interval_ms, r.calendar_anchor_ticks, r.calendar_time_zone, r.calendar_time_zone_utf8_bytes, r.calendar_months, r.calendar_days, r.calendar_skipped, r.calendar_repeated, r.status, r.next_sequence, r.next_scheduled_at, r.backlog_first_sequence, r.backlog_last_sequence, r.backlog_count, r.backlog_first_at, r.backlog_last_at, r.created_at, r.cancelled_at, EXISTS(SELECT 1 FROM reminder_occurrences o WHERE o.reminder_id = r.reminder_id AND o.status = 'pending') FROM reminders r WHERE "
            + whereClause
            + ";"

        Rows.parameter command parameterName parameterValue
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let reminderId =
                ReminderId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored reminder identity is invalid: %A" failure))

            let thread =
                ThreadId.tryParse (reader.GetString(2))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored reminder thread is invalid: %A" failure))

            let creatingAction =
                ActionId.tryParse (reader.GetString(3))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored reminder action is invalid: %A" failure))

            let schedule = loadSchedule action (Some reminderId) turn reader

            let missed =
                match readOptionalInt64 reader 20 with
                | None -> None
                | Some first ->
                    let last = reader.GetInt64(21)
                    let storedCount = reader.GetInt64(22)

                    let range =
                        ReminderDueRange.tryCreate
                            first
                            last
                            (Instant(reader.GetInt64(23)))
                            (Instant(reader.GetInt64(24)))
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "stored reminder backlog is invalid: %A" failure))

                    if ReminderDueRange.count range <> storedCount then
                        invalidOp "stored reminder backlog count is inconsistent"

                    Some range

            let contentId = reader.GetString(5)
            let contentLimits = ReminderLimits.content limits
            let cancelledAt = readOptionalInt64 reader 26 |> optionalInstant

            let reminder =
                Reminder.create
                    reminderId
                    (reader.GetInt64(1))
                    thread
                    creatingAction
                    (reader.GetInt64(4))
                    (Rows.loadContent connection transaction contentLimits contentId
                     |> StateContent.tryCreate contentLimits
                     |> Result.defaultWith (fun failure ->
                         invalidOp (sprintf "stored reminder content is invalid: %A" failure)))
                    schedule
                    (parseStatus (reader.GetString(17)))
                    (readOptionalInt64 reader 18)
                    (readOptionalInt64 reader 19 |> optionalInstant)
                    missed
                    (reader.GetInt64(27) = 1L)
                    (Instant(reader.GetInt64(25)))
                    cancelledAt

            if reader.Read() then
                invalidOp "a reminder selector returned duplicate rows"

            match reminderContext with
            | Some expected when Reminder.id reminder <> expected ->
                invalidOp "a reminder selector returned another reminder"
            | _ -> ()

            Some reminder

    let internal loadReminder limits action reminder turn connection transaction reminderId =
        loadReminderWith
            limits
            action
            (Some reminderId)
            turn
            connection
            transaction
            "r.reminder_id = @reminder_id"
            "@reminder_id"
            (ReminderId.toText reminderId)

    let internal tryLoadCommand (connection: SqliteConnection) (transaction: SqliteTransaction) actionId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT reminder_id, command_kind, outcome, recorded_at FROM reminder_commands WHERE action_id = @action_id;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let reminder =
                ReminderId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored reminder command identity is invalid: %A" failure))

            let result =
                ReminderCommandResult.create
                    actionId
                    reminder
                    (parseCommandKind (reader.GetString(1)))
                    (parseCommandOutcome (reader.GetString(2)))
                    (Instant(reader.GetInt64(3)))

            if reader.Read() then
                invalidOp "a reminder action has duplicate command rows"

            Some result

    let internal actionContext
        dispatcher
        agent
        action
        reminder
        turn
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (attempt: ActionAttempt)
        =
        let actionId = ActionAttempt.action attempt

        if
            Agent.id (ActionAttempt.agent attempt) <> Agent.id agent
            || DispatchAuthorization.agent (ActionAttempt.authorization attempt)
               <> Agent.id agent
        then
            abort action reminder turn ReminderFailure.AttemptMismatch

        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT a.thread_id, a.status, aa.attempt_kind, aa.dispatcher_generation, aa.dispatcher_owner FROM actions a JOIN action_attempts aa ON aa.action_id = a.action_id WHERE a.action_id = @action_id AND aa.attempt_number = @attempt_number;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        Rows.parameter command "@attempt_number" (ActionAttempt.number attempt)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            abort action reminder turn ReminderFailure.AttemptMismatch

        let thread =
            ThreadId.tryParse (reader.GetString(0))
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored reminder command thread is invalid: %A" failure))

        let status = reader.GetString(1)
        let attemptKind = reader.GetString(2)
        let generation = reader.GetInt64(3)
        let owner = reader.GetString(4)
        let authorization = ActionAttempt.authorization attempt

        if reader.Read() then
            invalidOp "a reminder action attempt has duplicate rows"

        if
            not (String.Equals(attemptKind, "initial", StringComparison.Ordinal))
            || ActionAttempt.number attempt <> 1L
            || generation <> Dispatcher.generation dispatcher
            || generation <> DispatchAuthorization.dispatcherGeneration authorization
            || not (String.Equals(owner, Dispatcher.owner dispatcher |> DispatcherOwner.text, StringComparison.Ordinal))
            || not (
                String.Equals(
                    owner,
                    DispatchAuthorization.dispatcherOwner authorization |> DispatcherOwner.text,
                    StringComparison.Ordinal
                )
            )
        then
            abort action reminder turn ReminderFailure.AttemptMismatch

        thread, status

    let internal validateContent limits agent connection transaction content =
        let parts = StateContent.content content

        if List.isEmpty parts then
            abort None None None ReminderFailure.MissingContent

        match AgentContent.validate (ReminderLimits.payloadContent limits) parts with
        | Error failure -> abort None None None (ReminderFailure.InvalidContent failure)
        | Ok() -> ()

        for part in parts do
            match part with
            | AgentContent.Text _ -> ()
            | AgentContent.Media reference
            | AgentContent.Reference reference ->
                match
                    Content.validateInTransaction
                        ContentOperation.Validate
                        (ReminderLimits.content limits).maxReferencedBytes
                        (Agent.store agent)
                        connection
                        transaction
                        reference
                with
                | Ok _ -> ()
                | Error failure -> abort None None None (ReminderFailure.InvalidContentReference failure.reason)

        let contentId = Canonical.contentId parts

        Rows.insertContent connection transaction (ReminderLimits.content limits) contentId parts

        contentId

    let internal scheduleFields schedule =
        match ReminderSchedule.kind schedule with
        | ReminderScheduleKind.OneTime ->
            let at =
                schedule
                |> ReminderSchedule.oneTimeAt
                |> Option.defaultWith (fun () -> invalidOp "one-time schedule has no instant")
                |> instantValue

            [ "@schedule_kind", box "one_time"
              "@one_time_at", box at
              "@elapsed_first_at", box DBNull.Value
              "@elapsed_interval_ms", box DBNull.Value
              "@calendar_anchor_ticks", box DBNull.Value
              "@calendar_time_zone", box DBNull.Value
              "@calendar_time_zone_utf8_bytes", box DBNull.Value
              "@calendar_months", box DBNull.Value
              "@calendar_days", box DBNull.Value
              "@calendar_skipped", box DBNull.Value
              "@calendar_repeated", box DBNull.Value ]
        | ReminderScheduleKind.Elapsed ->
            let first, interval =
                schedule
                |> ReminderSchedule.elapsed
                |> Option.defaultWith (fun () -> invalidOp "elapsed schedule has no interval")

            [ "@schedule_kind", box "elapsed"
              "@one_time_at", box DBNull.Value
              "@elapsed_first_at", box (instantValue first)
              "@elapsed_interval_ms", box interval
              "@calendar_anchor_ticks", box DBNull.Value
              "@calendar_time_zone", box DBNull.Value
              "@calendar_time_zone_utf8_bytes", box DBNull.Value
              "@calendar_months", box DBNull.Value
              "@calendar_days", box DBNull.Value
              "@calendar_skipped", box DBNull.Value
              "@calendar_repeated", box DBNull.Value ]
        | ReminderScheduleKind.Calendar ->
            let calendar =
                schedule
                |> ReminderSchedule.calendar
                |> Option.defaultWith (fun () -> invalidOp "calendar schedule has no rule")

            let step = ReminderCalendarRule.step calendar
            let timeZone = ReminderCalendarRule.timeZone calendar

            [ "@schedule_kind", box "calendar"
              "@one_time_at", box DBNull.Value
              "@elapsed_first_at", box DBNull.Value
              "@elapsed_interval_ms", box DBNull.Value
              "@calendar_anchor_ticks", box (ReminderCalendarRule.anchor calendar).Ticks
              "@calendar_time_zone", box timeZone
              "@calendar_time_zone_utf8_bytes", box (Utf8.byteCount timeZone)
              "@calendar_months", box (ReminderCalendarStep.months step)
              "@calendar_days", box (ReminderCalendarStep.days step)
              "@calendar_skipped", box (ReminderCalendarRule.skippedTime calendar |> skippedText)
              "@calendar_repeated", box (ReminderCalendarRule.repeatedTime calendar |> repeatedText) ]

    let internal insertCommand connection transaction action reminder kind outcome recordedAt =
        Rows.execute
            connection
            transaction
            "INSERT INTO reminder_commands(action_id, command_kind, reminder_id, outcome, recorded_at) VALUES (@action_id, @command_kind, @reminder_id, @outcome, @recorded_at);"
            [ "@action_id", box (ActionId.toText action)
              "@command_kind", box (commandKindText kind)
              "@reminder_id", box (ReminderId.toText reminder)
              "@outcome", box (commandOutcomeText outcome)
              "@recorded_at", box (instantValue recordedAt) ]
        |> ignore

    let create limits dispatcher attempt creation =
        let actionId = ActionAttempt.action attempt

        withDispatcher dispatcher (Some actionId) None None (fun agent ->
            protect (Some actionId) None None (fun () ->
                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)
                ensureCurrent dispatcher (Some actionId) None None connection transaction

                let thread, actionStatus =
                    actionContext dispatcher agent (Some actionId) None None connection transaction attempt

                match tryLoadCommand connection transaction actionId with
                | Some command when ReminderCommandResult.kind command <> ReminderCommandKind.Create ->
                    abort (Some actionId) None None ReminderFailure.CommandConflict
                | Some command ->
                    let reminderId = ReminderCommandResult.reminder command

                    let reminder =
                        loadReminder limits (Some actionId) reminderId None connection transaction reminderId
                        |> Option.defaultWith (fun () -> invalidOp "a create command has no reminder")

                    if
                        Reminder.creatingAction reminder <> actionId
                        || Reminder.thread reminder <> thread
                        || Reminder.schedule reminder <> creation.schedule
                        || Reminder.content reminder <> creation.content
                        || Reminder.createdAt reminder <> creation.createdAt
                    then
                        abort (Some actionId) (Some reminderId) None ReminderFailure.CommandConflict

                    transaction.Commit()

                    Ok(ReminderCreateResult.create reminder ReminderWriteDisposition.Existing)
                | None ->
                    if not (String.Equals(actionStatus, "authorized", StringComparison.Ordinal)) then
                        abort (Some actionId) None None ReminderFailure.ActionNotAuthorized

                    let active =
                        Rows.scalarInt64
                            connection
                            transaction
                            "SELECT COUNT(*) FROM reminders WHERE status = 'active';"
                            []

                    if active >= int64 (ReminderLimits.maximumActive limits) then
                        abort (Some actionId) None None ReminderFailure.ActiveLimitExhausted

                    let reminderId =
                        ReminderId.derive [ AgentId.toText (Agent.id agent); ActionId.toText actionId ]
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "could not derive reminder identity: %A" failure))

                    let currentPosition =
                        Rows.scalarInt64
                            connection
                            transaction
                            "SELECT COALESCE(MAX(reminder_position), 0) FROM reminders;"
                            []

                    if currentPosition = Int64.MaxValue then
                        abort (Some actionId) (Some reminderId) None ReminderFailure.PositionExhausted

                    let firstScheduledAt =
                        match ReminderSchedule.tryOccurrence creation.schedule 1L with
                        | Ok(Some value) -> value
                        | Ok None -> invalidOp "a new reminder schedule has no first occurrence"
                        | Error failure ->
                            abort (Some actionId) (Some reminderId) None (ReminderFailure.ScheduleResolution failure)

                    retain
                        limits
                        (Some actionId)
                        (Some reminderId)
                        None
                        connection
                        transaction
                        (creationUnits actionId reminderId creation + commandUnits actionId reminderId)

                    let contentId = validateContent limits agent connection transaction creation.content

                    Rows.execute
                        connection
                        transaction
                        "INSERT INTO reminders(reminder_id, reminder_position, thread_id, creating_action_id, revision, content_id, schedule_kind, one_time_at, elapsed_first_at, elapsed_interval_ms, calendar_anchor_ticks, calendar_time_zone, calendar_time_zone_utf8_bytes, calendar_months, calendar_days, calendar_skipped, calendar_repeated, status, next_sequence, next_scheduled_at, backlog_first_sequence, backlog_last_sequence, backlog_count, backlog_first_at, backlog_last_at, created_at, cancelled_at, cancelled_by_action_id) VALUES (@reminder_id, @reminder_position, @thread_id, @creating_action_id, 0, @content_id, @schedule_kind, @one_time_at, @elapsed_first_at, @elapsed_interval_ms, @calendar_anchor_ticks, @calendar_time_zone, @calendar_time_zone_utf8_bytes, @calendar_months, @calendar_days, @calendar_skipped, @calendar_repeated, 'active', 1, @next_scheduled_at, NULL, NULL, NULL, NULL, NULL, @created_at, NULL, NULL);"
                        ([ "@reminder_id", box (ReminderId.toText reminderId)
                           "@reminder_position", box (currentPosition + 1L)
                           "@thread_id", box (ThreadId.toText thread)
                           "@creating_action_id", box (ActionId.toText actionId)
                           "@content_id", box contentId
                           "@next_scheduled_at", box (instantValue firstScheduledAt)
                           "@created_at", box (instantValue creation.createdAt) ]
                         @ scheduleFields creation.schedule)
                    |> ignore

                    insertCommand
                        connection
                        transaction
                        actionId
                        reminderId
                        ReminderCommandKind.Create
                        ReminderCommandOutcome.Created
                        creation.createdAt

                    let reminder =
                        loadReminder limits (Some actionId) reminderId None connection transaction reminderId
                        |> Option.defaultWith (fun () -> invalidOp "created reminder is missing")

                    transaction.Commit()

                    Ok(ReminderCreateResult.create reminder ReminderWriteDisposition.Created)))

    let cancel limits dispatcher attempt reminderId cancelledAt =
        let actionId = ActionAttempt.action attempt

        withDispatcher dispatcher (Some actionId) (Some reminderId) None (fun agent ->
            protect (Some actionId) (Some reminderId) None (fun () ->
                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)

                ensureCurrent dispatcher (Some actionId) (Some reminderId) None connection transaction

                let _, actionStatus =
                    actionContext
                        dispatcher
                        agent
                        (Some actionId)
                        (Some reminderId)
                        None
                        connection
                        transaction
                        attempt

                match tryLoadCommand connection transaction actionId with
                | Some command when
                    ReminderCommandResult.kind command <> ReminderCommandKind.Cancel
                    || ReminderCommandResult.reminder command <> reminderId
                    ->
                    abort (Some actionId) (Some reminderId) None ReminderFailure.CommandConflict
                | Some command ->
                    let outcome =
                        match ReminderCommandResult.outcome command with
                        | ReminderCommandOutcome.Cancelled -> ReminderCancellationOutcome.Cancelled
                        | ReminderCommandOutcome.AlreadyInactive -> ReminderCancellationOutcome.AlreadyInactive
                        | ReminderCommandOutcome.Created -> invalidOp "a cancel command has a create outcome"

                    let reminder =
                        loadReminder limits (Some actionId) reminderId None connection transaction reminderId
                        |> Option.defaultWith (fun () -> invalidOp "a cancellation command has no reminder")

                    transaction.Commit()

                    Ok(ReminderCancellationResult.create reminder outcome ReminderWriteDisposition.Existing)
                | None ->
                    if not (String.Equals(actionStatus, "authorized", StringComparison.Ordinal)) then
                        abort (Some actionId) (Some reminderId) None ReminderFailure.ActionNotAuthorized

                    let reminder =
                        loadReminder limits (Some actionId) reminderId None connection transaction reminderId
                        |> Option.defaultWith (fun () ->
                            abort (Some actionId) (Some reminderId) None ReminderFailure.MissingReminder)

                    let outcome, commandOutcome =
                        if Reminder.status reminder = ReminderStatus.Active then
                            if Reminder.revision reminder = Int64.MaxValue then
                                abort (Some actionId) (Some reminderId) None ReminderFailure.RevisionExhausted

                            let updated =
                                Rows.execute
                                    connection
                                    transaction
                                    "UPDATE reminders SET revision = revision + 1, status = 'cancelled', next_sequence = NULL, next_scheduled_at = NULL, cancelled_at = @cancelled_at, cancelled_by_action_id = @action_id WHERE reminder_id = @reminder_id AND status = 'active' AND revision = @revision;"
                                    [ "@cancelled_at", box (instantValue cancelledAt)
                                      "@action_id", box (ActionId.toText actionId)
                                      "@reminder_id", box (ReminderId.toText reminderId)
                                      "@revision", box (Reminder.revision reminder) ]

                            if updated <> 1 then
                                abort (Some actionId) (Some reminderId) None ReminderFailure.CommandConflict

                            ReminderCancellationOutcome.Cancelled, ReminderCommandOutcome.Cancelled
                        else
                            ReminderCancellationOutcome.AlreadyInactive, ReminderCommandOutcome.AlreadyInactive

                    retain
                        limits
                        (Some actionId)
                        (Some reminderId)
                        None
                        connection
                        transaction
                        (commandUnits actionId reminderId)

                    insertCommand
                        connection
                        transaction
                        actionId
                        reminderId
                        ReminderCommandKind.Cancel
                        commandOutcome
                        cancelledAt

                    let stored =
                        loadReminder limits (Some actionId) reminderId None connection transaction reminderId
                        |> Option.defaultWith (fun () -> invalidOp "cancelled reminder is missing")

                    transaction.Commit()

                    Ok(ReminderCancellationResult.create stored outcome ReminderWriteDisposition.Created)))

    let internal tryCommandResultForAgent agent actionId =
        protect (Some actionId) None None (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)
            let result = tryLoadCommand connection transaction actionId
            transaction.Commit()
            Ok result)

    let tryCommandResult dispatcher actionId =
        withDispatcher dispatcher (Some actionId) None None (fun agent -> tryCommandResultForAgent agent actionId)

    let openReminder limits agent reminderId =
        protect None (Some reminderId) None (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)

            let reminder =
                loadReminder limits None reminderId None connection transaction reminderId
                |> Option.defaultWith (fun () -> abort None (Some reminderId) None ReminderFailure.MissingReminder)

            transaction.Commit()
            Ok reminder)
