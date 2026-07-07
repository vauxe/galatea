module Galatea.Runtime.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    // Sequenced: the suite shares process-global state (and one test measures wall-clock), so it runs serially within
    // the process. Cross-project parallelism is the three runners.
    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs
            expectoDefaults
            argv
            (testList "Galatea.Runtime" [ Galatea.Runtime.TestSuites.tests; Galatea.Runtime.PropertyTests.tests ])
