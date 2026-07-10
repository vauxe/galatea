module Galatea.App.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    // Sequenced: the suite shares process-global state (the Sessions registry + emitter, the spawn emitter) and one
    // test measures wall-clock, so it runs serially within the process.
    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs
            expectoDefaults
            argv
            (testList
                "Galatea.App"
                [ TestSuites.tests
                  PropertyTests.tests
                  RuntimeEndToEndTests.tests
                  ProviderEndToEndTests.tests
                  LiveEndToEndTests.tests
                  AgentMcpEndToEndTests.tests ])
