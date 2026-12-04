module Galatea.App.TestMain

open Expecto
open Galatea.TestSupport

let private run argv =
    runTests
        argv
        (testList
            "Galatea.App"
            [
                RequestDigestGoldenTests.tests
                JsonCodecTests.tests
                MediaGoldenTests.tests
                ClientSetupWizardTests.tests
                ClientPanelLayoutTests.tests
                PanelArchitectureTests.tests
                ClientConfigNavigationTests.tests
                ClientConfigEditorTests.tests
                AvatarDirectorTests.tests
                CompanionPackTests.tests
                PmxActingTests.tests
                CompanionRenderingTests.tests
                ClientAvatarStateTests.tests
                ClientAvatarRenderingTests.tests
                ClientAvatarControlsTests.tests
                ClientAvatarJourneyTests.tests
                RequestValidationTests.tests
                QuestionInteractionTests.tests
                ClientGroupTests.tests
                GlyphAtlasTests.tests
                AvatarTests.tests
                AvatarWorkerTests.tests
                SessionListPanelTests.tests
                ClientSettingsTests.tests
                ClientDetailTests.tests
                ClientPathPickerTests.tests
                ClientPreferencesTests.tests
                ClientThemeTests.tests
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
                ClientLifecycleFeedbackTests.tests
                ClientBottomPaneTests.tests
                ClientControlPanelTests.tests
                ClientBrowserStateTests.tests
                ClientTransitionTests.tests
                ClientGitTests.tests
                TuiTests.tests
                HostProcessTests.tests
                BackendDiscoveryTests.tests
                SocketClientConnectionTests.tests
                TerminalPtyTests.tests
                ClientTransportTests.tests
                AgentBackendTests.tests
                CollaborationTests.tests
                RequestDecodingTests.tests
                ReplyDecodingTests.tests
                ReflectionGateTests.tests
                ProtocolSchemaTests.tests
                InProcessTransportTests.tests
                SocketInputTests.tests
                MaintenanceTests.tests
                BoundedIOTests.tests
                HttpBodyTests.tests
                HostConfigurationTests.tests
                HookRunnerTests.tests
                AgentDirectoryTests.tests
                ProjectConfigurationTests.tests
                ChatGptAuthTests.tests
                ProviderAdapterTests.tests
                ImagePreparationTests.tests
                ToolAdapterTests.tests
                McpHttpTests.tests
                ClientRenderingTests.tests
            ])

let private runAsyncProbes argv =
    // The process entry point owns this synchronous bridge; test bodies await their work.
    match AvatarWorkerTests.tryRun argv |> Async.AwaitTask |> Async.RunSynchronously with
    | Some code -> code
    | None ->
        match
            TerminalPtyTests.tryRunSpatialChild argv
            |> Async.AwaitTask
            |> Async.RunSynchronously
        with
        | Some code -> code
        | None -> run argv

[<EntryPoint>]
let main argv =
    if System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault then
        failwith "JSON reflection must be disabled."

    match argv with
    | [| "--json-readers-probe" |] ->
        JsonCodecTests.reflectionDisabledProbe ()
        0
    | _ ->
        TerminalPtyTests.tryRunPtyExec argv
        |> Option.orElseWith (fun () -> ToolAdapterTests.tryRunSandboxProbe argv)
        |> Option.defaultWith (fun () -> runAsyncProbes argv)
