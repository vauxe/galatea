module Galatea.App.TestMain

open Expecto

[<EntryPoint>]
let main argv =
    // Sequenced: the suite shares process-global state (the Sessions registry + emitter, the spawn emitter) and one
    // test measures wall-clock, so it runs serially within the process. Cross-project parallelism is the three runners.
    runTestsWithCLIArgs
        [ Sequenced ]
        argv
        (testList "Galatea.App" [ Galatea.App.TestSuites.tests; Galatea.App.PropertyTests.tests; Galatea.App.RuntimeEndToEndTests.tests ])
