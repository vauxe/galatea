module Galatea.Terminal.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    if System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault then
        failwith "JSON reflection must be disabled."

    match argv with
    | [| "--terminal-device-probe" |] ->
        TerminalDeviceTests.runPtyProbe().GetAwaiter().GetResult()
        0
    | _ ->
        runTests
            argv
            (testList
                "Galatea.Terminal"
                [
                    CellTests.tests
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
                    TerminalOutputCaptureTests.tests
                ])
