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
              GlyphAtlasTests.tests
              AvatarTests.tests
              AvatarWorkerTests.tests
              SessionListPanelTests.tests
              ClientWorkspaceTests.tests
              ClientWorkspaceReadTests.tests
              ClientSettingsTests.tests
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
              ClientLayoutStateTests.tests
              ClientReaderStateTests.tests
              ClientHistoryStateTests.tests
              ClientRequestStateTests.tests
              ClientAdmissionTests.tests
              ClientEffectsTests.tests
              ClientOwnerTests.tests
              ClientHostTests.tests
              CommandCompletionTests.tests
              ClientJourneyTests.tests
              ClientFeedbackTests.tests
              ClientChromeTests.tests
              ClientBottomPaneTests.tests
              ClientControlPanelTests.tests
              ClientBrowserStateTests.tests
              ClientTransitionTests.tests
              ClientGitTests.tests
              TuiTests.tests
              HostProcessTests.tests
              ScriptClientTests.tests
              BackendDiscoveryTests.tests
              HttpClientConnectionTests.tests
              TerminalPtyTests.tests
              ClientTransportTests.tests
              AgentBackendTests.tests
              RequestDecodingTests.tests
              ReplyDecodingTests.tests
              ProtocolSchemaTests.tests
              InProcessTransportTests.tests
              HttpInputTests.tests
              MaintenanceTests.tests
              HostConfigurationTests.tests
              AgentDirectoryTests.tests
              ProjectConfigurationTests.tests
              HostFileTests.tests
              ChatGptAuthTests.tests
              ProviderAdapterTests.tests
              ImagePreparationTests.tests
              OwnedProcessTests.tests
              ToolAdapterTests.tests
              DockerSandboxTests.tests
              AgentPluginsTests.tests
              McpHttpTests.tests
              ClientRenderingTests.tests ])

[<EntryPoint>]
let main argv =
    // The process entry point owns this synchronous bridge; test bodies await their work.
    match AvatarWorkerTests.tryRun argv |> Async.AwaitTask |> Async.RunSynchronously with
    | Some code -> code
    | None -> run argv
