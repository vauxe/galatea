module Galatea.Agent.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    match argv with
    | [| "--write-hot-wal"; directory |] -> StoreTests.runHotWalWriter directory
    | [| "--crash-host"; directory |] -> HostTests.runCrashHost directory
    | _ ->
        runTests
            argv
            (testList
                "Galatea.Agent"
                [
                    StoreGoldenTests.tests
                    ContextTests.tests
                    PermissionsTests.tests
                    StoreTests.tests
                    TransitionTests.tests
                    HostTests.tests
                ])
