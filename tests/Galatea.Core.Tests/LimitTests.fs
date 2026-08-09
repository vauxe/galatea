module Galatea.Core.LimitTests

open Expecto
open FsCheck
open Galatea.Core

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let ``ordinary work preserves protected capacity and recovery can use it`` () =
    let limit = ResourceLimit.tryCreate 100L 20L |> requireOk "resource limit"

    let ordinary =
        ResourceBalance.tryReserve ResourcePool.Ordinary 80L limit ResourceBalance.empty
        |> requireOk "ordinary reservation"

    Expect.equal
        (ResourceBalance.available ResourcePool.Ordinary limit ordinary)
        0L
        "ordinary work cannot enter protected capacity"

    Expect.equal
        (ResourceBalance.available ResourcePool.Recovery limit ordinary)
        20L
        "recovery can use the protected remainder"

    let recovery =
        ResourceBalance.tryReserve ResourcePool.Recovery 20L limit ordinary
        |> requireOk "recovery reservation"

    Expect.equal (ResourceBalance.total recovery) 100L "the exact limit is reachable without overflow"

let ``settlement consumes only observed work and releases the remainder`` () =
    let limit = ResourceLimit.tryCreate 100L 10L |> requireOk "resource limit"

    let reserved =
        ResourceBalance.tryReserve ResourcePool.Ordinary 50L limit ResourceBalance.empty
        |> requireOk "reservation"

    let settled =
        ResourceBalance.settle ResourcePool.Ordinary 50L 17L reserved
        |> requireOk "settlement"

    Expect.equal (ResourceBalance.consumed settled) 17L "known use becomes consumed"
    Expect.equal (ResourceBalance.totalReserved settled) 0L "unused reservation is released"
    Expect.equal (ResourceBalance.available ResourcePool.Ordinary limit settled) 73L "released capacity is reusable"

let ``successful reserve and settlement preserve finite balance``
    (NonNegativeInt maximumSeed)
    (NonNegativeInt protectedSeed)
    (NonNegativeInt requestedSeed)
    (NonNegativeInt consumedSeed)
    =
    let maximum = int64 maximumSeed
    let protectedUnits = int64 protectedSeed % (maximum + 1L)
    let consumed = int64 consumedSeed % (maximum + 1L)

    let limit =
        ResourceLimit.tryCreate maximum protectedUnits |> requireOk "generated limit"

    let balance =
        ResourceBalance.tryCreate consumed 0L 0L |> requireOk "generated balance"

    let available = ResourceBalance.available ResourcePool.Recovery limit balance
    let requested = int64 requestedSeed % (available + 1L)

    let reserved =
        ResourceBalance.tryReserve ResourcePool.Recovery requested limit balance
        |> requireOk "generated reservation"

    let settled =
        ResourceBalance.settle ResourcePool.Recovery requested requested reserved
        |> requireOk "generated settlement"

    ResourceBalance.total reserved <= maximum
    && ResourceBalance.total settled <= maximum
    && ResourceBalance.totalReserved settled = 0L

let tests =
    testList
        "Galatea.Core.LimitTests"
        [ testList
              "unit"
              [ testCase
                    "ordinary work preserves protected capacity and recovery can use it"
                    ``ordinary work preserves protected capacity and recovery can use it``
                testCase
                    "settlement consumes only observed work and releases the remainder"
                    ``settlement consumes only observed work and releases the remainder``
                testPropertyWithConfig
                    { FsCheckConfig.defaultConfig with
                        maxTest = 256 }
                    "successful reserve and settlement preserve finite balance"
                    ``successful reserve and settlement preserve finite balance`` ] ]
