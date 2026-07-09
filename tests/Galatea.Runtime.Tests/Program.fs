module Galatea.Runtime.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    // Sequenced: the suite shares process-global state and one test measures wall-clock.
    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs expectoDefaults argv (testList "Galatea.Runtime" [ TestSuites.tests; PropertyTests.tests ])
