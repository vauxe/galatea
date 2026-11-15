module Galatea.App.TestMain

open Expecto
open Galatea.TestSupport

let private run argv =
    runTests
        argv
        (testList
            "Galatea.App"
            [ RequestValidationTests.tests
              QuestionInteractionTests.tests
              InteractionContractTests.tests
              GlyphAtlasTests.tests
              AvatarTests.tests
              AvatarWorkerTests.tests
              SessionListPanelTests.tests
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
              ClientOwnerTests.tests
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
              ScriptClientTests.tests
              BackendDiscoveryTests.tests
              HttpClientConnectionTests.tests
              TerminalPtyTests.tests
              ClientTransportTests.tests
              RequestDecodingTests.tests
              ReplyDecodingTests.tests
              InProcessTransportTests.tests
              HttpInputTests.tests
              BindingTests.tests
              DelegateTests.tests
              MaintenanceTests.tests
              AgentContextTests.tests
              HostLifecycleTests.tests
              HostConfigurationTests.tests
              HostInteractionTests.tests
              AgentDirectoryTests.tests
              ProjectConfigurationTests.tests
              HostFileTests.tests
              ProviderTests.tests
              ChatGptAuthTests.tests
              ResponsesConnectionTests.tests
              ContentToolTests.tests
              ViewImageToolTests.tests
              ToolSummaryTests.tests
              ImagePreparationTests.tests
              OwnedProcessTests.tests
              McpTests.tests
              DockerSandboxTests.tests
              ShellTests.tests
              HostExecutionTests.tests
              SkillsTests.tests
              AgentPluginsTests.tests
              McpHttpTests.tests
              TuiRedesignTests.tests ])

[<EntryPoint>]
let main argv =
    // The process entry point owns this synchronous bridge; test bodies await their work.
    match AvatarWorkerTests.tryRun argv |> Async.AwaitTask |> Async.RunSynchronously with
    | Some code -> code
    | None -> run argv
