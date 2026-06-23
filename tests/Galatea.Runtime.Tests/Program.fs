module Galatea.Runtime.TestMain

open Expecto

[<EntryPoint>]
let main argv =
    // Sequenced: the suite shares process-global state (and one test measures wall-clock), so it runs serially within
    // the process — as it did under xUnit's within-assembly ordering. Cross-project parallelism is the three exes.
    runTestsWithCLIArgs [ Sequenced ] argv (testList "Galatea.Runtime" [ Galatea.Runtime.Tests.tests; Galatea.Runtime.Properties.tests ])
