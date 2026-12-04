module Galatea.Agent.TestMain

open Expecto
open Galatea.TestSupport

let private suite () =
    testList
        "Galatea.Agent"
        [
            StoreGoldenTests.tests
            ContextTests.tests
            PermissionsTests.tests
            StoreTests.tests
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
    | [| "--list-test-kinds" |] ->
        match testKinds (suite ()) with
        | Ok kinds ->
            printfn "%s" (StoreJson.strings kinds)
            0
        | Error detail ->
            eprintfn "%s" detail
            2
    | _ -> runTests argv (suite ())
