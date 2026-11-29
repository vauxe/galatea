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
              TerminalDeviceTests.tests
              UiAppTests.tests
              UiMailboxTests.tests
              CommandProcessTests.tests
              TerminalOutputCaptureTests.tests ])
