module Galatea.Terminal.TestMain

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
            (testList
                "Galatea.Terminal"
                [ CellTests.tests
                  FrameOutputTests.tests
                  InputDecoderTests.tests
                  VirtualTerminalTests.tests
                  TextEditorTests.tests
                  UiLayoutTests.tests
                  TerminalFlowTests.tests
                  UiAppTests.tests
                  CommandProcessTests.tests
                  TerminalOutputCaptureTests.tests ])
