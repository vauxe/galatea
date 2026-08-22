module Galatea.Core.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    // Sequenced: run this suite serially within the process.
    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs
            expectoDefaults
            argv
            (testList
                "Galatea.Core"
                [ PropertyTests.tests
                  DomainTests.tests
                  ReminderTests.tests
                  StateTests.tests
                  DecisionTests.tests
                  OutcomeTests.tests
                  TransitionTests.tests
                  ContextTests.tests ])
