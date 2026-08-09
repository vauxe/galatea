namespace Galatea.Runtime

open System
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type StatusLimit = ItemsPerCategory

[<RequireQualifiedAccess>]
type StatusLimitsError = Invalid of StatusLimit

type StatusLimits =
    private
        { maximumItemsValue: int
          storageLimitValue: ResourceLimit
          externalLimitsValue: ActionResourceLimits }

module StatusLimits =

    let tryCreate maximumItems admission externalLimits =
        if maximumItems < 1 then
            Error(StatusLimitsError.Invalid StatusLimit.ItemsPerCategory)
        else
            let storageLimit =
                ResourceLimit.tryCreate
                    (AdmissionLimits.totalCapacityUnits admission)
                    (AdmissionLimits.recoveryReserveUnits admission)
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "validated admission limits have invalid storage capacity: %A" failure))

            Ok
                { maximumItemsValue = maximumItems
                  storageLimitValue = storageLimit
                  externalLimitsValue = externalLimits }

    let maximumItems limits = limits.maximumItemsValue
    let storageLimit limits = limits.storageLimitValue

    let externalLimit kind limits =
        ActionResourceLimits.limit kind limits.externalLimitsValue

type StatusItem =
    private
        { identityValue: string
          threadValue: string option
          positionValue: int64 option
          revisionValue: int64 option
          stateValue: string
          detailValue: string option
          atValue: Instant option
          workingDirectoryValue: string option }

module StatusItem =
    let identity item = item.identityValue
    let thread item = item.threadValue
    let position item = item.positionValue
    let revision item = item.revisionValue
    let state item = item.stateValue
    let detail item = item.detailValue
    let at item = item.atValue
    let workingDirectory item = item.workingDirectoryValue

type StatusPage =
    private
        { totalValue: int64
          itemValues: StatusItem list }

module StatusPage =
    let total page = page.totalValue
    let items page = page.itemValues

    let truncated page =
        page.totalValue > int64 page.itemValues.Length

type StatusLimitSnapshot =
    private
        { nameValue: string
          consumedValue: int64
          ordinaryReservedValue: int64
          recoveryReservedValue: int64
          maximumValue: int64
          protectedValue: int64
          ordinaryAvailableValue: int64
          nearExhaustionValue: bool }

module StatusLimitSnapshot =
    let name snapshot = snapshot.nameValue
    let consumed snapshot = snapshot.consumedValue
    let ordinaryReserved snapshot = snapshot.ordinaryReservedValue
    let recoveryReserved snapshot = snapshot.recoveryReservedValue
    let maximum snapshot = snapshot.maximumValue
    let protectedUnits snapshot = snapshot.protectedValue
    let ordinaryAvailable snapshot = snapshot.ordinaryAvailableValue
    let nearExhaustion snapshot = snapshot.nearExhaustionValue

type StatusSnapshot =
    private
        { profileValue: Profile
          goalsValue: StatusPage
          activeThreadsValue: StatusPage
          pendingEventsValue: StatusPage
          latestAcceptedEventValue: StatusItem option
          recordedModelCallsValue: StatusPage
          rejectedModelCallsValue: StatusPage
          undispatchedActionsValue: StatusPage
          openActionsValue: StatusPage
          uncertainOutcomesValue: StatusPage
          mayStillRunEffectsValue: StatusPage
          exhaustedRecoveryValue: StatusPage
          activeRemindersValue: StatusPage
          blockedWorkValue: StatusPage
          limitValues: StatusLimitSnapshot list }

module StatusSnapshot =
    let profile snapshot = snapshot.profileValue
    let goals snapshot = snapshot.goalsValue
    let activeThreads snapshot = snapshot.activeThreadsValue
    let pendingEvents snapshot = snapshot.pendingEventsValue
    let latestAcceptedEvent snapshot = snapshot.latestAcceptedEventValue
    let recordedModelCalls snapshot = snapshot.recordedModelCallsValue
    let rejectedModelCalls snapshot = snapshot.rejectedModelCallsValue
    let undispatchedActions snapshot = snapshot.undispatchedActionsValue
    let openActions snapshot = snapshot.openActionsValue
    let uncertainOutcomes snapshot = snapshot.uncertainOutcomesValue
    let mayStillRunEffects snapshot = snapshot.mayStillRunEffectsValue
    let exhaustedRecovery snapshot = snapshot.exhaustedRecoveryValue
    let activeReminders snapshot = snapshot.activeRemindersValue
    let blockedWork snapshot = snapshot.blockedWorkValue
    let limits snapshot = snapshot.limitValues

