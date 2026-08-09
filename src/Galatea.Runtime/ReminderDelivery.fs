namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open System.Text.Json
open Galatea.Core
open Microsoft.Data.Sqlite

module internal ReminderDelivery =

    open ReminderStore

    let private dueRange reminder now =
        let next =
            Reminder.nextSequence reminder
            |> Option.defaultWith (fun () -> invalidOp "an active reminder has no next sequence")

        let scheduledAt =
            Reminder.nextScheduledAt reminder
            |> Option.defaultWith (fun () -> invalidOp "an active reminder has no resolved next occurrence")

        if instantValue scheduledAt > instantValue now then
            None
        else
            let computed =
                match ReminderSchedule.dueRange (Reminder.schedule reminder) next now with
                | Ok value -> value
                | Error failure ->
                    abort None (Some(Reminder.id reminder)) None (ReminderFailure.ScheduleResolution failure)

            let lastSequence, lastScheduledAt =
                match computed with
                | Some range when ReminderDueRange.lastSequence range > next ->
                    ReminderDueRange.lastSequence range, ReminderDueRange.lastScheduledAt range
                | _ -> next, scheduledAt

            ReminderDueRange.tryCreate next lastSequence scheduledAt lastScheduledAt
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "a resolved reminder backlog is invalid: %A" failure))
            |> Some

    let private extendBacklog connection transaction reminder range =
        if Reminder.revision reminder = Int64.MaxValue then
            abort None (Some(Reminder.id reminder)) None ReminderFailure.RevisionExhausted

        let updated =
            Rows.execute
                connection
                transaction
                "UPDATE reminders SET revision = revision + 1, backlog_first_sequence = @first_sequence, backlog_last_sequence = @last_sequence, backlog_count = @count, backlog_first_at = @first_at, backlog_last_at = @last_at WHERE reminder_id = @reminder_id AND status = 'active' AND revision = @revision;"
                [ "@first_sequence", box (ReminderDueRange.firstSequence range)
                  "@last_sequence", box (ReminderDueRange.lastSequence range)
                  "@count", box (ReminderDueRange.count range)
                  "@first_at", box (ReminderDueRange.firstScheduledAt range |> instantValue)
                  "@last_at", box (ReminderDueRange.lastScheduledAt range |> instantValue)
                  "@reminder_id", box (Reminder.id reminder |> ReminderId.toText)
                  "@revision", box (Reminder.revision reminder) ]

        if updated <> 1 then
            abort None (Some(Reminder.id reminder)) None ReminderFailure.CommandConflict

    let refresh limits dispatcher now =
        withDispatcher dispatcher None None None (fun agent ->
            protect None None None (fun () ->
                use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                use transaction = connection.BeginTransaction(false)
                ensureCurrent dispatcher None None None connection transaction

                Rows.execute
                    connection
                    transaction
                    "UPDATE reminder_occurrences SET status = 'accepted' WHERE status = 'pending' AND event_id IN (SELECT event_id FROM events WHERE status = 'accepted');"
                    []
                |> ignore

                use identities = connection.CreateCommand()
                identities.Transaction <- transaction

                identities.CommandText <-
                    "SELECT reminder_id FROM reminders WHERE status = 'active' ORDER BY reminder_position LIMIT @limit;"

                Rows.parameter identities "@limit" (ReminderLimits.maximumActive limits + 1)
                use reader = identities.ExecuteReader()
                let activeIds = ResizeArray<ReminderId>()

                while reader.Read() do
                    activeIds.Add(
                        ReminderId.tryParse (reader.GetString(0))
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "stored active reminder identity is invalid: %A" failure))
                    )

                reader.Close()

                if activeIds.Count > ReminderLimits.maximumActive limits then
                    abort None None None ReminderFailure.ActiveLimitExhausted

                let candidates = ResizeArray<SchedulerCandidate>()

                for reminderId in activeIds do
                    let initial =
                        loadReminder limits None reminderId None connection transaction reminderId
                        |> Option.defaultWith (fun () -> invalidOp "an active reminder disappeared")

                    let computed = dueRange initial now

                    match Reminder.missedRange initial, computed with
                    | Some retained, Some current when
                        ReminderDueRange.firstSequence retained
                        <> ReminderDueRange.firstSequence current
                        ->
                        invalidOp "a reminder backlog no longer begins at its next sequence"
                    | Some retained, Some current when
                        ReminderDueRange.lastSequence current > ReminderDueRange.lastSequence retained
                        ->
                        extendBacklog connection transaction initial current
                    | Some _, _ -> ()
                    | None, Some current -> extendBacklog connection transaction initial current
                    | None, None -> ()

                    let current =
                        loadReminder limits None reminderId None connection transaction reminderId
                        |> Option.defaultWith (fun () -> invalidOp "a refreshed reminder disappeared")

                    match Reminder.missedRange current with
                    | Some range when not (Reminder.hasPendingInput current) ->
                        let candidate =
                            SchedulerCandidate.tryCreate
                                ScheduledWorkKind.Reminder
                                (ReminderId.toText reminderId)
                                (Reminder.position current)
                                (Reminder.revision current)
                                (Some(ReminderDueRange.firstScheduledAt range))
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "could not construct reminder scheduler work: %A" failure))

                        candidates.Add candidate
                    | _ -> ()

                transaction.Commit()
                Ok(List.ofSeq candidates)))

    let private parseEventKind =
        function
        | "input" -> EventKind.Input
        | "startup" -> EventKind.Startup
        | "reminder" -> EventKind.Reminder
        | "operation_change" -> EventKind.OperationChange
        | "continuation" -> EventKind.Continuation
        | _ -> invalidOp "stored event kind is invalid"

    let private actionReplyDestination (connection: SqliteConnection) (transaction: SqliteTransaction) actionId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT e.reply_adapter, e.reply_channel, e.reply_principal, e.reply_assurance FROM actions a JOIN events e ON e.event_id = a.event_id WHERE a.action_id = @action_id;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "reminder creating action has no reply destination"

        let principal =
            if reader.IsDBNull(2) then
                None
            else
                AuthenticatedPrincipal.tryCreate (reader.GetString(2)) (reader.GetString(3))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored reminder reply principal is invalid: %A" failure))
                |> Some

        let destination =
            EventSource.tryCreate (reader.GetString(0)) (reader.GetString(1)) principal
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored reminder reply destination is invalid: %A" failure))

        if reader.Read() then
            invalidOp "reminder creating action has duplicate reply destinations"

        destination

    let private loadEvent limits (connection: SqliteConnection) (transaction: SqliteTransaction) eventId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT thread_id, source_adapter, source_channel, source_principal, source_assurance, kind, content_id FROM events WHERE event_id = @event_id;"

        Rows.parameter command "@event_id" (EventId.toText eventId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "a reminder occurrence event is missing"

        let thread =
            ThreadId.tryParse (reader.GetString(0))
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored reminder event thread is invalid: %A" failure))

        let principal =
            if reader.IsDBNull(3) then
                None
            else
                Some(
                    AuthenticatedPrincipal.tryCreate (reader.GetString(3)) (reader.GetString(4))
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "stored reminder event principal is invalid: %A" failure))
                )

        let source =
            EventSource.tryCreate (reader.GetString(1)) (reader.GetString(2)) principal
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored reminder event source is invalid: %A" failure))

        let kind = parseEventKind (reader.GetString(5))
        let contentId = reader.GetString(6)

        if reader.Read() then
            invalidOp "a reminder occurrence event has duplicate rows"

        reader.Close()

        AgentEvent.tryAdmit
            (ReminderLimits.content limits)
            eventId
            thread
            source
            kind
            (Rows.loadContent connection transaction (ReminderLimits.content limits) contentId)
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "stored reminder event is invalid: %A" failure))

    let private loadDeliveryByTurn limits (connection: SqliteConnection) (transaction: SqliteTransaction) turn =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT reminder_id, first_sequence, last_sequence, occurrence_count, first_scheduled_at, last_scheduled_at, event_id FROM reminder_occurrences WHERE scheduler_turn_number = @turn_number;"

        Rows.parameter command "@turn_number" turn
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let reminder =
                ReminderId.tryParse (reader.GetString(0))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored occurrence reminder is invalid: %A" failure))

            let range =
                ReminderDueRange.tryCreate
                    (reader.GetInt64(1))
                    (reader.GetInt64(2))
                    (Instant(reader.GetInt64(4)))
                    (Instant(reader.GetInt64(5)))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored occurrence range is invalid: %A" failure))

            if ReminderDueRange.count range <> reader.GetInt64(3) then
                invalidOp "stored occurrence count is inconsistent"

            let eventId =
                EventId.tryParse (reader.GetString(6))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored occurrence event identity is invalid: %A" failure))

            if reader.Read() then
                invalidOp "a scheduler turn has duplicate reminder occurrences"

            reader.Close()
            Some(reminder, range, loadEvent limits connection transaction eventId)

    let private metadata limits reminder occurrence range deliveredAt =
        use stream = new MemoryStream()

        use writer =
            new Utf8JsonWriter(stream, JsonWriterOptions(Indented = false, SkipValidation = false))

        writer.WriteStartObject()
        writer.WriteString("reminder_id", ReminderId.toText reminder)
        writer.WriteString("occurrence_id", ReminderOccurrenceId.toText occurrence)
        writer.WriteNumber("first_sequence", ReminderDueRange.firstSequence range)
        writer.WriteNumber("last_sequence", ReminderDueRange.lastSequence range)
        writer.WriteNumber("count", ReminderDueRange.count range)
        writer.WriteNumber("first_scheduled_at", ReminderDueRange.firstScheduledAt range |> instantValue)
        writer.WriteNumber("last_scheduled_at", ReminderDueRange.lastScheduledAt range |> instantValue)
        writer.WriteNumber("delivered_at", instantValue deliveredAt)
        writer.WriteEndObject()
        writer.Flush()

        let value = Utf8.decode (stream.ToArray())

        ExactText.tryCreate (ReminderLimits.metadataBytes limits) value
        |> Result.mapError (fun _ -> ReminderFailure.MetadataCapacityExceeded)

    let private eventStatus (connection: SqliteConnection) (transaction: SqliteTransaction) eventId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- "SELECT status FROM events WHERE event_id = @event_id;"
        Rows.parameter command "@event_id" (EventId.toText eventId)

        match command.ExecuteScalar() with
        | :? string as status -> status
        | _ -> invalidOp "a reminder event has no status"

    let private ensureSelectedClaim
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        (claim: SchedulerClaim)
        =
        let turn = SchedulerClaim.turnNumber claim
        let candidate = SchedulerClaim.candidate claim
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT work_kind, work_identity, work_position, work_version, due_at, status FROM scheduler_turns WHERE turn_number = @turn_number;"

        Rows.parameter command "@turn_number" turn
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            abort None None (Some turn) ReminderFailure.SchedulerTurnMismatch

        let dueAt =
            if reader.IsDBNull(4) then
                None
            else
                Some(reader.GetInt64(4))

        let matches =
            String.Equals(
                reader.GetString(0),
                candidate |> SchedulerCandidate.kind |> ScheduledWorkKind.text,
                StringComparison.Ordinal
            )
            && String.Equals(reader.GetString(1), SchedulerCandidate.identity candidate, StringComparison.Ordinal)
            && reader.GetInt64(2) = SchedulerCandidate.position candidate
            && reader.GetInt64(3) = SchedulerCandidate.version candidate
            && dueAt = (candidate |> SchedulerCandidate.dueAt |> Option.map instantValue)
            && String.Equals(reader.GetString(5), "selected", StringComparison.Ordinal)

        if reader.Read() then
            invalidOp "a scheduler turn has duplicate rows"

        if not matches then
            abort None None (Some turn) ReminderFailure.SchedulerTurnMismatch

    let deliver limits dispatcher claim deliveredAt =
        let turn = SchedulerClaim.turnNumber claim
        let candidate = SchedulerClaim.candidate claim

        let parsedReminder =
            if SchedulerCandidate.kind candidate <> ScheduledWorkKind.Reminder then
                Error(error None None (Some turn) ReminderFailure.SchedulerTurnMismatch)
            else
                ReminderId.tryParse (SchedulerCandidate.identity candidate)
                |> Result.mapError (fun _ -> error None None (Some turn) ReminderFailure.SchedulerTurnMismatch)

        match parsedReminder with
        | Error failure -> Error failure
        | Ok reminderId ->
            withDispatcher dispatcher None (Some reminderId) (Some turn) (fun agent ->
                if SchedulerClaim.agent claim <> Agent.id agent then
                    Error(error None (Some reminderId) (Some turn) ReminderFailure.SchedulerTurnMismatch)
                else
                    protect None (Some reminderId) (Some turn) (fun () ->
                        use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

                        use transaction = connection.BeginTransaction(false)

                        ensureCurrent dispatcher None (Some reminderId) (Some turn) connection transaction

                        match loadDeliveryByTurn limits connection transaction turn with
                        | Some(storedReminder, range, event) ->
                            if storedReminder <> reminderId then
                                abort None (Some reminderId) (Some turn) ReminderFailure.SchedulerTurnMismatch

                            transaction.Commit()

                            Ok(
                                ReminderDeliveryResult.create
                                    reminderId
                                    (Some range)
                                    (Some event)
                                    ReminderDeliveryDisposition.Existing
                            )
                        | None ->
                            ensureSelectedClaim connection transaction claim

                            let reminder =
                                loadReminder limits None reminderId (Some turn) connection transaction reminderId
                                |> Option.defaultWith (fun () ->
                                    abort None (Some reminderId) (Some turn) ReminderFailure.SchedulerTurnMismatch)

                            if Reminder.status reminder <> ReminderStatus.Active then
                                transaction.Commit()

                                Ok(
                                    ReminderDeliveryResult.create
                                        reminderId
                                        None
                                        None
                                        ReminderDeliveryDisposition.Inactive
                                )
                            elif
                                Reminder.position reminder <> SchedulerCandidate.position candidate
                                || Reminder.revision reminder <> SchedulerCandidate.version candidate
                            then
                                abort None (Some reminderId) (Some turn) ReminderFailure.StaleSchedulerTurn
                            elif Reminder.hasPendingInput reminder then
                                abort None (Some reminderId) (Some turn) ReminderFailure.PendingOccurrence
                            else
                                let range =
                                    Reminder.missedRange reminder
                                    |> Option.defaultWith (fun () ->
                                        abort None (Some reminderId) (Some turn) ReminderFailure.StaleSchedulerTurn)

                                if
                                    SchedulerCandidate.dueAt candidate
                                    <> Some(ReminderDueRange.firstScheduledAt range)
                                then
                                    abort None (Some reminderId) (Some turn) ReminderFailure.StaleSchedulerTurn

                                let occurrenceId =
                                    ReminderOccurrenceId.derive reminderId (ReminderDueRange.firstSequence range)
                                    |> Result.defaultWith (fun failure ->
                                        invalidOp (sprintf "could not derive occurrence identity: %A" failure))

                                let metadataText =
                                    metadata limits reminderId occurrenceId range deliveredAt
                                    |> Result.defaultWith (fun failure ->
                                        abort None (Some reminderId) (Some turn) failure)

                                let eventContent =
                                    AgentContent.Text metadataText
                                    :: (Reminder.content reminder |> StateContent.content)

                                AgentContent.validate (ReminderLimits.content limits) eventContent
                                |> Result.defaultWith (fun failure ->
                                    abort None (Some reminderId) (Some turn) (ReminderFailure.InvalidContent failure))

                                let source =
                                    EventSource.tryCreate "galatea.runtime" "reminder" None
                                    |> Result.defaultWith (fun failure ->
                                        invalidOp (sprintf "could not construct reminder event source: %A" failure))

                                let admission: EventOccurrence =
                                    { upstreamIdentity =
                                        UpstreamIdentity.tryCreate (ReminderOccurrenceId.toText occurrenceId)
                                        |> Result.defaultWith (fun failure ->
                                            invalidOp (
                                                sprintf "could not construct occurrence source identity: %A" failure
                                            ))
                                      thread = Reminder.thread reminder
                                      source = source
                                      kind = EventKind.Reminder
                                      content = eventContent
                                      admittedAt = deliveredAt }

                                let replyDestination =
                                    actionReplyDestination connection transaction (Reminder.creatingAction reminder)

                                let admitted =
                                    Admission.admitInTransactionWithReplyDestination
                                        (ReminderLimits.admission limits)
                                        agent
                                        connection
                                        transaction
                                        admission
                                        replyDestination
                                    |> Result.defaultWith (fun failure ->
                                        abort
                                            None
                                            (Some reminderId)
                                            (Some turn)
                                            (ReminderFailure.Admission failure.reason))

                                let event = AdmissionResult.event admitted
                                let last = ReminderDueRange.lastSequence range

                                retain
                                    limits
                                    None
                                    (Some reminderId)
                                    (Some turn)
                                    connection
                                    transaction
                                    (occurrenceUnits reminderId occurrenceId (AgentEvent.id event))

                                let next =
                                    if last = Int64.MaxValue then
                                        None
                                    else
                                        match
                                            ReminderSchedule.tryOccurrence (Reminder.schedule reminder) (last + 1L)
                                        with
                                        | Ok value -> value |> Option.map (fun at -> last + 1L, at)
                                        | Error failure ->
                                            abort
                                                None
                                                (Some reminderId)
                                                (Some turn)
                                                (ReminderFailure.ScheduleResolution failure)

                                if Reminder.revision reminder = Int64.MaxValue then
                                    abort None (Some reminderId) (Some turn) ReminderFailure.RevisionExhausted

                                Rows.execute
                                    connection
                                    transaction
                                    "INSERT INTO reminder_occurrences(reminder_id, first_sequence, occurrence_id, last_sequence, occurrence_count, first_scheduled_at, last_scheduled_at, delivered_at, scheduler_turn_number, event_id, status) VALUES (@reminder_id, @first_sequence, @occurrence_id, @last_sequence, @occurrence_count, @first_scheduled_at, @last_scheduled_at, @delivered_at, @scheduler_turn_number, @event_id, @status);"
                                    [ "@reminder_id", box (ReminderId.toText reminderId)
                                      "@first_sequence", box (ReminderDueRange.firstSequence range)
                                      "@occurrence_id", box (ReminderOccurrenceId.toText occurrenceId)
                                      "@last_sequence", box last
                                      "@occurrence_count", box (ReminderDueRange.count range)
                                      "@first_scheduled_at",
                                      box (ReminderDueRange.firstScheduledAt range |> instantValue)
                                      "@last_scheduled_at",
                                      box (ReminderDueRange.lastScheduledAt range |> instantValue)
                                      "@delivered_at", box (instantValue deliveredAt)
                                      "@scheduler_turn_number", box turn
                                      "@event_id", box (AgentEvent.id event |> EventId.toText)
                                      "@status",
                                      box (
                                          if
                                              String.Equals(
                                                  eventStatus connection transaction (AgentEvent.id event),
                                                  "accepted",
                                                  StringComparison.Ordinal
                                              )
                                          then
                                              "accepted"
                                          else
                                              "pending"
                                      ) ]
                                |> ignore

                                let nextStatus =
                                    if Option.isSome next then
                                        ReminderStatus.Active
                                    else
                                        ReminderStatus.Completed

                                let updated =
                                    Rows.execute
                                        connection
                                        transaction
                                        "UPDATE reminders SET revision = revision + 1, status = @status, next_sequence = @next_sequence, next_scheduled_at = @next_scheduled_at, backlog_first_sequence = NULL, backlog_last_sequence = NULL, backlog_count = NULL, backlog_first_at = NULL, backlog_last_at = NULL WHERE reminder_id = @reminder_id AND status = 'active' AND revision = @revision;"
                                        [ "@status", box (statusText nextStatus)
                                          "@next_sequence", dbOptional (next |> Option.map fst)
                                          "@next_scheduled_at", dbOptional (next |> Option.map (snd >> instantValue))
                                          "@reminder_id", box (ReminderId.toText reminderId)
                                          "@revision", box (Reminder.revision reminder) ]

                                if updated <> 1 then
                                    abort None (Some reminderId) (Some turn) ReminderFailure.StaleSchedulerTurn

                                transaction.Commit()

                                Ok(
                                    ReminderDeliveryResult.create
                                        reminderId
                                        (Some range)
                                        (Some event)
                                        (if AdmissionResult.disposition admitted = AdmissionDisposition.Created then
                                             ReminderDeliveryDisposition.Created
                                         else
                                             ReminderDeliveryDisposition.Existing)
                                )))
