namespace Galatea.Runtime

open System
open Galatea.Core
open Microsoft.Data.Sqlite

[<RequireQualifiedAccess>]
type ResourceKind =
    | Disclosure
    | ExternalTime
    | Retry
    | Spend

[<Struct>]
type ResourceUsage = private ResourceUsage of spendUnits: int64

module ResourceUsage =

    let tryCreate spendUnits =
        if spendUnits < 0L then
            None
        else
            Some(ResourceUsage spendUnits)

    let spendUnits (ResourceUsage value) = value
    let zero = ResourceUsage 0L

module ResourceKind =

    let all =
        [ ResourceKind.Disclosure
          ResourceKind.ExternalTime
          ResourceKind.Retry
          ResourceKind.Spend ]

    let internal text =
        function
        | ResourceKind.Disclosure -> "disclosure"
        | ResourceKind.ExternalTime -> "time"
        | ResourceKind.Retry -> "retry"
        | ResourceKind.Spend -> "spend"

    let internal parse =
        function
        | "disclosure" -> ResourceKind.Disclosure
        | "time" -> ResourceKind.ExternalTime
        | "retry" -> ResourceKind.Retry
        | "spend" -> ResourceKind.Spend
        | _ -> invalidOp "stored resource kind is invalid"

[<RequireQualifiedAccess>]
type ModelResourceLimit =
    | AttemptTime
    | AttemptSpend
    | AttemptsPerEvent

[<RequireQualifiedAccess>]
type ModelResourceLimitsError = Invalid of ModelResourceLimit

type ModelResourceLimits =
    private
        { disclosureValue: ResourceLimit
          timeValue: ResourceLimit
          retryValue: ResourceLimit
          spendValue: ResourceLimit
          maximumAttemptMillisecondsValue: int64
          maximumAttemptSpendValue: int64
          maximumAttemptsPerEventValue: int64 }

module ModelResourceLimits =

    let tryCreate disclosure time retry spend maximumAttemptMilliseconds maximumAttemptSpend maximumAttemptsPerEvent =
        if
            maximumAttemptMilliseconds <= 0L
            || maximumAttemptMilliseconds > int64 UInt32.MaxValue
            || maximumAttemptMilliseconds > ResourceLimit.maximum time
        then
            Error(ModelResourceLimitsError.Invalid ModelResourceLimit.AttemptTime)
        elif maximumAttemptSpend < 0L || maximumAttemptSpend > ResourceLimit.maximum spend then
            Error(ModelResourceLimitsError.Invalid ModelResourceLimit.AttemptSpend)
        elif maximumAttemptsPerEvent <= 0L then
            Error(ModelResourceLimitsError.Invalid ModelResourceLimit.AttemptsPerEvent)
        else
            Ok
                { disclosureValue = disclosure
                  timeValue = time
                  retryValue = retry
                  spendValue = spend
                  maximumAttemptMillisecondsValue = maximumAttemptMilliseconds
                  maximumAttemptSpendValue = maximumAttemptSpend
                  maximumAttemptsPerEventValue = maximumAttemptsPerEvent }

    let limit kind limits =
        match kind with
        | ResourceKind.Disclosure -> limits.disclosureValue
        | ResourceKind.ExternalTime -> limits.timeValue
        | ResourceKind.Retry -> limits.retryValue
        | ResourceKind.Spend -> limits.spendValue

    let maximumAttemptMilliseconds limits = limits.maximumAttemptMillisecondsValue

    let maximumAttemptSpend limits = limits.maximumAttemptSpendValue
    let maximumAttemptsPerEvent limits = limits.maximumAttemptsPerEventValue

[<RequireQualifiedAccess>]
type ActionResourceLimit =
    | AttemptTime
    | AttemptSpend

[<RequireQualifiedAccess>]
type ActionResourceLimitsError = Invalid of ActionResourceLimit

type ActionResourceLimits =
    private
        { disclosureValue: ResourceLimit
          timeValue: ResourceLimit
          retryValue: ResourceLimit
          spendValue: ResourceLimit
          maximumAttemptMillisecondsValue: int64
          maximumAttemptSpendValue: int64 }

