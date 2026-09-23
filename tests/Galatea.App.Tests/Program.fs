module Galatea.App.TestMain

open Expecto
open Galatea.TestSupport

[<EntryPoint>]
let main argv =
    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs
            expectoDefaults
            argv
            (testList
                "Galatea.App"
                [ StatusTests.tests
                  AttachmentTests.tests
                  TuiTests.tests
                  HostProcessTests.tests
                  TerminalPtyTests.tests
                  ClientTransportTests.tests
                  HttpInputTests.tests
                  BindingTests.tests
                  ReviewTests.tests
                  CheckTests.tests
                  CommandCheckTests.tests
                  WorkspaceCopyTests.tests
                  DelegateTests.tests
                  TimerTests.tests
                  MaintenanceTests.tests
                  AgentContextTests.tests
                  NativeTests.tests
                  LocalFileToolTests.tests
                  ProviderTests.tests
                  CodexTransportTests.tests
                  FileAdapterTests.tests
                  McpTests.tests
                  DockerSandboxTests.tests
                  ShellTests.tests
                  SkillsTests.tests
                  AgentPluginsTests.tests
                  ToolDiscoveryTests.tests
                  McpHttpTests.tests ])
