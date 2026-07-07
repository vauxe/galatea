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
            (testList "Galatea.Core" [ Galatea.Core.UnitTests.tests; Galatea.Core.PropertyTests.tests ])
