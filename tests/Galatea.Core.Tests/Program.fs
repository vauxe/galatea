module Galatea.Core.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    usePhysicalTempRoot ()

    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs
            expectoDefaults
            argv
            (testList "Galatea.Core" [ DomainTests.tests; NativeTests.tests; GoalTests.tests; PropertyTests.tests ])