[<RequireQualifiedAccess>]
type StatusFailure =
    | InvalidContentReference of ContentFailure
    | CorruptStore of message: string
    | StorageFailure of message: string

type StatusError = { reason: StatusFailure }

module Status =

    let private error reason = Error { reason = reason }

    let private optionalString (reader: SqliteDataReader) ordinal =
        if reader.IsDBNull ordinal then
            None
        else
            Some(reader.GetString ordinal)

    let private optionalInt64 (reader: SqliteDataReader) ordinal =
        if reader.IsDBNull ordinal then
            None
        else
            Some(reader.GetInt64 ordinal)

    let private item identity thread position revision state detail at workingDirectory =
        { identityValue = identity
          threadValue = thread
          positionValue = position
          revisionValue = revision
          stateValue = state
          detailValue = detail
          atValue = at
          workingDirectoryValue = workingDirectory }

    let private readPageWithParameters
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        maximumItems
        countSql
        selectSql
        parameters
        read
        =
        let total = Rows.scalarInt64 connection transaction countSql parameters
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <- selectSql

        for name, value in parameters do
            Rows.parameter command name value

        Rows.parameter command "@limit" maximumItems
        use reader = command.ExecuteReader()
        let items = ResizeArray<StatusItem>()

        while reader.Read() do
            items.Add(read reader)

        { totalValue = total
          itemValues = List.ofSeq items }

    let private readPage connection transaction maximumItems countSql selectSql read =
        readPageWithParameters connection transaction maximumItems countSql selectSql [] read

    let private goalState =
        function
        | GoalStatus.Active -> "active"
        | GoalStatus.Deferred _ -> "deferred"
        | GoalStatus.Completed _ -> "completed"
        | GoalStatus.Retired _ -> "retired"

    let private goals maximum views =
        let values = CurrentViews.goals views

        { totalValue = int64 values.Length
          itemValues =
            values
            |> List.truncate maximum
            |> List.map (fun goal ->
                item
                    (GoalId.toText (Goal.id goal))
                    None
                    None
                    (Some(Revision.toInt64 (Goal.revision goal)))
                    (goalState (Goal.status goal))
                    (Goal.status goal
                     |> GoalStatus.reason
                     |> Option.map (NonBlankText.text >> ExactText.value))
                    None
                    None) }

    let private activeThreads connection transaction maximum activeAt =
        readPageWithParameters
            connection
            transaction
            maximum
            ("SELECT COUNT(*) FROM threads t WHERE " + ThreadActivity.statusPredicate + ";")
            ("SELECT t.thread_id, t.event_position, t.revision, t.working_directory FROM threads t WHERE "
             + ThreadActivity.statusPredicate
             + " ORDER BY t.thread_id LIMIT @limit;")
            (ThreadActivity.statusParameters activeAt)
            (fun reader ->
                item
                    (reader.GetString(0))
                    None
                    (Some(reader.GetInt64(1)))
                    (Some(reader.GetInt64(2)))
                    "active"
                    None
                    None
                    (Some(reader.GetString(3))))

    let private pendingEvents connection transaction maximum =
        readPage
            connection
            transaction
            maximum
            "SELECT COUNT(*) FROM events WHERE status = 'pending';"
            "SELECT event_id, thread_id, admission_position, kind, admitted_at, source_adapter, source_channel, source_principal FROM events WHERE status = 'pending' ORDER BY admission_position LIMIT @limit;"
            (fun reader ->
                let source =
                    reader.GetString(5)
                    + ":"
                    + reader.GetString(6)
                    + (reader |> optionalString <| 7
                       |> Option.map (fun value -> ":" + value)
                       |> Option.defaultValue "")

                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    None
                    ("pending:" + reader.GetString(3))
                    (Some source)
                    (Some(Instant(reader.GetInt64(4))))
                    None)

    let private latestAcceptedEvent (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT event_id, thread_id, accepted_event_position, kind, admitted_at, source_adapter, source_channel FROM events WHERE status = 'accepted' ORDER BY accepted_history_position DESC LIMIT 1;"

        use reader = command.ExecuteReader()

        if reader.Read() then
            Some(
                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    None
                    ("accepted:" + reader.GetString(3))
                    (Some(reader.GetString(5) + ":" + reader.GetString(6)))
                    (Some(Instant(reader.GetInt64(4))))
                    None
            )
        else
            None

    let private recordedModelCalls connection transaction maximum =
        readPage
            connection
            transaction
            maximum
            "SELECT COUNT(*) FROM model_calls WHERE status = 'recorded';"
            "SELECT call_id, thread_id, attempt_number, event_id, recorded_at FROM model_calls WHERE status = 'recorded' ORDER BY recorded_at, call_id LIMIT @limit;"
            (fun reader ->
                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    None
                    "recorded"
                    (Some("event:" + reader.GetString(3)))
                    (Some(Instant(reader.GetInt64(4))))
                    None)

    let private rejectedModelCalls connection transaction maximum =
        readPage
            connection
            transaction
            maximum
            "SELECT COUNT(*) FROM model_calls WHERE status = 'rejected';"
            "SELECT m.call_id, m.thread_id, m.attempt_number, m.closed_at, CASE WHEN a.status IN ('failed', 'lost') THEN a.status ELSE 'rejected' END, COALESCE(a.diagnostic, m.rejection) FROM model_calls m LEFT JOIN model_attempts a ON a.call_id = m.call_id WHERE m.status = 'rejected' ORDER BY m.closed_at DESC, m.call_id DESC LIMIT @limit;"
            (fun reader ->
                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    None
                    (reader.GetString(4))
                    (Some(reader.GetString(5)))
                    (Some(Instant(reader.GetInt64(3))))
                    None)

    let private undispatchedActions connection transaction maximum =
        readPage
            connection
            transaction
            maximum
            "SELECT COUNT(*) FROM actions WHERE status = 'recorded';"
            "SELECT action_id, thread_id, action_order, intent_kind, tool_name FROM actions WHERE status = 'recorded' ORDER BY history_position LIMIT @limit;"
            (fun reader ->
                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    None
                    ("undispatched:" + reader.GetString(3))
                    (reader |> optionalString <| 4)
                    None
                    None)

    let private openActions connection transaction maximum =
        readPage
            connection
            transaction
            maximum
            "SELECT COUNT(*) FROM actions WHERE status IN ('authorized', 'open');"
            "SELECT action_id, thread_id, action_order, status, intent_kind, tool_name FROM actions WHERE status IN ('authorized', 'open') ORDER BY history_position LIMIT @limit;"
            (fun reader ->
                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    None
                    (reader.GetString(3) + ":" + reader.GetString(4))
                    (reader |> optionalString <| 5)
                    None
                    None)

    let private currentActionChanges connection transaction maximum predicate state =
        let current =
            predicate
            + " AND NOT EXISTS (SELECT 1 FROM action_changes settled WHERE settled.action_id = c.action_id AND settled.kind = 'settlement' AND settled.change_number > c.change_number) AND c.change_number = (SELECT MAX(latest.change_number) FROM action_changes latest WHERE latest.action_id = c.action_id AND "
            + predicate.Replace("c.", "latest.")
            + ")"

        readPage
            connection
            transaction
            maximum
            ("SELECT COUNT(*) FROM action_changes c WHERE " + current + ";")
            ("SELECT c.action_id, a.thread_id, c.change_number, c.recorded_at, c.content_id FROM action_changes c JOIN actions a ON a.action_id = c.action_id WHERE "
             + current
             + " ORDER BY c.recorded_at, c.action_id LIMIT @limit;")
            (fun reader ->
                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    None
                    state
                    (Some("content:" + reader.GetString(4)))
                    (Some(Instant(reader.GetInt64(3))))
                    None)

    let private uncertainOutcomes connection transaction maximum =
        let tools =
            currentActionChanges
                connection
                transaction
                maximum
                "c.kind = 'invocation' AND c.invocation_outcome = 'uncertain'"
                "uncertain"

        let replies =
            readPage
                connection
                transaction
                maximum
                "SELECT COUNT(*) FROM reply_delivery_attempts WHERE status = 'uncertain';"
                "SELECT r.action_id, a.thread_id, a.action_order, r.completed_at, r.diagnostic FROM reply_delivery_attempts r JOIN actions a ON a.action_id = r.action_id WHERE r.status = 'uncertain' ORDER BY r.completed_at, r.action_id LIMIT @limit;"
                (fun reader ->
                    item
                        (reader.GetString(0))
                        (Some(reader.GetString(1)))
                        (Some(reader.GetInt64(2)))
                        None
                        "uncertain"
                        (Some(reader.GetString(4)))
                        (Some(Instant(reader.GetInt64(3))))
                        None)

        let items =
            tools.itemValues @ replies.itemValues
            |> List.sortBy (fun value -> value.atValue, value.identityValue)
            |> List.truncate maximum

        { totalValue = tools.totalValue + replies.totalValue
          itemValues = items }

    let private exhaustedRecovery connection transaction maximum =
        let predicate =
            "c.kind = 'recovery_exhausted' AND NOT EXISTS (SELECT 1 FROM action_changes settled WHERE settled.action_id = c.action_id AND settled.kind = 'settlement' AND settled.change_number > c.change_number) AND c.change_number = (SELECT MAX(latest.change_number) FROM action_changes latest WHERE latest.action_id = c.action_id AND latest.kind = 'recovery_exhausted')"

        readPage
            connection
            transaction
            maximum
            ("SELECT COUNT(*) FROM action_changes c WHERE " + predicate + ";")
            ("SELECT c.action_id, a.thread_id, c.change_number, c.recorded_at, c.content_id FROM action_changes c JOIN actions a ON a.action_id = c.action_id WHERE "
             + predicate
             + " ORDER BY c.recorded_at, c.action_id LIMIT @limit;")
            (fun reader ->
                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    None
                    "recovery_exhausted"
                    (Some("content:" + reader.GetString(4)))
                    (Some(Instant(reader.GetInt64(3))))
                    None)

    let private activeReminders connection transaction maximum =
        readPage
            connection
            transaction
            maximum
            "SELECT COUNT(*) FROM reminders WHERE status = 'active';"
            "SELECT reminder_id, thread_id, reminder_position, revision, schedule_kind, next_scheduled_at, backlog_count FROM reminders WHERE status = 'active' ORDER BY reminder_position LIMIT @limit;"
            (fun reader ->
                let detail =
                    reader |> optionalInt64 <| 6
                    |> Option.map (fun value -> sprintf "backlog:%d" value)

                item
                    (reader.GetString(0))
                    (Some(reader.GetString(1)))
                    (Some(reader.GetInt64(2)))
                    (Some(reader.GetInt64(3)))
                    ("active:" + reader.GetString(4))
                    detail
                    (Some(Instant(reader.GetInt64(5))))
                    None)

    let private blockedWork connection transaction maximum =
        let predicate =
            "s.status = 'blocked' AND NOT EXISTS (SELECT 1 FROM scheduler_turns later WHERE later.work_kind = s.work_kind AND later.work_identity = s.work_identity AND later.turn_number > s.turn_number)"

        readPage
            connection
            transaction
            maximum
            ("SELECT COUNT(*) FROM scheduler_turns s WHERE " + predicate + ";")
            ("SELECT s.work_identity, s.work_kind, s.work_position, s.work_version, s.blocker, s.retry_at FROM scheduler_turns s WHERE "
             + predicate
             + " ORDER BY s.turn_number LIMIT @limit;")
            (fun reader ->
                item
                    (reader.GetString(0))
                    None
                    (Some(reader.GetInt64(2)))
                    (Some(reader.GetInt64(3)))
                    ("blocked:" + reader.GetString(1))
                    (Some(reader.GetString(4)))
                    (reader |> optionalInt64 <| 5 |> Option.map Instant)
                    None)

    let private limitSnapshot name limit consumed ordinaryReserved recoveryReserved =
        let maximum = ResourceLimit.maximum limit
        let protectedUnits = ResourceLimit.protectedUnits limit
        let used = consumed + ordinaryReserved + recoveryReserved
        let ordinaryCapacity = maximum - protectedUnits
        let available = max 0L (ordinaryCapacity - used)

        let threshold =
            if ordinaryCapacity = 0L then
                0L
            else
                max 1L (ordinaryCapacity / 10L)

        { nameValue = name
          consumedValue = consumed
          ordinaryReservedValue = ordinaryReserved
          recoveryReservedValue = recoveryReserved
          maximumValue = maximum
          protectedValue = protectedUnits
          ordinaryAvailableValue = available
          nearExhaustionValue = available <= threshold }

    let private limitSnapshots (limits: StatusLimits) (connection: SqliteConnection) (transaction: SqliteTransaction) =
        use storage = connection.CreateCommand()
        storage.Transaction <- transaction

        storage.CommandText <-
            "SELECT ordinary_admission_units + retained_record_units, open_reserve_units, protected_reserve_units FROM resource_usage WHERE singleton = 1;"

        use storageReader = storage.ExecuteReader()

        if not (storageReader.Read()) then
            invalidOp "storage resource usage is missing"

        let storageSnapshot =
            limitSnapshot
                "storage"
                (StatusLimits.storageLimit limits)
                (storageReader.GetInt64(0))
                (storageReader.GetInt64(1))
                (storageReader.GetInt64(2))

        if storageReader.Read() then
            invalidOp "storage resource usage is duplicated"

        storageReader.Close()
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT resource_kind, consumed_units, ordinary_reserved_units, recovery_reserved_units FROM resource_balances ORDER BY resource_kind;"

        use reader = command.ExecuteReader()
        let external = ResizeArray<StatusLimitSnapshot>()

        while reader.Read() do
            let kind = ResourceKind.parse (reader.GetString(0))

            external.Add(
                limitSnapshot
                    (ResourceKind.text kind)
                    (StatusLimits.externalLimit kind limits)
                    (reader.GetInt64(1))
                    (reader.GetInt64(2))
                    (reader.GetInt64(3))
            )

        if external.Count <> ResourceKind.all.Length then
            invalidOp "target external resource balances are incomplete"

        storageSnapshot :: List.ofSeq external

    let read limits stateLimits activeAt agent =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)

            match State.loadCurrentViewsInTransaction stateLimits agent connection transaction with
            | Error failure -> error (StatusFailure.InvalidContentReference failure)
            | Ok views ->
                let maximum = StatusLimits.maximumItems limits

                let snapshot =
                    { profileValue = CurrentViews.profile views
                      goalsValue = goals maximum views
                      activeThreadsValue = activeThreads connection transaction maximum activeAt
                      pendingEventsValue = pendingEvents connection transaction maximum
                      latestAcceptedEventValue = latestAcceptedEvent connection transaction
                      recordedModelCallsValue = recordedModelCalls connection transaction maximum
                      rejectedModelCallsValue = rejectedModelCalls connection transaction maximum
                      undispatchedActionsValue = undispatchedActions connection transaction maximum
                      openActionsValue = openActions connection transaction maximum
                      uncertainOutcomesValue = uncertainOutcomes connection transaction maximum
                      mayStillRunEffectsValue =
                        currentActionChanges
                            connection
                            transaction
                            maximum
                            "c.kind = 'invocation' AND c.effect_settlement = 'may_still_run'"
                            "may_still_run"
                      exhaustedRecoveryValue = exhaustedRecovery connection transaction maximum
                      activeRemindersValue = activeReminders connection transaction maximum
                      blockedWorkValue = blockedWork connection transaction maximum
                      limitValues = limitSnapshots limits connection transaction }

                transaction.Commit()
                Ok snapshot
        with
        | :? InvalidOperationException as failure -> error (StatusFailure.CorruptStore failure.Message)
        | :? SqliteException as failure -> error (StatusFailure.StorageFailure failure.Message)
        | :? IOException as failure -> error (StatusFailure.StorageFailure failure.Message)
        | :? UnauthorizedAccessException as failure -> error (StatusFailure.StorageFailure failure.Message)