module ActionResourceLimits =

    let tryCreate disclosure time retry spend maximumAttemptMilliseconds maximumAttemptSpend =
        if
            maximumAttemptMilliseconds <= 0L
            || maximumAttemptMilliseconds > int64 UInt32.MaxValue
            || maximumAttemptMilliseconds > ResourceLimit.maximum time
        then
            Error(ActionResourceLimitsError.Invalid ActionResourceLimit.AttemptTime)
        elif maximumAttemptSpend < 0L || maximumAttemptSpend > ResourceLimit.maximum spend then
            Error(ActionResourceLimitsError.Invalid ActionResourceLimit.AttemptSpend)
        else
            Ok
                { disclosureValue = disclosure
                  timeValue = time
                  retryValue = retry
                  spendValue = spend
                  maximumAttemptMillisecondsValue = maximumAttemptMilliseconds
                  maximumAttemptSpendValue = maximumAttemptSpend }

    let limit kind limits =
        match kind with
        | ResourceKind.Disclosure -> limits.disclosureValue
        | ResourceKind.ExternalTime -> limits.timeValue
        | ResourceKind.Retry -> limits.retryValue
        | ResourceKind.Spend -> limits.spendValue

    let maximumAttemptMilliseconds limits = limits.maximumAttemptMillisecondsValue
    let maximumAttemptSpend limits = limits.maximumAttemptSpendValue

type ResourceSnapshot =
    private
        { kindValue: ResourceKind
          consumedValue: int64
          ordinaryReservedValue: int64
          recoveryReservedValue: int64 }

module ResourceSnapshot =
    let kind snapshot = snapshot.kindValue
    let consumed snapshot = snapshot.consumedValue
    let ordinaryReserved snapshot = snapshot.ordinaryReservedValue
    let recoveryReserved snapshot = snapshot.recoveryReservedValue

[<RequireQualifiedAccess>]
type ResourceFailure =
    | Exhausted of ResourceKind
    | MissingReservation
    | ReservationConflict
    | InvalidSettlement
    | CorruptStore of string
    | StorageFailure of string

type ResourceError = { reason: ResourceFailure }

[<RequireQualifiedAccess>]
type ResourceSettlement =
    | NotStarted
    | Observed of spendUnits: int64 option
    | WorstCase

