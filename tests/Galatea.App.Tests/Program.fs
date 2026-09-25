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
                [ SessionListPanelTests.tests
                  StatusTests.tests
                  ClientWorkspaceTests.tests
                  ClientSettingsTests.tests
                  ClientPreferencesTests.tests
                  TerminalInputTests.tests
                  TerminalKeysTests.tests
                  ClientUserShellTests.tests
                  TranscriptTests.tests
                  TerminalInteractionTests.tests
                  TerminalLayoutInteractionTests.tests
                  ConversationInteractionTests.tests
                  MultiClientInteractionTests.tests
                  AttachmentTests.tests
                  ClientLayoutStateTests.tests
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
