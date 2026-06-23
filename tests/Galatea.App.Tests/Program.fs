module Galatea.App.TestMain

open Expecto

[<EntryPoint>]
let main argv =
    // Sequenced: the suite shares process-global state (the Sessions registry + emitter, the spawn emitter) and one
    // test measures wall-clock, so it runs serially within the process — as it did under xUnit's within-assembly
    // ordering. Cross-project parallelism is the three exes.
    runTestsWithCLIArgs
        [ Sequenced ]
        argv
        (testList "Galatea.App" [ Galatea.App.Tests.tests; Galatea.App.Properties.tests; Galatea.App.E2ETests.tests ])
