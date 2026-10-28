module Galatea.App.TestMain

open Expecto
open Galatea.TestSupport

let private run argv =
    usePhysicalTempRoot ()

    match validateKnownTestFilter argv with
    | Some code -> code
    | None ->
        runTestsWithCLIArgs
            expectoDefaults
            argv
            (testList
                "Galatea.App"
                [ GlyphAtlasTests.tests
                  AvatarTests.tests
                  AvatarWorkerTests.tests
                  SessionListPanelTests.tests
                  StatusTests.tests
                  ClientWorkspaceTests.tests
                  ClientWorkspaceReadTests.tests
                  ClientSettingsTests.tests
                  ClientCapabilitiesTests.tests
                  ClientPreferencesTests.tests
                  TerminalInputTests.tests
                  TerminalKeysTests.tests
                  ClientUserShellTests.tests
                  TranscriptTests.tests
                  ToolPresentationTests.tests
                  TerminalInteractionTests.tests
                  TerminalLayoutInteractionTests.tests
                  ConversationInteractionTests.tests
                  ClientItemActionTests.tests
                  MultiClientInteractionTests.tests
                  AttachmentTests.tests
                  ClientLayoutStateTests.tests
                  ClientReaderStateTests.tests
                  ClientHistoryStateTests.tests
                  ClientRequestStateTests.tests
                  ClientAdmissionTests.tests
                  ClientEffectsTests.tests
                  ClientHostTests.tests
                  CommandCompletionTests.tests
                  ClientUxCompletionTests.tests
                  ClientFeedbackTests.tests
                  ClientChromeTests.tests
                  ClientBottomPaneTests.tests
                  ClientControlPanelTests.tests
                  ClientBrowserStateTests.tests
                  ClientArchitectureStateTests.tests
                  ClientGitTests.tests
                  TuiTests.tests
                  HostProcessTests.tests
                  LocalClientTests.tests
                  BackendDiscoveryTests.tests
                  ConnectionTests.tests
                  TerminalPtyTests.tests
                  ClientTransportTests.tests
                  InProcessTransportTests.tests
                  HttpInputTests.tests
                  BindingTests.tests
                  ReviewTests.tests
                  CheckTests.tests
                  CommandCheckTests.tests
                  DelegateTests.tests
                  MaintenanceTests.tests
                  AgentContextTests.tests
                  NativeTests.tests
                  AgentDirectoryTests.tests
                  ProjectConfigurationTests.tests
                  LocalFileToolTests.tests
                  ProviderTests.tests
                  CodexTransportTests.tests
                  ResponsesConnectionTests.tests
                  FileAdapterTests.tests
                  OwnedProcessTests.tests
                  McpTests.tests
                  DockerSandboxTests.tests
                  ShellTests.tests
                  SkillsTests.tests
                  AgentPluginsTests.tests
                  ToolDiscoveryTests.tests
                  McpHttpTests.tests ])

[<EntryPoint>]
let main argv =
    match AvatarWorkerTests.tryRun argv with
    | Some code -> code
    | None -> run argv
