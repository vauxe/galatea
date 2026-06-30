module Galatea.Runtime.TestMain

open Expecto

[<EntryPoint>]
let main argv =
    // Sequenced: the suite shares process-global state (and one test measures wall-clock), so it runs serially within
    // the process. Cross-project parallelism is the three runners.
    runTestsWithCLIArgs [ Sequenced ] argv (testList "Galatea.Runtime" [ Galatea.Runtime.TestSuites.tests; Galatea.Runtime.PropertyTests.tests ])
