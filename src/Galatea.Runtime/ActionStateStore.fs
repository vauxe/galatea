namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal ActionStateStore =

    open ActionAttempts

    let internal eventSource attempt =
        EventSource.tryCreate
            (attempt |> ActionAttempt.spec |> _.binding |> ActionBinding.adapter)
            (attempt |> ActionAttempt.action |> ActionId.toText)
            None
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid action event source: %A" failure))

    let internal actionReplyDestination (connection: SqliteConnection) (transaction: SqliteTransaction) actionId =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT e.reply_adapter, e.reply_channel, e.reply_principal, e.reply_assurance FROM actions a JOIN events e ON e.event_id = a.event_id WHERE a.action_id = @action_id;"

        Rows.parameter command "@action_id" (ActionId.toText actionId)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "action has no reply destination"

        let principal =
            if reader.IsDBNull(2) then
                None
            else
                AuthenticatedPrincipal.tryCreate (reader.GetString(2)) (reader.GetString(3))
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "stored action reply principal is invalid: %A" failure))
                |> Some

        let destination =
            EventSource.tryCreate (reader.GetString(0)) (reader.GetString(1)) principal
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "stored action reply destination is invalid: %A" failure))

        if reader.Read() then
            invalidOp "action has duplicate reply destinations"

        destination

    let internal eventCapacity eventId thread source replyDestination content =
        let mutable units = 1L
        let mutable overflowed = false

        let add amount =
            if amount < 0L || units > Int64.MaxValue - amount then
                overflowed <- true
            else
                units <- units + amount

        let addText value = add (int64 (Utf8.byteCount value))
        addText (EventId.toText eventId)
        addText (ThreadId.toText thread)
        addText (EventSource.adapter source)
        addText (EventSource.channel source)
        addText (EventSource.adapter replyDestination)
        addText (EventSource.channel replyDestination)

        match EventSource.authenticatedPrincipal replyDestination with
        | Some principal ->
            addText (AuthenticatedPrincipal.identity principal)
            addText (AuthenticatedPrincipal.assurance principal)
        | None -> ()

        add 16L
        add (contentSize content)

        if overflowed then
            invalidOp "action operation event capacity is exhausted"

        units

    let internal changeRecordCapacity actionId historyId (draft: ActionChangeDraft) =
        let mutable units = 17L
        let mutable overflowed = false

        let add amount =
            match checkedAdd units amount with
            | Some next -> units <- next
            | None -> overflowed <- true

        let addText value = add (int64 (Utf8.byteCount value))
        addText (ActionId.toText actionId)
        historyId |> Option.iter (HistoryId.toText >> addText)
        addText draft.identity
        addText draft.kind

        if not draft.publishEvent then
            add (contentSize draft.content)

        draft.runningHandle |> Option.iter (contentSize >> add)

        if overflowed then
            invalidOp "action change record capacity is exhausted"

        units

    let internal changeReserves
        (spec: ActionAttemptSpec)
        (draft: ActionChangeDraft)
        currentOpen
        currentRecovery
        eventUnits
        recordUnits
        =
        let changeUnits =
            checkedAdd eventUnits recordUnits
            |> Option.defaultWith (fun () -> invalidOp "action change accounting overflowed")

        let require allowance =
            if changeUnits > allowance then
                abort OperationFailure.CapacityExhausted

        let nextOpen, nextRecovery =
            match draft.kind, draft.settlement with
            | "invocation", Some EffectSettlement.ProvenStopped ->
                require (ActionReservation.result spec.reservation)
                0L, 0L
            | "invocation", Some EffectSettlement.MayStillRun ->
                require (ActionReservation.result spec.reservation)

                ActionReservation.total spec.reservation
                - ActionReservation.result spec.reservation,
                ActionReservation.recovery spec.reservation
            | "notification", _ ->
                require (currentOpen - currentRecovery)
                currentOpen - changeUnits, currentRecovery
            | "recovery_exhausted", _ ->
                require currentRecovery
                currentOpen - changeUnits, currentRecovery - changeUnits
            | "settlement", _ ->
                require currentRecovery
                0L, 0L
            | _ -> invalidOp "action change cannot derive its resource settlement"

        if
            nextOpen < 0L
            || nextRecovery < 0L
            || nextRecovery > nextOpen
            || nextOpen > currentOpen
        then
            invalidOp "action change derived invalid resource reserves"

        nextOpen, nextRecovery, currentOpen - nextOpen

    let internal applyChangeUsage
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        eventIncrease
        retainedIncrease
        openReduction
        =
        let updated =
            Rows.execute
                connection
                transaction
                "UPDATE resource_usage SET ordinary_admission_units = ordinary_admission_units + @event_increase, retained_record_units = retained_record_units + @retained_increase, open_reserve_units = open_reserve_units - @open_reduction WHERE singleton = 1 AND ordinary_admission_units <= @event_ceiling AND retained_record_units <= @retained_ceiling AND open_reserve_units >= @open_reduction;"
                [ "@event_increase", box eventIncrease
                  "@retained_increase", box retainedIncrease
                  "@open_reduction", box openReduction
                  "@event_ceiling", box (Int64.MaxValue - eventIncrease)
                  "@retained_ceiling", box (Int64.MaxValue - retainedIncrease) ]

        if updated <> 1 then
            invalidOp "action change accounting could not be applied"

    let internal actionStateInTransaction
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        =
        let _, _, actionRequest, actionStatus =
            actionRow limits agent connection transaction actionId

        let latestAttemptNumber =
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- "SELECT MAX(attempt_number) FROM action_attempts WHERE action_id = @action_id;"
            Rows.parameter command "@action_id" (ActionId.toText actionId)
            let value = command.ExecuteScalar()

            if isNull value || Convert.IsDBNull value then
                None
            else
                Some(Convert.ToInt64 value)

        let latestAttempt =
            latestAttemptNumber
            |> Option.bind (loadAttempt limits agent connection transaction actionId)

        match latestAttempt with
        | Some attempt when ActionAttempt.request attempt <> actionRequest ->
            invalidOp "stored action attempt request differs from its committed action"
        | _ -> ()

        use changes = connection.CreateCommand()
        changes.Transaction <- transaction

        changes.CommandText <-
            "SELECT kind, invocation_outcome, effect_settlement, running_handle_content_id FROM action_changes WHERE action_id = @action_id ORDER BY change_number;"

        Rows.parameter changes "@action_id" (ActionId.toText actionId)
        use reader = changes.ExecuteReader()
        let mutable invocation = None
        let mutable settlement = None
        let mutable runningHandleContentId = None
        let mutable notificationCount = 0L
        let mutable recoveryExhausted = false

        while reader.Read() do
            match reader.GetString(0) with
            | "invocation" ->
                if Option.isSome invocation || reader.IsDBNull(1) || reader.IsDBNull(2) then
                    invalidOp "stored action has an invalid invocation change sequence"

                invocation <- Some(parseOutcome (reader.GetString(1)))
                settlement <- Some(parseSettlement (reader.GetString(2)))

                runningHandleContentId <-
                    if reader.IsDBNull(3) then
                        None
                    else
                        Some(reader.GetString(3))
            | "settlement" ->
                if
                    Option.isNone invocation
                    || settlement <> Some EffectSettlement.MayStillRun
                    || reader.IsDBNull(2)
                    || parseSettlement (reader.GetString(2)) <> EffectSettlement.ProvenStopped
                then
                    invalidOp "stored action has an invalid settlement change sequence"

                settlement <- Some EffectSettlement.ProvenStopped
            | "notification" ->
                if Option.isNone invocation then
                    invalidOp "stored action notification precedes its invocation observation"

                notificationCount <- notificationCount + 1L
            | "recovery_exhausted" ->
                if recoveryExhausted || Option.isNone invocation then
                    invalidOp "stored action has duplicate or premature recovery exhaustion"

                recoveryExhausted <- true
            | _ -> invalidOp "stored action change kind is invalid"

        reader.Close()

        let runningHandle =
            runningHandleContentId
            |> Option.map (fun contentId ->
                Rows.loadContent connection transaction limits contentId
                |> StateContent.tryCreate limits
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "invalid stored action running handle: %A" failure)))

        let statusIs expected =
            String.Equals(actionStatus, expected, StringComparison.Ordinal)

        let statusIsValid =
            match latestAttempt, invocation, settlement with
            | None, None, None -> statusIs "recorded"
            | Some _, None, None -> statusIs "authorized"
            | Some _, Some _, Some EffectSettlement.MayStillRun -> statusIs "open"
            | Some _, Some _, Some EffectSettlement.ProvenStopped -> statusIs "settled" || statusIs "delivered"
            | _ -> false

        if not statusIsValid then
            invalidOp "stored action status does not match its operation records"

        let openReserve, recoveryReserve = actionReserves connection transaction actionId

        let reservesAreValid =
            match latestAttempt, invocation, settlement with
            | None, None, None -> openReserve = 0L && recoveryReserve = 0L
            | Some attempt, None, None ->
                let reservation = (ActionAttempt.spec attempt).reservation

                openReserve = ActionReservation.total reservation
                && recoveryReserve = ActionReservation.recovery reservation
            | Some attempt, Some _, Some EffectSettlement.MayStillRun ->
                let reservation = (ActionAttempt.spec attempt).reservation

                openReserve
                <= ActionReservation.total reservation - ActionReservation.result reservation
                && recoveryReserve <= ActionReservation.recovery reservation
            | Some _, Some _, Some EffectSettlement.ProvenStopped -> openReserve = 0L && recoveryReserve = 0L
            | _ -> false

        if not reservesAreValid then
            invalidOp "stored action reserves do not match its operation state"

        ActionState.create
            actionId
            invocation
            settlement
            runningHandle
            notificationCount
            recoveryExhausted
            latestAttempt

    let openState limits agent actionId =
        protect actionId (fun () ->
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (agent |> Agent.store)

            use transaction = connection.BeginTransaction(true)
            let state = actionStateInTransaction limits agent connection transaction actionId
            transaction.Commit()
            Ok state)

    let internal authorizeRecoveryInTransaction
        limits
        agent
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        expectedSpec
        authorization
        =
        protect actionId (fun () ->
            let state = actionStateInTransaction limits agent connection transaction actionId

            if ActionState.recoveryExhausted state then
                abort OperationFailure.RecoveryAlreadyExhausted

            if ActionState.settlement state <> Some EffectSettlement.MayStillRun then
                abort OperationFailure.RecoveryNotRequired

            let initial =
                loadAttempt limits agent connection transaction actionId 1L
                |> Option.defaultWith (fun () -> abort OperationFailure.MissingAttempt)

            let expected =
                ActionAttempt.create
                    agent
                    actionId
                    1L
                    ActionAttemptKind.Initial
                    (ActionAttempt.request initial)
                    expectedSpec
                    (ActionAttempt.authorization initial)

            if not (sameAuthorization initial expected) then
                abort OperationFailure.AttemptMismatch

            let recoveryCount =
                Rows.scalarInt64
                    connection
                    transaction
                    "SELECT COUNT(*) FROM action_attempts WHERE action_id = @action_id AND attempt_kind = 'recovery';"
                    [ "@action_id", box (ActionId.toText actionId) ]

            let maximum =
                initial
                |> ActionAttempt.spec
                |> _.limits
                |> ActionAttemptLimits.maximumRecoveryAttempts

            if recoveryCount >= maximum then
                abort OperationFailure.RecoveryLimitReached

            let latestNumber =
                state
                |> ActionState.latestAttempt
                |> Option.map ActionAttempt.number
                |> Option.defaultValue 1L

            if latestNumber = Int64.MaxValue then
                invalidOp "action recovery attempt identity is exhausted"

            let sourceAuthorization = ActionAttempt.authorization initial

            if
                DispatchAuthorization.agent authorization <> Agent.id agent
                || not (
                    String.Equals(
                        DispatchAuthorization.authority authorization,
                        DispatchAuthorization.authority sourceAuthorization,
                        StringComparison.Ordinal
                    )
                )
            then
                abort OperationFailure.AttemptMismatch

            let recoverySpec = expectedSpec

            match ActionState.latestAttempt state with
            | Some latest when
                ActionAttempt.number latest > 1L
                && ResourceLedger.actionReservationIsOpenInTransaction
                    connection
                    transaction
                    actionId
                    (ActionAttempt.number latest)
                ->
                match
                    ResourceLedger.settleActionInTransaction
                        connection
                        transaction
                        actionId
                        (ActionAttempt.number latest)
                        ResourceSettlement.WorstCase
                        recoverySpec.authorizedAt
                with
                | Ok() -> ()
                | Error failure ->
                    invalidOp (sprintf "lost action recovery resource settlement failed: %A" failure.reason)
            | _ -> ()

            let disclosureUnits =
                let requestUnits = contentSize (ActionAttempt.request initial)

                let handleUnits =
                    ActionState.runningHandle state
                    |> Option.map contentSize
                    |> Option.defaultValue 0L

                checkedAdd requestUnits handleUnits
                |> Option.defaultWith (fun () -> abort OperationFailure.CapacityExhausted)

            match
                ResourceLedger.reserveActionInTransaction
                    connection
                    transaction
                    actionId
                    (latestNumber + 1L)
                    disclosureUnits
                    recoverySpec.resources
                    recoverySpec.authorizedAt
            with
            | Ok() -> ()
            | Error { reason = ResourceFailure.Exhausted kind } -> abort (OperationFailure.ResourceExhausted kind)
            | Error failure -> invalidOp (sprintf "action recovery resource reservation failed: %A" failure.reason)

            let attemptUnits = attemptCapacity actionId recoverySpec authorization
            ensureCapacity connection transaction actionId attemptUnits 0L

            let attempt =
                insertAttempt
                    limits
                    agent
                    connection
                    transaction
                    actionId
                    (latestNumber + 1L)
                    (ActionAttemptKind.Recovery 1L)
                    (ActionAttempt.request initial)
                    recoverySpec
                    authorization

            addAuthorizationUsage connection transaction attemptUnits 0L

            Ok(ActionAttemptRecord.create attempt ActionAttemptDisposition.Created))
