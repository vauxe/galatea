module Galatea.App.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    // Sequenced: some tests share process-global state and one measures wall-clock time, so the suite runs serially.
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
