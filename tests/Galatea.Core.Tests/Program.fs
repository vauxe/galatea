module Galatea.Core.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    // Sequenced: run this suite serially within the process (cross-project parallelism is the three runners). The Core
    // tests are pure, so this is conservative rather than required; the wall-clock-sensitive timing tests live in the
    // Runtime suite, not here.
    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs
            expectoDefaults
            argv
            (testList "Galatea.Core" [ Galatea.Core.UnitTests.tests; Galatea.Core.PropertyTests.tests ])
