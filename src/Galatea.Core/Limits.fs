namespace Galatea.Core

[<RequireQualifiedAccess>]
type ResourcePool =
    | Ordinary
    | Recovery

[<RequireQualifiedAccess>]
type ResourceLimitError =
    | Negative
    | ProtectionExceedsMaximum

type ResourceLimit =
    private
        { maximumValue: int64
          protectedValue: int64 }

module ResourceLimit =

    let tryCreate maximum protectedUnits =
        if maximum < 0L || protectedUnits < 0L then
            Error ResourceLimitError.Negative
        elif protectedUnits > maximum then
            Error ResourceLimitError.ProtectionExceedsMaximum
        else
            Ok
                { maximumValue = maximum
                  protectedValue = protectedUnits }

    let maximum limit = limit.maximumValue
    let protectedUnits limit = limit.protectedValue

[<RequireQualifiedAccess>]
type ResourceBalanceError =
    | Negative
    | Overflow
    | Exhausted
    | ReservationMissing
    | SettlementExceedsReservation

type ResourceBalance =
    private
        { consumedValue: int64
          ordinaryReservedValue: int64
          recoveryReservedValue: int64 }

module ResourceBalance =

    let private checkedAdd left right =
        if left < 0L || right < 0L || left > System.Int64.MaxValue - right then
            None
        else
            Some(left + right)

    let tryCreate consumed ordinaryReserved recoveryReserved =
        if consumed < 0L || ordinaryReserved < 0L || recoveryReserved < 0L then
            Error ResourceBalanceError.Negative
        else
            match
                checkedAdd consumed ordinaryReserved
                |> Option.bind (fun value -> checkedAdd value recoveryReserved)
            with
            | None -> Error ResourceBalanceError.Overflow
            | Some _ ->
                Ok
                    { consumedValue = consumed
                      ordinaryReservedValue = ordinaryReserved
                      recoveryReservedValue = recoveryReserved }

    let empty =
        { consumedValue = 0L
          ordinaryReservedValue = 0L
          recoveryReservedValue = 0L }

    let consumed balance = balance.consumedValue
    let ordinaryReserved balance = balance.ordinaryReservedValue
    let recoveryReserved balance = balance.recoveryReservedValue

    let totalReserved balance =
        balance.ordinaryReservedValue + balance.recoveryReservedValue

    let total balance =
        balance.consumedValue + totalReserved balance

    let available pool limit balance =
        let ceiling =
            match pool with
            | ResourcePool.Ordinary -> ResourceLimit.maximum limit - ResourceLimit.protectedUnits limit
            | ResourcePool.Recovery -> ResourceLimit.maximum limit

        max 0L (ceiling - total balance)

    let tryReserve pool amount limit balance =
        if amount < 0L then
            Error ResourceBalanceError.Negative
        elif amount > available pool limit balance then
            Error ResourceBalanceError.Exhausted
        else
            match pool with
            | ResourcePool.Ordinary ->
                Ok
                    { balance with
                        ordinaryReservedValue = balance.ordinaryReservedValue + amount }
            | ResourcePool.Recovery ->
                Ok
                    { balance with
                        recoveryReservedValue = balance.recoveryReservedValue + amount }

    let private reserved pool balance =
        match pool with
        | ResourcePool.Ordinary -> balance.ordinaryReservedValue
        | ResourcePool.Recovery -> balance.recoveryReservedValue

    let private replaceReserved pool value balance =
        match pool with
        | ResourcePool.Ordinary ->
            { balance with
                ordinaryReservedValue = value }
        | ResourcePool.Recovery ->
            { balance with
                recoveryReservedValue = value }

    let settle pool reservedAmount consumedAmount balance =
        if reservedAmount < 0L || consumedAmount < 0L then
            Error ResourceBalanceError.Negative
        elif consumedAmount > reservedAmount then
            Error ResourceBalanceError.SettlementExceedsReservation
        elif reserved pool balance < reservedAmount then
            Error ResourceBalanceError.ReservationMissing
        elif balance.consumedValue > System.Int64.MaxValue - consumedAmount then
            Error ResourceBalanceError.Overflow
        else
            balance
            |> replaceReserved pool (reserved pool balance - reservedAmount)
            |> fun value ->
                Ok
                    { value with
                        consumedValue = value.consumedValue + consumedAmount }

    let settleObserved pool reservedAmount consumedAmount balance =
        if reservedAmount < 0L || consumedAmount < 0L then
            Error ResourceBalanceError.Negative
        elif reserved pool balance < reservedAmount then
            Error ResourceBalanceError.ReservationMissing
        elif balance.consumedValue > System.Int64.MaxValue - consumedAmount then
            Error ResourceBalanceError.Overflow
        else
            balance
            |> replaceReserved pool (reserved pool balance - reservedAmount)
            |> fun value ->
                Ok
                    { value with
                        consumedValue = value.consumedValue + consumedAmount }
