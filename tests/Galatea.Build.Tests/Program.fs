module Galatea.Build.TestMain

open System
open System.IO
open Expecto
open Galatea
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
                    AotTests.tests
                    AvatarGlyphsTests.tests
                    TestInfrastructureTests.tests
                    DocChecksTests.tests
                    LocalInstallTests.tests
                    testList
                        "assembly references/unit"
                        [
                            testCase "Build" (fun () ->
                                let path = Path.Combine(AppContext.BaseDirectory, "Build.dll")
                                Expect.isEmpty (StringComparisonGate.violationsInFile path) path
                                Expect.isEmpty (MonitorLockGate.violationsInFile path) path)
                        ]
                ])
