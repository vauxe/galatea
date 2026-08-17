namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal ActionChanges =

    open ActionAttempts
    open ActionStateStore

    let private existingChange
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        attempt
        draft
        contentId
        runningHandleContentId
        eventId
        source
        replyDestination
        threadId
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT c.attempt_number, c.kind, c.invocation_outcome, c.effect_settlement, c.content_id, c.running_handle_content_id, c.event_id, c.history_position, e.thread_id, e.source_adapter, e.source_channel, e.reply_adapter, e.reply_channel, e.reply_principal, e.reply_assurance, e.kind, e.content_id FROM action_changes c LEFT JOIN events e ON e.event_id = c.event_id WHERE c.action_id = @action_id AND c.change_identity = @change_identity;"

        Rows.parameter command "@action_id" (attempt |> ActionAttempt.action |> ActionId.toText)
        Rows.parameter command "@change_identity" draft.identity
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            None
        else
            let storedAttempt = reader.GetInt64(0)
            let storedKind = reader.GetString(1)

            let storedOutcome =
                if reader.IsDBNull(2) then
                    None
                else
                    Some(reader.GetString(2))

            let storedSettlement =
                if reader.IsDBNull(3) then
                    None
                else
                    Some(reader.GetString(3))

            let storedContent = reader.GetString(4)

            let storedHandle =
                if reader.IsDBNull(5) then
                    None
                else
                    Some(reader.GetString(5))

            let storedEvent =
                if reader.IsDBNull(6) then
                    None
                else
                    Some(reader.GetString(6))

            let storedHistory =
                if reader.IsDBNull(7) then
                    None
                else
                    Some(reader.GetInt64(7))

            let storedEventDetails =
                if draft.publishEvent then
                    let principal =
                        if reader.IsDBNull(13) then
                            None
                        else
                            AuthenticatedPrincipal.tryCreate (reader.GetString(13)) (reader.GetString(14))
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "stored action change reply principal is invalid: %A" failure))
                            |> Some

                    let destination =
                        EventSource.tryCreate (reader.GetString(11)) (reader.GetString(12)) principal
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "stored action change reply destination is invalid: %A" failure))

                    Some(
                        reader.GetString(8),
                        reader.GetString(9),
                        reader.GetString(10),
                        destination,
                        reader.GetString(15),
                        reader.GetString(16)
                    )
                else
                    None

            if reader.Read() then
                invalidOp "an action change identity has duplicate rows"

            let expectedOutcome = draft.outcome |> Option.map outcomeText
            let expectedSettlement = draft.settlement |> Option.map settlementText

            if
                storedAttempt <> ActionAttempt.number attempt
                || not (String.Equals(storedKind, draft.kind, StringComparison.Ordinal))
                || storedOutcome <> expectedOutcome
                || storedSettlement <> expectedSettlement
                || not (String.Equals(storedContent, contentId, StringComparison.Ordinal))
                || storedHandle <> runningHandleContentId
            then
                Some(error (ActionAttempt.action attempt) OperationFailure.ChangeConflict)
            else if draft.publishEvent then
                let storedThread, storedAdapter, storedChannel, storedReplyDestination, storedKind, storedContent =
                    storedEventDetails
                    |> Option.defaultWith (fun () -> invalidOp "stored action change event is missing")

                if
                    storedEvent <> Some(EventId.toText eventId)
                    || Option.isNone storedHistory
                    || not (String.Equals(storedThread, ThreadId.toText threadId, StringComparison.Ordinal))
                    || not (String.Equals(storedAdapter, EventSource.adapter source, StringComparison.Ordinal))
                    || not (String.Equals(storedChannel, EventSource.channel source, StringComparison.Ordinal))
                    || storedReplyDestination <> replyDestination
                    || not (String.Equals(storedKind, "operation_change", StringComparison.Ordinal))
                    || not (String.Equals(storedContent, contentId, StringComparison.Ordinal))
                then
                    invalidOp "stored action change event does not match its change"

                let event =
                    AgentEvent.tryAdmit
                        limits
                        eventId
                        threadId
                        source
                        EventKind.OperationChange
                        (StateContent.content draft.content)
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "invalid stored action change event: %A" failure))

                Some(Ok(Some(ActionChangeRecord.create event ActionChangeDisposition.Existing)))
            else
                if Option.isSome storedEvent || Option.isSome storedHistory then
                    invalidOp "a silent action change unexpectedly published an event"

                Some(Ok None)

    let private validateChange recoveryAttempts state attempt draft =
        if
            draft.markDelivered
            && (draft.publishEvent
                || not (String.Equals(draft.kind, "invocation", StringComparison.Ordinal))
                || draft.settlement <> Some EffectSettlement.ProvenStopped)
        then
            invalidOp "only a silent terminal invocation can mark an action delivered"

        match draft.kind with
        | "invocation" ->
            if Option.isSome (ActionState.invocation state) then
                abort OperationFailure.InvocationAlreadyRecorded

            match ActionAttempt.kind attempt with
            | ActionAttemptKind.Initial -> ()
            | ActionAttemptKind.Recovery _ -> abort OperationFailure.InvalidSettlement
        | "settlement" ->
            if Option.isNone (ActionState.invocation state) then
                abort OperationFailure.InvocationRequired

            if ActionState.settlement state <> Some EffectSettlement.MayStillRun then
                abort OperationFailure.InvalidSettlement
        | "notification" ->
            if
                Option.isNone (ActionState.invocation state)
                || ActionState.settlement state <> Some EffectSettlement.MayStillRun
            then
                abort OperationFailure.InvocationRequired

            let spec = ActionAttempt.spec attempt

            if Option.isNone spec.notificationRule then
                abort OperationFailure.NotificationNotConfigured

            if
                ActionState.notificationCount state
                >= ActionAttemptLimits.maximumNotifications spec.limits
            then
                abort OperationFailure.NotificationLimitExhausted
        | "recovery_exhausted" ->
            if
                Option.isNone (ActionState.invocation state)
                || ActionState.settlement state <> Some EffectSettlement.MayStillRun
            then
                abort OperationFailure.InvocationRequired

            if ActionState.recoveryExhausted state then
                abort OperationFailure.RecoveryAlreadyExhausted

            if recoveryAttempts < ActionAttemptLimits.maximumRecoveryAttempts (ActionAttempt.spec attempt).limits then
                abort OperationFailure.RecoveryLimitNotReached
        | _ -> invalidOp "unknown action change draft kind"

    let private recordChange limits agent attempt draft =
        let actionId = ActionAttempt.action attempt

        protect actionId (fun () ->
            let attemptAgent = ActionAttempt.agent attempt

            let pathComparison =
                if OperatingSystem.IsWindows() then
                    StringComparison.OrdinalIgnoreCase
                else
                    StringComparison.Ordinal

            if
                Agent.id attemptAgent <> Agent.id agent
                || not (
                    String.Equals(
                        attemptAgent |> Agent.store |> Store.databasePath,
                        agent |> Agent.store |> Store.databasePath,
                        pathComparison
                    )
                )
            then
                abort OperationFailure.AttemptMismatch

            let spec = ActionAttempt.spec attempt

            if contentSize draft.content > ActionAttemptLimits.maximumResultBytes spec.limits then
                abort OperationFailure.ResultTooLarge

            match draft.runningHandle with
            | Some handle when contentSize handle > ActionAttemptLimits.maximumRunningHandleBytes spec.limits ->
                abort OperationFailure.RunningHandleTooLarge
            | _ -> ()

            use connection =
                Store.openConnection SqliteOpenMode.ReadWrite (agent |> Agent.store)

            use transaction = connection.BeginTransaction(false)

            let threadId, revision, _, actionStatus =
                actionRow limits agent connection transaction actionId

            let storedAttempt =
                loadAttempt limits agent connection transaction actionId (ActionAttempt.number attempt)
                |> Option.defaultWith (fun () -> abort OperationFailure.MissingAttempt)

            if not (sameAttempt storedAttempt attempt) then
                abort OperationFailure.AttemptMismatch

            let contentId = Canonical.contentId (StateContent.content draft.content)

            let runningHandleContentId =
                draft.runningHandle |> Option.map (StateContent.content >> Canonical.contentId)

            let source = eventSource attempt
            let replyDestination = actionReplyDestination connection transaction actionId

            let eventId =
                EventId.derive [ ActionId.toText actionId; "operation-change"; draft.identity ]
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "could not derive action change event identity: %A" failure))

            match
                existingChange
                    limits
                    agent
                    connection
                    transaction
                    attempt
                    draft
                    contentId
                    runningHandleContentId
                    eventId
                    source
                    replyDestination
                    threadId
            with
            | Some existing ->
                if
                    Option.isSome draft.resourceSettlement
                    && ResourceLedger.actionReservationIsOpenInTransaction
                        connection
                        transaction
                        actionId
                        (ActionAttempt.number attempt)
                then
                    invalidOp "stored action change did not settle its resource reservation"

                transaction.Commit()
                existing
            | None ->
                let state = actionStateInTransaction limits agent connection transaction actionId

                let recoveryAttempts =
                    Rows.scalarInt64
                        connection
                        transaction
                        "SELECT COUNT(*) FROM action_attempts WHERE action_id = @action_id AND attempt_kind = 'recovery';"
                        [ "@action_id", box (ActionId.toText actionId) ]

                validateChange recoveryAttempts state attempt draft

                match draft.resourceSettlement with
                | None -> ()
                | Some settlement ->
                    match
                        ResourceLedger.settleActionInTransaction
                            connection
                            transaction
                            actionId
                            (ActionAttempt.number attempt)
                            settlement
                            draft.recordedAt
                    with
                    | Ok() -> ()
                    | Error failure -> invalidOp (sprintf "action resource settlement failed: %A" failure.reason)

                let expectedStatus =
                    if String.Equals(draft.kind, "invocation", StringComparison.Ordinal) then
                        "authorized"
                    else
                        "open"

                if not (String.Equals(actionStatus, expectedStatus, StringComparison.Ordinal)) then
                    abort OperationFailure.ActionNotDispatchable

                validateContent limits agent connection transaction draft.content |> ignore

                draft.runningHandle
                |> Option.iter (fun handle -> validateContent limits agent connection transaction handle |> ignore)

                let nextChange =
                    Rows.scalarInt64
                        connection
                        transaction
                        "SELECT COALESCE(MAX(change_number), 0) FROM action_changes WHERE action_id = @action_id;"
                        [ "@action_id", box (ActionId.toText actionId) ]

                if nextChange = Int64.MaxValue then
                    invalidOp "action change identity is exhausted"

                let history =
                    if draft.publishEvent then
                        let historyPosition =
                            Rows.scalarInt64
                                connection
                                transaction
                                "SELECT COALESCE(MAX(history_position), 0) FROM history;"
                                []

                        if historyPosition = Int64.MaxValue then
                            invalidOp "action history position is exhausted"

                        let historyId =
                            HistoryId.derive [ ActionId.toText actionId; "operation-change"; draft.identity ]
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "could not derive action change history identity: %A" failure))

                        Some(historyPosition + 1L, historyId)
                    else
                        None

                let eventUnits =
                    if draft.publishEvent then
                        eventCapacity eventId threadId source replyDestination draft.content
                    else
                        0L

                let recordUnits = changeRecordCapacity actionId (history |> Option.map snd) draft
                let currentOpen, currentRecovery = actionReserves connection transaction actionId

                if
                    String.Equals(draft.kind, "invocation", StringComparison.Ordinal)
                    && (currentOpen <> ActionReservation.total spec.reservation
                        || currentRecovery <> ActionReservation.recovery spec.reservation)
                then
                    invalidOp "authorized action reserves do not match its attempt"

                let nextOpen, nextRecovery, openReduction =
                    changeReserves spec draft currentOpen currentRecovery eventUnits recordUnits

                let (Instant recordedAt) = draft.recordedAt

                match history with
                | None -> ()
                | Some(nextHistory, historyId) ->
                    let historyKind =
                        if String.Equals(draft.kind, "recovery_exhausted", StringComparison.Ordinal) then
                            "failure"
                        else
                            "action_result"

                    Rows.execute
                        connection
                        transaction
                        "INSERT INTO history(history_position, history_id, thread_id, revision, recorded_at, source_kind, source_identity, source_adapter, source_channel, source_principal, source_assurance, kind, event_kind, detail_kind, content_id, unavailable_reason, unavailable_reason_utf8_bytes) VALUES (@history_position, @history_id, @thread_id, @revision, @recorded_at, 'action', @action_id, NULL, NULL, NULL, NULL, @kind, NULL, 'available', @content_id, NULL, NULL);"
                        [ "@history_position", box nextHistory
                          "@history_id", box (HistoryId.toText historyId)
                          "@thread_id", box (ThreadId.toText threadId)
                          "@revision", box (Revision.toInt64 revision)
                          "@recorded_at", box recordedAt
                          "@action_id", box (ActionId.toText actionId)
                          "@kind", box historyKind
                          "@content_id", box contentId ]
                    |> ignore

                    let historyCountUpdated =
                        Rows.execute
                            connection
                            transaction
                            "UPDATE threads SET history_count = history_count + 1 WHERE thread_id = @thread_id AND history_count < @maximum;"
                            [ "@thread_id", box (ThreadId.toText threadId); "@maximum", box Int64.MaxValue ]

                    if historyCountUpdated <> 1 then
                        invalidOp "action history count could not be advanced"

                    let admissionPosition =
                        Rows.scalarInt64
                            connection
                            transaction
                            "SELECT COALESCE(MAX(admission_position), 0) FROM events;"
                            []

                    if admissionPosition = Int64.MaxValue then
                        invalidOp "operation event admission position is exhausted"

                    let replyPrincipal, replyAssurance =
                        match EventSource.authenticatedPrincipal replyDestination with
                        | None -> box DBNull.Value, box DBNull.Value
                        | Some principal ->
                            box (AuthenticatedPrincipal.identity principal),
                            box (AuthenticatedPrincipal.assurance principal)

                    Rows.execute
                        connection
                        transaction
                        "INSERT INTO events(admission_position, event_id, thread_id, source_adapter, source_channel, source_principal, source_assurance, reply_adapter, reply_channel, reply_principal, reply_assurance, kind, content_id, admitted_at, capacity_units, status, accepted_event_position, accepted_history_position) VALUES (@admission_position, @event_id, @thread_id, @source_adapter, @source_channel, NULL, NULL, @reply_adapter, @reply_channel, @reply_principal, @reply_assurance, 'operation_change', @content_id, @admitted_at, @capacity_units, 'pending', NULL, NULL);"
                        [ "@admission_position", box (admissionPosition + 1L)
                          "@event_id", box (EventId.toText eventId)
                          "@thread_id", box (ThreadId.toText threadId)
                          "@source_adapter", box (EventSource.adapter source)
                          "@source_channel", box (EventSource.channel source)
                          "@reply_adapter", box (EventSource.adapter replyDestination)
                          "@reply_channel", box (EventSource.channel replyDestination)
                          "@reply_principal", replyPrincipal
                          "@reply_assurance", replyAssurance
                          "@content_id", box contentId
                          "@admitted_at", box recordedAt
                          "@capacity_units", box eventUnits ]
                    |> ignore

                let outcome =
                    draft.outcome
                    |> Option.map (outcomeText >> box)
                    |> Option.defaultValue (box DBNull.Value)

                let settlement =
                    draft.settlement
                    |> Option.map (settlementText >> box)
                    |> Option.defaultValue (box DBNull.Value)

                Rows.execute
                    connection
                    transaction
                    "INSERT INTO action_changes(action_id, change_number, attempt_number, change_identity, kind, invocation_outcome, effect_settlement, content_id, running_handle_content_id, capacity_units, recorded_at, event_id, history_position) VALUES (@action_id, @change_number, @attempt_number, @change_identity, @kind, @invocation_outcome, @effect_settlement, @content_id, @running_handle_content_id, @capacity_units, @recorded_at, @event_id, @history_position);"
                    [ "@action_id", box (ActionId.toText actionId)
                      "@change_number", box (nextChange + 1L)
                      "@attempt_number", box (ActionAttempt.number attempt)
                      "@change_identity", box draft.identity
                      "@kind", box draft.kind
                      "@invocation_outcome", outcome
                      "@effect_settlement", settlement
                      "@content_id", box contentId
                      "@running_handle_content_id",
                      runningHandleContentId
                      |> Option.map box
                      |> Option.defaultValue (box DBNull.Value)
                      "@capacity_units", box recordUnits
                      "@recorded_at", box recordedAt
                      "@event_id",
                      if draft.publishEvent then
                          box (EventId.toText eventId)
                      else
                          box DBNull.Value
                      "@history_position", history |> Option.map (fst >> box) |> Option.defaultValue (box DBNull.Value) ]
                |> ignore

                let nextStatus =
                    match draft.kind, draft.settlement with
                    | "invocation", Some EffectSettlement.ProvenStopped when draft.markDelivered -> "delivered"
                    | "invocation", Some EffectSettlement.ProvenStopped
                    | "settlement", _ -> "settled"
                    | "invocation", Some EffectSettlement.MayStillRun -> "open"
                    | "notification", _
                    | "recovery_exhausted", _ -> "open"
                    | _ -> invalidOp "action change cannot derive its next status"

                let statusUpdated =
                    Rows.execute
                        connection
                        transaction
                        ("UPDATE actions SET status = @next_status, open_reserve_units = @next_open, recovery_reserve_units = @next_recovery WHERE action_id = @action_id AND status = @expected_status AND open_reserve_units = @current_open AND recovery_reserve_units = @current_recovery"
                         + (if draft.markDelivered then
                                " AND intent_kind = 'reply'"
                            else
                                "")
                         + ";")
                        [ "@next_status", box nextStatus
                          "@next_open", box nextOpen
                          "@next_recovery", box nextRecovery
                          "@action_id", box (ActionId.toText actionId)
                          "@expected_status", box expectedStatus
                          "@current_open", box currentOpen
                          "@current_recovery", box currentRecovery ]

                if statusUpdated <> 1 then
                    invalidOp "action operation status changed during its change commit"

                if
                    String.Equals(nextStatus, "settled", StringComparison.Ordinal)
                    || String.Equals(nextStatus, "delivered", StringComparison.Ordinal)
                then
                    CurrentInputs.removeOpenOperationInTransaction connection transaction actionId

                applyChangeUsage connection transaction eventUnits recordUnits openReduction

                let event =
                    if draft.publishEvent then
                        let admitted =
                            AgentEvent.tryAdmit
                                limits
                                eventId
                                threadId
                                source
                                EventKind.OperationChange
                                (StateContent.content draft.content)
                            |> Result.defaultWith (fun failure ->
                                invalidOp (sprintf "invalid action change event: %A" failure))

                        Some(ActionChangeRecord.create admitted ActionChangeDisposition.Created)
                    else
                        None

                transaction.Commit()
                Ok event)

    let private published result =
        result
        |> Result.map (Option.defaultWith (fun () -> invalidOp "a published action change has no event"))

    let private invocationDraft attempt observation settlement publishEvent markDelivered recordedAt =
        let identity =
            "invocation:"
            + (ActionAttempt.number attempt).ToString(CultureInfo.InvariantCulture)

        { identity = identity
          kind = "invocation"
          outcome = Some(InvocationObservation.outcome observation)
          settlement = Some(InvocationObservation.settlement observation)
          content = InvocationObservation.result observation
          runningHandle = InvocationObservation.runningHandle observation
          resourceSettlement = Some settlement
          publishEvent = publishEvent
          markDelivered = markDelivered
          recordedAt = recordedAt }

    let private recordInvocationWithSettlement limits agent attempt observation settlement recordedAt =
        recordChange limits agent attempt (invocationDraft attempt observation settlement true false recordedAt)
        |> published

    let recordInvocation limits agent attempt observation usage recordedAt =
        let settlement =
            match InvocationObservation.outcome observation, usage with
            | InvocationOutcome.Uncertain, None -> ResourceSettlement.WorstCase
            | _, value -> value |> Option.map ResourceUsage.spendUnits |> ResourceSettlement.Observed

        recordInvocationWithSettlement limits agent attempt observation settlement recordedAt

    let internal recordUnsentInvocation limits agent attempt observation recordedAt =
        recordInvocationWithSettlement limits agent attempt observation ResourceSettlement.NotStarted recordedAt

    let internal recordSilentInvocation limits agent attempt observation usage markDelivered recordedAt =
        let settlement =
            match InvocationObservation.outcome observation, usage with
            | InvocationOutcome.Uncertain, None -> ResourceSettlement.WorstCase
            | _, value -> value |> Option.map ResourceUsage.spendUnits |> ResourceSettlement.Observed

        recordChange
            limits
            agent
            attempt
            (invocationDraft attempt observation settlement false markDelivered recordedAt)
        |> Result.map (fun change ->
            if Option.isSome change then
                invalidOp "a silent action invocation published an event"

            ())

    let recordNotification limits agent attempt notificationIdentity content recordedAt =
        let identity =
            "notification:"
            + (notificationIdentity |> UpstreamIdentity.toText |> Utf8.encode |> Codec.digest)

        recordChange
            limits
            agent
            attempt
            { identity = identity
              kind = "notification"
              outcome = None
              settlement = None
              content = content
              runningHandle = None
              resourceSettlement = None
              publishEvent = true
              markDelivered = false
              recordedAt = recordedAt }
        |> published

    let recordRecoveryExhausted limits agent attempt evidence recordedAt =
        recordChange
            limits
            agent
            attempt
            { identity = "recovery-exhausted"
              kind = "recovery_exhausted"
              outcome = None
              settlement = None
              content = evidence
              runningHandle = None
              resourceSettlement = None
              publishEvent = true
              markDelivered = false
              recordedAt = recordedAt }
        |> published

    let internal recordRecoveryExhaustedWithResources limits agent attempt evidence settlement recordedAt =
        recordChange
            limits
            agent
            attempt
            { identity = "recovery-exhausted"
              kind = "recovery_exhausted"
              outcome = None
              settlement = None
              content = evidence
              runningHandle = None
              resourceSettlement = Some settlement
              publishEvent = true
              markDelivered = false
              recordedAt = recordedAt }
        |> published

    let recordProvenStopped limits agent attempt evidence recordedAt =
        recordChange
            limits
            agent
            attempt
            { identity = "settlement:proven-stopped"
              kind = "settlement"
              outcome = None
              settlement = Some EffectSettlement.ProvenStopped
              content = evidence
              runningHandle = None
              resourceSettlement = None
              publishEvent = true
              markDelivered = false
              recordedAt = recordedAt }
        |> published

    let internal recordProvenStoppedWithResources limits agent attempt evidence usage recordedAt =
        recordChange
            limits
            agent
            attempt
            { identity = "settlement:proven-stopped"
              kind = "settlement"
              outcome = None
              settlement = Some EffectSettlement.ProvenStopped
              content = evidence
              runningHandle = None
              resourceSettlement = Some(usage |> Option.map ResourceUsage.spendUnits |> ResourceSettlement.Observed)
              publishEvent = true
              markDelivered = false
              recordedAt = recordedAt }
        |> published

    let internal settleRecoveryAttempt limits agent attempt settlement completedAt =
        let actionId = ActionAttempt.action attempt

        protect actionId (fun () ->
            if Agent.id (ActionAttempt.agent attempt) <> Agent.id agent then
                abort OperationFailure.AttemptMismatch

            use connection = Store.openConnection SqliteOpenMode.ReadWrite (Agent.store agent)

            use transaction = connection.BeginTransaction(false)

            let stored =
                loadAttempt limits agent connection transaction actionId (ActionAttempt.number attempt)

            match stored with
            | None -> abort OperationFailure.MissingAttempt
            | Some value when not (sameAttempt value attempt) -> abort OperationFailure.AttemptMismatch
            | Some _ ->
                if
                    ResourceLedger.actionReservationIsOpenInTransaction
                        connection
                        transaction
                        actionId
                        (ActionAttempt.number attempt)
                then
                    match
                        ResourceLedger.settleActionInTransaction
                            connection
                            transaction
                            actionId
                            (ActionAttempt.number attempt)
                            settlement
                            completedAt
                    with
                    | Ok() -> ()
                    | Error failure ->
                        invalidOp (sprintf "action recovery resource settlement failed: %A" failure.reason)

                transaction.Commit()
                Ok())
