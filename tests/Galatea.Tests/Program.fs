module Galatea.Tests.Program

open Expecto
open Galatea
open Galatea.Core
open Galatea.Engine

let private gates name binary =
    testList
        ("unit.gates." + name)
        [
            test "monitor locks" { Expect.isEmpty (MonitorLockGate.violationsInFile binary) name }
            test "explicit string comparisons" { Expect.isEmpty (StringComparisonGate.violationsInFile binary) name }
            test "private native imports" { Expect.isEmpty (NativeImportGate.violationsInFile binary) name }
        ]

let private suite () =
    testList
        "galatea"
        [
            gates "Core" typeof<Entry>.Assembly.Location
            gates "Engine" typeof<SessionWriter>.Assembly.Location
            gates "Server" typeof<Galatea.Server.Scheduler>.Assembly.Location
            gates "Galatea" typeof<Galatea.Avatar.AvatarOptions>.Assembly.Location
            HistoryTests.history
            HistoryTests.projection
            LoopTests.tests
            ToolTests.tests
            ToolTests.recovery
            ToolTests.session
            ConfigTests.tests
            JournalTests.tests
            WorkspaceTests.tests
            MemoryTests.tests
            CatalogTests.tests
            ProcessTests.tests
            HookTests.tests
            WebTests.tests
            ChatGptAuthTests.tests
            ProviderTests.tests
            SafetyReviewTests.tests
            McpTests.tests
            AgentsTests.tests
            EngineTests.tests
            ServerTests.tests
            SchedulerTests.tests
            testList "terminal" [ Terminal.TerminalDeviceTests.tests; Terminal.TerminalLifecycleTests.tests ]
            TerminalTests.tests
            VrmTests.tests
            CliTests.tests
            TuiTests.tests
        ]

[<EntryPoint>]
let main argv =
    Expect.isFalse System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault "JSON reflection must be disabled"

    match argv with
    | [| "--terminal-device-probe" |] ->
        Terminal.TerminalDeviceTests.runPtyProbe().GetAwaiter().GetResult()
        0
    | _ -> Galatea.TestSupport.runTests argv (suite ())
