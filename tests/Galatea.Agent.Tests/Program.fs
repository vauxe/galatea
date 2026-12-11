module Galatea.Agent.TestMain

open Expecto
open Galatea.TestSupport

let private suite () =
    testList
        "Galatea.Agent"
        [
            StoreGoldenTests.tests
            ContextTests.tests
            JsonSchemaTests.tests
            PermissionsTests.tests
            StoreTests.tests
            StoreMigrationTests.tests
            TransitionTests.tests
            HostTests.tests
        ]

[<EntryPoint>]
let main argv =
    if System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault then
        failwith "Agent tests require System.Text.Json reflection to be disabled."

    match argv with
    | [| "--write-hot-wal"; directory |] -> StoreTests.runHotWalWriter directory
    | [| "--crash-host"; directory |] -> HostTests.runCrashHost directory
    | _ -> runTests argv (suite ())
