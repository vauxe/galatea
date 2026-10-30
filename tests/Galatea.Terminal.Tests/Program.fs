module Galatea.Terminal.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    runTests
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