module internal ResourceLedger =

    let private poolText =
        function
        | ResourcePool.Ordinary -> "ordinary"
        | ResourcePool.Recovery -> "recovery"

    let private parsePool =
        function
        | "ordinary" -> ResourcePool.Ordinary
        | "recovery" -> ResourcePool.Recovery
        | _ -> invalidOp "stored resource pool is invalid"

    let private loadBalance (connection: SqliteConnection) (transaction: SqliteTransaction) kind =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT consumed_units, ordinary_reserved_units, recovery_reserved_units FROM resource_balances WHERE resource_kind = @resource_kind;"

        Rows.parameter command "@resource_kind" (ResourceKind.text kind)
        use reader = command.ExecuteReader()

        if not (reader.Read()) then
            invalidOp "resource balance is missing"

        let balance =
            ResourceBalance.tryCreate (reader.GetInt64(0)) (reader.GetInt64(1)) (reader.GetInt64(2))
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "stored resource balance is invalid: %A" failure))

        if reader.Read() then
            invalidOp "resource balance is duplicated"

        balance

    let private saveBalance (connection: SqliteConnection) (transaction: SqliteTransaction) kind prior next =
        let updated =
            Rows.execute
                connection
                transaction
                "UPDATE resource_balances SET consumed_units = @next_consumed, ordinary_reserved_units = @next_ordinary, recovery_reserved_units = @next_recovery WHERE resource_kind = @resource_kind AND consumed_units = @prior_consumed AND ordinary_reserved_units = @prior_ordinary AND recovery_reserved_units = @prior_recovery;"
                [ "@next_consumed", box (ResourceBalance.consumed next)
                  "@next_ordinary", box (ResourceBalance.ordinaryReserved next)
                  "@next_recovery", box (ResourceBalance.recoveryReserved next)
                  "@resource_kind", box (ResourceKind.text kind)
                  "@prior_consumed", box (ResourceBalance.consumed prior)
                  "@prior_ordinary", box (ResourceBalance.ordinaryReserved prior)
                  "@prior_recovery", box (ResourceBalance.recoveryReserved prior) ]

        if updated <> 1 then
            invalidOp "resource balance changed during its ledger transaction"

    let private modelAmounts contextUnits attemptNumber limits =
        [ ResourceKind.Disclosure, contextUnits
          ResourceKind.ExternalTime, ModelResourceLimits.maximumAttemptMilliseconds limits
          ResourceKind.Retry, if attemptNumber > 1L then 1L else 0L
          ResourceKind.Spend, ModelResourceLimits.maximumAttemptSpend limits ]

    let private reserveInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        ownerKind
        owner
        pool
        amounts
        limit
        openedAt
        =
        let prepared =
            amounts
            |> List.map (fun (kind, amount) ->
                let prior = loadBalance connection transaction kind

                match ResourceBalance.tryReserve pool amount (limit kind) prior with
                | Ok next -> Ok(kind, amount, prior, next)
                | Error ResourceBalanceError.Exhausted -> Error { reason = ResourceFailure.Exhausted kind }
                | Error failure -> invalidOp (sprintf "resource reservation is invalid: %A" failure))

        match
            prepared
            |> List.tryPick (function
                | Error failure -> Some failure
                | Ok _ -> None)
        with
        | Some failure -> Error failure
        | None ->
            for result in prepared do
                let kind, amount, prior, next =
                    result
                    |> Result.defaultWith (fun _ -> invalidOp "validated resource reservation disappeared")

                saveBalance connection transaction kind prior next

                Rows.execute
                    connection
                    transaction
                    "INSERT INTO resource_reservations(owner_kind, owner_identity, resource_kind, pool, reserved_units, status, consumed_units, opened_at, settled_at) VALUES (@owner_kind, @owner_identity, @resource_kind, @pool, @reserved_units, 'open', NULL, @opened_at, NULL);"
                    [ "@owner_kind", box ownerKind
                      "@owner_identity", box owner
                      "@resource_kind", box (ResourceKind.text kind)
                      "@pool", box (poolText pool)
                      "@reserved_units", box amount
                      "@opened_at", box (let (Instant value) = openedAt in value) ]
                |> ignore

            Ok()

    let reserveModelInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        owner
        contextUnits
        attemptNumber
        limits
        openedAt
        =
        let pool =
            if attemptNumber = 1L then
                ResourcePool.Ordinary
            else
                ResourcePool.Recovery

        reserveInTransaction
            connection
            transaction
            "model"
            owner
            pool
            (modelAmounts contextUnits attemptNumber limits)
            (fun kind -> ModelResourceLimits.limit kind limits)
            openedAt

    let actionOwner actionId (attemptNumber: int64) =
        ActionId.toText actionId
        + ":"
        + attemptNumber.ToString(Globalization.CultureInfo.InvariantCulture)

    let reserveActionInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        attemptNumber
        disclosureUnits
        limits
        openedAt
        =
        let pool =
            if attemptNumber = 1L then
                ResourcePool.Ordinary
            else
                ResourcePool.Recovery

        let amounts =
            [ ResourceKind.Disclosure, disclosureUnits
              ResourceKind.ExternalTime, ActionResourceLimits.maximumAttemptMilliseconds limits
              ResourceKind.Retry, if attemptNumber > 1L then 1L else 0L
              ResourceKind.Spend, ActionResourceLimits.maximumAttemptSpend limits ]

        reserveInTransaction
            connection
            transaction
            "action"
            (actionOwner actionId attemptNumber)
            pool
            amounts
            (fun kind -> ActionResourceLimits.limit kind limits)
            openedAt

    let private observedAmount settlement kind reserved openedAt completedAt =
        match settlement, kind with
        | ResourceSettlement.NotStarted, ResourceKind.Retry -> reserved
        | ResourceSettlement.NotStarted, _ -> 0L
        | ResourceSettlement.WorstCase, _ -> reserved
        | ResourceSettlement.Observed _, ResourceKind.Disclosure -> reserved
        | ResourceSettlement.Observed _, ResourceKind.Retry -> reserved
        | ResourceSettlement.Observed spend, ResourceKind.Spend -> spend |> Option.defaultValue reserved
        | ResourceSettlement.Observed _, ResourceKind.ExternalTime -> max 0L (completedAt - openedAt)

    let private settleInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        ownerKind
        owner
        settlement
        completedAt
        =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT resource_kind, pool, reserved_units, opened_at FROM resource_reservations WHERE owner_kind = @owner_kind AND owner_identity = @owner_identity AND status = 'open' ORDER BY resource_kind;"

        Rows.parameter command "@owner_kind" ownerKind
        Rows.parameter command "@owner_identity" owner
        use reader = command.ExecuteReader()
        let rows = ResizeArray<_>()

        while reader.Read() do
            rows.Add(
                ResourceKind.parse (reader.GetString(0)),
                parsePool (reader.GetString(1)),
                reader.GetInt64(2),
                reader.GetInt64(3)
            )

        reader.Close()

        if rows.Count <> ResourceKind.all.Length then
            Error { reason = ResourceFailure.MissingReservation }
        else
            let (Instant completedAtValue) = completedAt

            for kind, pool, reserved, openedAt in rows do
                let consumed = observedAmount settlement kind reserved openedAt completedAtValue
                let prior = loadBalance connection transaction kind

                let next =
                    ResourceBalance.settleObserved pool reserved consumed prior
                    |> Result.defaultWith (fun failure ->
                        invalidOp (sprintf "resource settlement is invalid: %A" failure))

                saveBalance connection transaction kind prior next

                let updated =
                    Rows.execute
                        connection
                        transaction
                        "UPDATE resource_reservations SET status = 'settled', consumed_units = @consumed_units, settled_at = @settled_at WHERE owner_kind = @owner_kind AND owner_identity = @owner_identity AND resource_kind = @resource_kind AND status = 'open';"
                        [ "@consumed_units", box consumed
                          "@settled_at", box completedAtValue
                          "@owner_kind", box ownerKind
                          "@owner_identity", box owner
                          "@resource_kind", box (ResourceKind.text kind) ]

                if updated <> 1 then
                    invalidOp "resource reservation changed during settlement"

            Ok()

    let settleModelInTransaction connection transaction owner settlement completedAt =
        settleInTransaction connection transaction "model" owner settlement completedAt

    let settleActionInTransaction connection transaction actionId attemptNumber settlement completedAt =
        settleInTransaction connection transaction "action" (actionOwner actionId attemptNumber) settlement completedAt

    let actionReservationIsOpenInTransaction
        (connection: SqliteConnection)
        (transaction: SqliteTransaction)
        actionId
        attemptNumber
        =
        let owner = actionOwner actionId attemptNumber

        let totalRows =
            Rows.scalarInt64
                connection
                transaction
                "SELECT COUNT(*) FROM resource_reservations WHERE owner_kind = 'action' AND owner_identity = @owner_identity;"
                [ "@owner_identity", box owner ]

        let openRows =
            Rows.scalarInt64
                connection
                transaction
                "SELECT COUNT(*) FROM resource_reservations WHERE owner_kind = 'action' AND owner_identity = @owner_identity AND status = 'open';"
                [ "@owner_identity", box owner ]

        if
            totalRows <> int64 ResourceKind.all.Length
            || (openRows <> 0L && openRows <> totalRows)
        then
            invalidOp "action resource reservation set is incomplete"

        openRows = totalRows

    let maximumModelTimeInTransaction (connection: SqliteConnection) (transaction: SqliteTransaction) owner =
        use command = connection.CreateCommand()
        command.Transaction <- transaction

        command.CommandText <-
            "SELECT reserved_units FROM resource_reservations WHERE owner_kind = 'model' AND owner_identity = @owner_identity AND resource_kind = 'time';"

        Rows.parameter command "@owner_identity" owner
        let value = command.ExecuteScalar()

        if isNull value || Convert.IsDBNull value then
            invalidOp "model time reservation is missing"

        let maximum = Convert.ToInt64 value

        if maximum <= 0L || maximum > int64 UInt32.MaxValue then
            invalidOp "model time reservation is invalid"

        maximum

