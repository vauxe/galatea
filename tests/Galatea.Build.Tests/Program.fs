module Galatea.Build.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    usePhysicalTempRoot ()

    match validateKnownTestFilter argv with
    | Some code -> code
    | None -> runTestsWithCLIArgs expectoDefaults argv (testList "Galatea.Build" [ AvatarGlyphsTests.tests ])
