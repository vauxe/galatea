module Galatea.Build.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    match TestInfrastructureTests.tryRun argv with
    | Some code -> code
    | None ->
        runTests
            argv
            (testList
                "Galatea.Build"
                [
                    AvatarGlyphsTests.tests
                    TestInfrastructureTests.tests
                    SourceConventionTests.tests
                    DocChecksTests.tests
                    LocalInstallTests.tests
                ])