module Resources =

    let snapshot agent =
        try
            use connection = Store.openConnection SqliteOpenMode.ReadOnly (Agent.store agent)

            use transaction = connection.BeginTransaction(true)
            use command = connection.CreateCommand()
            command.Transaction <- transaction

            command.CommandText <-
                "SELECT resource_kind, consumed_units, ordinary_reserved_units, recovery_reserved_units FROM resource_balances ORDER BY resource_kind;"

            use reader = command.ExecuteReader()
            let values = ResizeArray<ResourceSnapshot>()

            while reader.Read() do
                values.Add
                    { kindValue = ResourceKind.parse (reader.GetString(0))
                      consumedValue = reader.GetInt64(1)
                      ordinaryReservedValue = reader.GetInt64(2)
                      recoveryReservedValue = reader.GetInt64(3) }

            if values.Count <> ResourceKind.all.Length then
                invalidOp "resource ledger is incomplete"

            transaction.Commit()
            Ok(List.ofSeq values)
        with
        | :? InvalidOperationException as failure -> Error { reason = ResourceFailure.CorruptStore failure.Message }
        | :? SqliteException as failure -> Error { reason = ResourceFailure.StorageFailure failure.Message }
        | :? System.IO.IOException as failure -> Error { reason = ResourceFailure.StorageFailure failure.Message }
        | :? UnauthorizedAccessException as failure -> Error { reason = ResourceFailure.StorageFailure failure.Message }
