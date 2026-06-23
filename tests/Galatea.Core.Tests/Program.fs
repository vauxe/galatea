module Galatea.Core.TestMain

open Expecto

[<EntryPoint>]
let main argv =
    // Sequenced: the suite shares process-global state (and one test measures wall-clock), so it runs serially within
    // the process. Cross-project parallelism is the three runners.
    runTestsWithCLIArgs [ Sequenced ] argv (testList "Galatea.Core" [ Galatea.Core.Tests.tests; Galatea.Core.Properties.tests ])
