module Galatea.App.ClientQuickSetupTests

open System
open System.Collections.Generic
open System.IO
open System.Text.Json.Nodes
open Expecto
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

open Galatea.App.ClientQuickSetupTestFixture

let rec private nextSettingsRequest (peer: Galatea.App.ClientConnectionFixture) token =
    task {
        let! request = peer.ReadRequest token

        match request with
        | Request.Settings(id, settings) -> return id, settings
        | Request.ReadHistory(id, _) ->
            use json = System.Text.Json.JsonDocument.Parse "{\"entries\":[]}"
            do! peer.Notify(HistoryResponseFixtures.notification (id, json.RootElement), token)
            return! nextSettingsRequest peer token
        | Request.Sessions(id, _) ->
            do! peer.Notify(Notification.Sessions(id, { entries = []; cursor = None }), token)
            return! nextSettingsRequest peer token
        | other -> return failtestf "Unexpected first-launch request: %A" other
    }


let private firstLaunchJourney () =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-m2-journey-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory root |> ignore
        File.WriteAllText(Path.Combine(root, "config.json"), "{}")

        use lifetime =
            new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds 20.)

        use peer = new Galatea.App.ClientConnectionFixture()
        let service = ClientSettings.State(root, Config.load root |> ok)

        let presentation =
            Galatea.App.TerminalInteractionTests.TestPresentation(width = 80, height = 24)

        let running =
            TerminalClient.runWith
                presentation.Device
                presentation.Attach
                (fun _ -> Ok())
                root
                "main"
                peer.Connection
                lifetime.Token

        let shown value =
            presentation.WaitFor(value, lifetime.Token)

        let replyGet () =
            task {
                let! id, request = nextSettingsRequest peer lifetime.Token

                let snapshot =
                    match request with
                    | SettingsRequest.Get workdir -> service.Get workdir |> ok
                    | other -> failtestf "Expected read: %A" other

                do! peer.Notify(Notification.Settings(id, snapshot), lifetime.Token)
            }

        do!
            Galatea.TestSupport.withAsyncCleanup

                (fun () ->
                    task {
                        do! shown "Loading model settings"
                        do! presentation.TabToMetric("conversation", lifetime.Token)
                        do! replyGet ()
                        do! shown "No model configured. …standing by."
                        do! shown "◇ Galatea"
                        do! shown "! No model configured · Enter or /setup"
                        do! presentation.WaitForFocusedMetric(ComposerControl.Editor.key, lifetime.Token)
                        presentation.Push "\r"
                        do! replyGet ()
                        do! shown "◇ Quick setup"
                        presentation.Push "\u001b"
                        do! presentation.WaitForAbsent("◇ Quick setup", lifetime.Token)
                        do! presentation.WaitForFocusedRegion(FocusRegion.Composer.key, lifetime.Token)
                        presentation.Push "/context\r"
                        do! shown "Send a message to inspect context usage."

                        let! contextScope = presentation.WaitForPanelScope(lifetime.Token)
                        do! presentation.WaitForFocusedMetric(contextScope.key "scroll", lifetime.Token)

                        presentation.Push "\u001b[B\u001b[6~\u001b"
                        do! presentation.WaitForAbsent("Send a message to inspect context usage.", lifetime.Token)
                        do! presentation.WaitForFocusedRegion(FocusRegion.Composer.key, lifetime.Token)
                        presentation.Push "\r"
                        do! replyGet ()
                        do! shown "◇ Quick setup"

                        let kindKey = PanelKeys.button PanelKind.QuickSetup ("detail:choice:provider:kind")

                        do! presentation.WaitForFocusedMetric(kindKey, lifetime.Token)

                        let modelKey =
                            PanelKeys.entry PanelKind.QuickSetup (FormField.Default SettingField.Model)

                        let! x, y =
                            presentation.WaitForFrame(
                                "model field with provider kind focused",
                                (fun frame ->
                                    frame.FocusedNode
                                    |> Option.filter (fun node ->
                                        TerminalInteractionTests.matchesMetric kindKey node.MetricName)
                                    |> Option.bind (fun _ -> frame.ClippedBounds modelKey)
                                    |> Option.map (fun bounds -> bounds.X + 5, bounds.Y + 1)),
                                lifetime.Token
                            )

                        presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm\u001b[H" x y x y)
                        do! presentation.WaitForFocusedMetric(modelKey, lifetime.Token)
                        do! presentation.TabToMetric(kindKey, lifetime.Token)
                        presentation.Push "\u001b[C"
                        do! shown "gpt-6.2-astra"

                        do! presentation.TabToMetric(modelKey, lifetime.Token)
                        presentation.Push "\u0001\u000bfixture-model"
                        do! shown "fixture-model"

                        let credentialKey =
                            PanelKeys.entry PanelKind.QuickSetup (FormField.Default SettingField.KeyEnvironment)

                        do! presentation.TabToMetric(credentialKey, lifetime.Token)
                        presentation.Push "\u0001\u000bGALATEA_M2_JOURNEY_KEY"
                        do! shown "Checked on save"
                        presentation.Push "\r"
                        let! id, request = nextSettingsRequest peer lifetime.Token

                        let saved =
                            match request with
                            | SettingsRequest.Update(version, sections) ->
                                Expect.equal
                                    (List.map ConfigurationSection.key sections)
                                    [ "providers"; "model" ]
                                    "one atomic write on the real host settings service"

                                service.Update(version, sections) |> ok
                            | other -> failtestf "Expected atomic setup save: %A" other

                        do! peer.Notify(Notification.Settings(id, saved), lifetime.Token)
                        do! presentation.WaitForAbsent("◇ Quick setup", lifetime.Token)
                        do! shown "fixture-model"
                        do! shown "GALATEA_M2_JOURNEY_KEY not set"
                        do! presentation.WaitForFocusedRegion(FocusRegion.Composer.key, lifetime.Token)

                        Expect.equal
                            (service.Get None |> ok).saved.Value.model
                            "fixture-model"
                            "persisted chosen model"
                    })

                (fun () ->
                    task {
                        lifetime.Cancel()
                        do! running
                        Directory.Delete(root, true)
                    })

    }


let tests =
    testList
        "quick setup"
        [ testList
              "unit"
              [ testCase "loading, offline and configured bindings never show the setup callout"
                <| fun () ->
                    let empty = initial ()
                    Expect.isTrue (ClientState.modelUnconfigured empty) "confirmed empty config"
                    let screen state = frame 80 24 ignore state |> fst
                    Expect.stringContains (screen empty) "No model configured. …standing by." "honest callout"

                    let loading =
                        { empty with
                            conversationDefaults = None }

                    Expect.isFalse (ClientState.modelUnconfigured loading) "unknown is not unconfigured"
                    Expect.stringContains (screen loading) "Loading model settings" "loading canvas"
                    Expect.isFalse ((screen loading).Contains "No model configured") "no premature callout"
                    let offline = { empty with connected = false }
                    Expect.isFalse (ClientState.modelUnconfigured offline) "offline is unknown"

                    let saved =
                        { empty with
                            conversationDefaults = Some SettingsFixtures.defaults }

                    Expect.isFalse (ClientState.modelUnconfigured saved) "saved binding counts"

                    let project =
                        { SettingsFixtures.unconfigured with
                            project =
                                Some
                                    { workdir = "/project"
                                      provider = "p"
                                      model = "m"
                                      reasoning_effort = None } }

                    Expect.isFalse
                        (ClientState.modelUnconfigured
                            { empty with
                                conversationDefaults = Some project })
                        "workspace binding counts"

                    let bound =
                        ClientConversations.change
                            empty.selected
                            (fun view ->
                                (view
                                 |> ConversationState.modelChoice (BindingChoice.Explicit "model")
                                 |> ConversationState.providerChoice (BindingChoice.Explicit "provider")))
                            empty

                    Expect.isFalse (ClientState.modelUnconfigured bound) "explicit binding counts"

                    let modelOnly =
                        ClientConversations.change
                            empty.selected
                            (fun view -> (view |> ConversationState.modelChoice (BindingChoice.Explicit "model")))
                            empty

                    Expect.isTrue
                        (ClientState.modelUnconfigured modelOnly)
                        "a model ID without a provider is not a binding"
                testCase "the unconfigured landing returns blank clicks to the composer and skips Tab until editing"
                <| fun () ->
                    let empty = initial ()
                    let actions = ResizeArray<ClientAction>()

                    let landing state =
                        frame 80 24 actions.Add state |> snd |> find "conversation"

                    let canvas = landing empty
                    Expect.isFalse (UiLayout.isFocusable canvas.Element) "empty Enter stays with the composer"

                    (configured canvas).Click.Value
                        { Column = canvas.Bounds.X
                          Row = canvas.Bounds.Y
                          LocalColumn = 0
                          LocalRow = 0
                          Bounds = canvas.Bounds
                          Button = MouseButton.Left
                          Modifiers = Modifiers.None
                          ClickCount = 1 }

                    Expect.equal (List.ofSeq actions) [ ClientAction.FocusRegion FocusRegion.Composer ] "blank click"

                    for state in [ text "draft" empty; apply (ClientAction.SetShellMode true) empty ] do
                        Expect.isTrue (UiLayout.isFocusable (landing state).Element) "Tab can reach the landing"
                testCase "empty Enter opens setup only for a connected empty private draft"
                <| fun () ->
                    let empty = initial ()
                    let opened, effects = act ClientAction.ComposerEnter empty
                    Expect.equal opened.panel.Value.name PanelKind.QuickSetup "setup entry"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Settings(_, SettingsRequest.Get _)) -> true
                             | _ -> false))
                        "loads host readiness"

                    let imageOnly =
                        ClientConversations.change
                            empty.selected
                            (fun view ->
                                { view with
                                    attachments =
                                        [ { id = "image"
                                            path = "/tmp/m2-image.png"
                                            label = "image" } ] })
                            empty

                    let channel =
                        { room_id = "room"
                          mode = RoomMode.Mention
                          title = "Room"
                          archived = false
                          created_at = 0L
                          updated_at = 0L
                          latest_seq = 0L
                          members = [] }

                    let channelState =
                        { empty with
                            active = ActiveSurface.Channel "room"
                            channels =
                                Map.ofList
                                    [ "room",
                                      { snapshot = channel
                                        messages = Map.empty
                                        streams = Map.empty
                                        syncedThrough = 0L
                                        historyRequest = None } ] }

                    let imageReading =
                        { empty with
                            interaction =
                                { empty.interaction with
                                    attachmentRead =
                                        Some
                                            { id = "reading"
                                              target = empty.selected
                                              discard = false } } }

                    let variants =
                        [ imageOnly
                          imageReading
                          channelState
                          { empty with connected = false }
                          { empty with
                              conversationDefaults = None }
                          { empty with
                              conversationDefaults = Some SettingsFixtures.defaults }
                          text "hello" empty
                          empty |> apply (ClientAction.SetShellMode true)
                          ClientConversations.change
                              empty.selected
                              (fun view -> (view |> ConversationState.bind ("loading-session")))
                              empty
                          empty |> apply (ClientAction.OpenPanel PanelKind.Status)
                          empty |> apply ClientAction.ToggleOmniPalette ]

                    for state in variants do
                        let next, _ = act ClientAction.ComposerEnter state

                        Expect.isFalse
                            (next.panel |> Option.exists (fun panel -> panel.name = PanelKind.QuickSetup))
                            "guard preserves other surfaces"
                testCase "Quick Setup cycles through all five shared Provider presets and seeds DeepSeek"
                <| fun () ->
                    let presets =
                        [ "Anthropic", "anthropic", "anthropic", Some "ANTHROPIC_API_KEY", None
                          "OpenAI", "openai", "openai", Some "OPENAI_API_KEY", None
                          "DeepSeek",
                          "deepseek",
                          "openai-compat",
                          Some "DEEPSEEK_API_KEY",
                          Some "https://api.deepseek.com/v1"
                          "OpenAI-Compatible", "openai-compat", "openai-compat", None, None
                          "ChatGPT", "chatgpt", "chatgpt", None, None ]

                    let selected (state: ClientSnapshot) =
                        match state.panel.Value.state with
                        | PanelPage.QuickSetup { preset = preset } -> preset
                        | actual -> failtestf "Expected Quick Setup, got %A" actual

                    let opened = openSetup ()

                    let states =
                        [ for index in 0..4 -> opened |> apply (ClientAction.StepSetupDialect index) ]

                    let shown =
                        states
                        |> List.map (fun state ->
                            let preset = selected state in
                            preset.label, preset.name, preset.kind.key, preset.keyEnvironment, preset.baseUrl)

                    Expect.sequenceEqual shown presets "each shared preset has its own form choice"
                    let deepSeek = states[2]
                    let preset = selected deepSeek

                    Expect.equal
                        (QuickSetup.value deepSeek.panel.Value preset SettingField.BaseUrl)
                        "https://api.deepseek.com/v1"
                        "endpoint seed"

                    Expect.equal
                        (QuickSetup.value deepSeek.panel.Value preset SettingField.KeyEnvironment)
                        "DEEPSEEK_API_KEY"
                        "credential seed"

                    let ready =
                        { SettingsFixtures.unconfigured with
                            preset_env_present = [ "DEEPSEEK_API_KEY" ] }

                    let status, present =
                        QuickSetup.credentialStatus deepSeek.panel.Value preset (Some ready)

                    Expect.isTrue present "host preset readiness"
                    Expect.stringContains status "DEEPSEEK_API_KEY is set" "only the env name is needed"

                    Expect.equal
                        (QuickSetup.value deepSeek.panel.Value preset SettingField.Model)
                        "deepseek-flash"
                        "starter model"

                    let _, effects = deepSeek |> act ClientAction.SaveQuickSetup

                    match
                        effects
                        |> List.tryPick (function
                            | ClientEffect.Send(Request.Settings(_,
                                                                 SettingsRequest.Update(_,
                                                                                        ConfigurationSection.Providers(Some providers) :: _))) ->
                                Some providers
                            | _ -> None)
                    with
                    | Some providers ->
                        let provider = providers["deepseek"]
                        Expect.equal provider.kind "openai-compat" "the saved binding retains the shared dialect"
                        Expect.equal provider.base_url preset.baseUrl "preset endpoint is saved"
                        Expect.equal provider.key_env preset.keyEnvironment "preset env reference is saved"
                    | None -> failtest "Expected a DeepSeek settings update."
                testCase "Quick Setup keeps edited names and seeds only untouched dialect fields"
                <| fun () ->
                    let state = openSetup () |> apply (ClientAction.StepSetupDialect 1)

                    Expect.equal
                        (QuickSetup.value state.panel.Value ProviderPresets.openAi SettingField.Provider)
                        "openai"
                        "dialect seeds provider"

                    Expect.equal
                        (QuickSetup.value state.panel.Value ProviderPresets.openAi SettingField.Model)
                        "gpt-6.2-astra"
                        "public starter ID"

                    let edited =
                        state
                        |> edit SettingField.Provider "personal"
                        |> apply (ClientAction.StepSetupDialect 1)

                    Expect.equal
                        (QuickSetup.value edited.panel.Value ProviderPresets.deepSeek SettingField.Provider)
                        "personal"
                        "edited name is retained"

                    Expect.equal
                        (QuickSetup.value edited.panel.Value ProviderPresets.deepSeek SettingField.Model)
                        "deepseek-flash"
                        "DeepSeek seeds its own model"

                    let compatible = edited |> apply (ClientAction.StepSetupDialect 1)

                    Expect.equal
                        (QuickSetup.value compatible.panel.Value ProviderPresets.compatible SettingField.Model)
                        ""
                        "generic compatibility requires a model ID"
                testCase "Quick Setup suggests unused provider names on open and dialect changes"
                <| fun () ->
                    let provider = SettingsFixtures.defaults.config.providers.Value["openai"]

                    let providers =
                        Map.ofList [ "anthropic", provider; "anthropic-2", provider; "openai", provider ]

                    let settings =
                        { SettingsFixtures.unconfigured with
                            config =
                                { SettingsFixtures.unconfigured.config with
                                    providers = Some providers } }

                    let opened = openSetupWith settings (initial ())

                    Expect.equal
                        (QuickSetup.value opened.panel.Value ProviderPresets.anthropic SettingField.Provider)
                        "anthropic-3"
                        "open skips all occupied names"

                    let switched =
                        opened
                        |> edit SettingField.Provider " anthropic-3 "
                        |> apply (ClientAction.StepSetupDialect 1)

                    Expect.equal
                        (QuickSetup.value switched.panel.Value ProviderPresets.openAi SettingField.Provider)
                        "openai-2"
                        "untouched suggestion follows the dialect"
                testCase "Quick Setup refuses an existing provider without changing settings or sending a write"
                <| fun () ->
                    let provider =
                        { SettingsFixtures.defaults.config.providers.Value["openai"] with
                            base_url = Some "https://custom.example/v1"
                            key_env = Some "CUSTOM_KEY"
                            auth_file = Some "/custom/auth.json" }

                    let settings =
                        { SettingsFixtures.unconfigured with
                            config =
                                { SettingsFixtures.unconfigured.config with
                                    providers = Some(Map.ofList [ "anthropic", provider ]) } }

                    let state =
                        openSetupWith settings (initial ()) |> edit SettingField.Provider " anthropic "

                    let refused, effects = act ClientAction.SaveQuickSetup state
                    Expect.isEmpty effects "no overwriting update"
                    Expect.equal refused.pending state.pending "no pending write"
                    Expect.equal refused.conversationDefaults state.conversationDefaults "defaults stay intact"
                    Expect.equal refused.panel.Value.settings (Some settings) "custom provider stays intact"

                    Expect.equal
                        refused.panel.Value.notice
                        (Some "Provider 'anthropic' already exists. Choose another name or edit it in /config.")
                        "actionable form error"
                testCase "Quick Setup reseeds fields after cursor movement without text edits"
                <| fun () ->
                    let actions = ResizeArray<ClientAction>()
                    let state = openSetup ()
                    let _, tree = frame 84 24 actions.Add state

                    for field in [ SettingField.Model; SettingField.Provider; SettingField.KeyEnvironment ] do
                        let key = PanelKeys.entry PanelKind.QuickSetup (FormField.Default field)
                        let bindings = configured (find key tree)

                        bindings.TryFind(KeyChord.tryParse "Ctrl+A" |> Option.get)
                        |> Option.get
                        |> fun action -> action ()

                    let moved = actions |> Seq.fold (fun state action -> apply action state) state

                    Expect.equal
                        (QuickSetup.value moved.panel.Value ProviderPresets.anthropic SettingField.Model)
                        "claude-opus-5-5"
                        "cursor movement keeps text"

                    Expect.isGreaterThan
                        moved.panel.Value.editors[FormField.Default SettingField.Model].Version
                        0L
                        "cursor revision changed"

                    let switched = apply (ClientAction.StepSetupDialect 1) moved

                    for field, expected in
                        [ SettingField.Model, "gpt-6.2-astra"
                          SettingField.Provider, "openai"
                          SettingField.KeyEnvironment, "OPENAI_API_KEY" ] do
                        Expect.equal
                            (QuickSetup.value switched.panel.Value ProviderPresets.openAi field)
                            expected
                            "untouched text reseeds"
                testCase "Quick Setup applies the saved binding over an explicit draft override"
                <| fun () ->
                    let draft =
                        initial ()
                        |> ClientConversations.change "draft" (fun view ->
                            (view
                             |> ConversationState.providerChoice (BindingChoice.Explicit "old-provider")
                             |> ConversationState.modelChoice (BindingChoice.Explicit "old-model")
                             |> ConversationState.effortChoice (BindingChoice.Explicit "high")))

                    let complete, effects =
                        draft |> openSetupWith SettingsFixtures.unconfigured |> saveSetup

                    let view = ClientState.conversation complete
                    Expect.isNone complete.panel "returns to chat"
                    Expect.isEmpty effects "draft binding is local"
                    Expect.equal view.provider (Some "anthropic") "saved provider applies"
                    Expect.equal view.model (Some "claude-opus-5-5") "saved model replaces override"
                    Expect.isNone view.effort "old model effort is cleared"
                testCase "Quick Setup binds an existing Session and surfaces a refused binding"
                <| fun () ->
                    let session = QueryResponseFixtures.snapshot "existing"

                    let state =
                        { initial () with
                            sessions = Map.ofList [ session.session, session ] }
                        |> ClientConversations.change "draft" (fun view ->
                            (view |> ConversationState.bind (session.session)))
                        |> openSetupWith SettingsFixtures.unconfigured

                    let saved, effects = saveSetup state

                    let id, target, binding =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Control(id, ControlRequest.Bind(target, binding))) ->
                                Some(id, target, binding)
                            | _ -> None)

                    Expect.equal target session.session "existing Session is targeted"
                    Expect.equal binding.provider (Some "anthropic") "provider is explicit"
                    Expect.equal binding.model (Some "claude-opus-5-5") "intended model is explicit"
                    Expect.equal binding.reasoning_effort (Some None) "clear incompatible effort"

                    Expect.equal
                        (ClientState.conversation saved).model
                        (ClientState.conversation state).model
                        "waits for host facts"

                    let refused, _ =
                        update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some id
                                      session = Some session.session
                                      code = ProblemCode.InvalidRequest
                                      text = "Session binding refused" }
                            ))
                            saved

                    Expect.isFalse (refused.pending.ContainsKey id) "failed bind retires"
                    Expect.equal refused.notice (Some "Session binding refused") "failure is visible in feedback"

                    Expect.isTrue
                        (refused.feedback.conditions
                         |> Map.exists (fun _ condition ->
                             condition.text = "Session binding refused" && not condition.dismissed))
                        "failure remains available in Alerts"
                testCase "Quick Setup reports host presets and defers custom references until save"
                <| fun () ->
                    let state = openSetup ()

                    let status settings (state: ClientSnapshot) =
                        QuickSetup.credentialStatus state.panel.Value ProviderPresets.anthropic (Some settings)
                        |> fst

                    Expect.stringContains
                        (status SettingsFixtures.unconfigured state)
                        "not found in host"
                        "missing preset"

                    let ready =
                        { SettingsFixtures.unconfigured with
                            preset_env_present = [ "ANTHROPIC_API_KEY" ] }

                    Expect.stringContains (status ready state) "is set in host" "present preset"
                    let custom = edit SettingField.KeyEnvironment "CUSTOM_KEY" state
                    Expect.equal (status ready custom) "Checked on save" "host checks custom refs after update"

                    let chatgpt =
                        QuickSetup.credentialStatus state.panel.Value ProviderPresets.chatGpt (Some ready)
                        |> fst

                    Expect.equal chatgpt "Run galatea auth login" "auth guidance"
                testCase "Quick Setup displays and copies commands that target its default registration"
                <| fun () ->
                    Fixtures.withDirectorySync "setup-auth-command" (fun directory ->
                        let path = AgentDirectory.chatGptAuthPath directory
                        let custom = Path.Combine(directory, "other-account.json")

                        let raw =
                            System.Text.Json.JsonSerializer.Serialize
                                {| providers =
                                    Map.ofList
                                        [ "plan",
                                          {| kind = "chatgpt"
                                             auth_file = custom |} ]
                                   model = {| provider = "plan"; model = "test" |} |}

                        File.WriteAllText(Config.configurationPath directory, raw)
                        let service = ClientSettings.State(directory, Config.parse raw |> ok)

                        let check verb =
                            let settings = service.Get None |> ok

                            let state =
                                openSetupWith settings (initial ())
                                |> apply (ClientAction.StepSetupDialect(ProviderPresets.all.Length - 1))

                            let actions = ResizeArray<ClientAction>()
                            let screen, tree = frame 170 36 actions.Add state
                            let expected = "galatea auth " + verb + " '" + path + "'"

                            let visible =
                                screen.Split([| ' '; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                                |> String.concat " "

                            Expect.stringContains visible expected "explicit default registration shown"

                            let key = PanelKeys.button PanelKind.QuickSetup "copy-auth-command"

                            match (find key tree).Element.Node with
                            | Button spec -> spec.Activate()
                            | _ -> failtest "expected an auth command button"

                            let action = Seq.exactlyOne actions
                            let _, effects = act action state

                            Expect.equal
                                effects
                                [ ClientEffect.Copy(state.active.target, expected) ]
                                "copies the displayed command"

                        check "login"

                        Galatea.App.Providers.ChatGptCredentials.write
                            path
                            { clientId = "fixture"
                              subject = "fixture"
                              email = None
                              tokens =
                                Some
                                    { accessToken = "fixture"
                                      refreshToken = None
                                      idToken = "fixture"
                                      expiresAt = DateTimeOffset.UtcNow.AddHours 1.
                                      scopes = [] } }

                        check "consent")
                testCase "Quick Setup discovers default account models and ignores a superseded reply"
                <| fun () ->
                    let ready =
                        { SettingsFixtures.unconfigured with
                            default_chatgpt =
                                Some
                                    { status = "Ready locally"
                                      next_command = None
                                      can_query = true
                                      email = None } }

                    let opened = openSetupWith ready (initial ())

                    let selectChatGpt =
                        let presets = ProviderPresets.all

                        (List.findIndex ((=) ProviderPresets.chatGpt) presets)
                        - (List.findIndex ((=) ProviderPresets.anthropic) presets)

                    let discovery effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.AvailableModels None)) -> Some id
                            | _ -> None)

                    let state, effects = act (ClientAction.StepSetupDialect selectChatGpt) opened
                    let first = discovery effects
                    let switched = apply (ClientAction.StepSetupDialect -selectChatGpt) state
                    let back, effects = act (ClientAction.StepSetupDialect selectChatGpt) switched
                    let second = discovery effects

                    let reply slug =
                        { provider = None
                          models =
                            [ { slug = slug
                                display_name = "Account model" } ] }

                    let receive notification state =
                        update (ClientEvent.Received notification) state |> fst

                    let stale = receive (Notification.AvailableModels(first, reply "stale")) back

                    Expect.equal
                        stale.panel.Value.availableModels
                        (Some(None, AvailableModelState.Loading second))
                        "old result discarded"

                    let mismatched =
                        receive
                            (Notification.AvailableModels(
                                second,
                                { reply "wrong" with
                                    provider = Some "other" }
                            ))
                            stale

                    Expect.equal
                        mismatched.panel.Value.availableModels
                        stale.panel.Value.availableModels
                        "wrong target ignored"

                    let shown =
                        receive (Notification.AvailableModels(second, reply "account-model")) stale

                    let chosen = apply (ClientAction.SelectSetupModel "account-model") shown

                    Expect.equal
                        (QuickSetup.value chosen.panel.Value ProviderPresets.chatGpt SettingField.Model)
                        "account-model"
                        "selection fills model ID"

                    let refreshing, effects = act ClientAction.RefreshAvailableModels chosen
                    let refresh = discovery effects

                    let failed =
                        receive
                            (Notification.Problem
                                { id = Some refresh
                                  session = None
                                  code = ProblemCode.Refused
                                  text = "unavailable" })
                            refreshing

                    let manual =
                        apply
                            (ClientAction.UpdatePanel(
                                PanelAction.SetFieldText(FormField.Default SettingField.Model, "manual")
                            ))
                            failed

                    Expect.equal
                        (QuickSetup.value manual.panel.Value ProviderPresets.chatGpt SettingField.Model)
                        "manual"
                        "manual model ID still editable"

                    let closed = apply ClientAction.ClosePanel refreshing
                    let late = receive (Notification.AvailableModels(refresh, reply "late")) closed
                    Expect.isFalse (late.pending.ContainsKey refresh) "closed panel drops its request"

                testCase "Quick Setup submits one atomic versioned update and uses readiness in the save reply"
                <| fun () ->
                    let state = openSetup () |> edit SettingField.KeyEnvironment "CUSTOM_KEY"
                    let pending, effects = act ClientAction.SaveQuickSetup state

                    let id, version, sections =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.Update(version, sections))) ->
                                Some(id, version, sections)
                            | _ -> None)

                    Expect.equal version SettingsFixtures.unconfigured.version "optimistic version"

                    Expect.equal
                        (sections |> List.map ConfigurationSection.key)
                        [ "providers"; "model" ]
                        "single transaction"

                    Expect.equal pending.panel.Value.request (Some id) "save belongs to setup page"
                    let _, duplicate = act ClientAction.SaveQuickSetup pending
                    Expect.isEmpty duplicate "single-flight save"

                    let complete, _ =
                        update (ClientEvent.Received(Notification.Settings(id, savedSetup))) pending

                    Expect.isNone complete.panel "returns to canvas"

                    Expect.stringContains
                        (ClientFeedback.actionTransient complete.feedback |> Option.defaultValue "")
                        "CUSTOM_KEY not set"
                        "exact host result"

                    Expect.equal
                        (ClientState.conversation complete).model
                        (Some "claude-opus-5-5")
                        "draft uses chosen model"
                testCase "Quick Setup settles the original draft after the page closes"
                <| fun () ->
                    let setup = openSetup ()

                    let save =
                        ClientAction.PanelMessage(setup.panel.Value.scope, PanelMsg.QuickSetup QuickSetupMsg.Save)

                    let pending, effects = act save setup

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.Update _)) -> Some id
                            | _ -> None)

                    let closed = pending |> apply ClientAction.Escape
                    Expect.isNone closed.panel "Escape closes the setup page"
                    let other = closed |> apply (ClientAction.NewSession "other")

                    let complete, effects =
                        update (ClientEvent.Received(Notification.Settings(id, savedSetup))) other

                    Expect.equal complete.selected "other" "late settlement leaves the user's new draft selected"

                    Expect.equal
                        complete.conversations[setup.selected].model
                        (Some "claude-opus-5-5")
                        "the original draft is bound"

                    Expect.isFalse (complete.pending.ContainsKey id) "the original write retires"
                    Expect.isEmpty effects "draft binding requires no second host request"

                testCase "empty model picker offers Quick Setup and its action opens the Standard Sheet"
                <| fun () ->
                    let state =
                        initial ()
                        |> apply ClientAction.OpenModelSettings
                        |> PanelRouter.update (ClientPanel.acceptSettings SettingsFixtures.unconfigured)

                    let actions = ResizeArray<ClientAction>()
                    let screen, tree = frame 84 24 actions.Add state
                    Expect.stringContains screen "Quick setup…" "entry is visible"
                    Expect.isFalse (screen.Contains "Current provider") "no dead-end provider"
                    Expect.equal (find "compact.dock" tree).Bounds.Height 5 "two items, checkbox, heading and keybar"
                    Expect.isFalse (screen.Contains "Esc Back") "dock keybar owns dismissal hint"
                    let list = find (PanelKeys.list PanelKind.ModelPicker "") tree

                    match list.Element.Node with
                    | ListBox spec -> spec.OnActivate 0
                    | _ -> failtest "expected model list"

                    let opened = actions |> Seq.fold (fun state action -> apply action state) state
                    Expect.equal opened.panel.Value.name PanelKind.QuickSetup "direct flow"

                    Expect.equal
                        (TerminalLayout.panelSurface opened.panel.Value.state)
                        PanelSurface.Sheet
                        "setup is a Standard Sheet" ]
          testSequenced (
              testList
                  "integration"
                  [ (testCaseTask
                        "first launch uses empty Enter and an atomic Quick Setup save through the terminal"
                        firstLaunchJourney)
                    testCase "host readiness reports only presence for configured, starter and custom credentials"
                    <| fun () ->
                        let root =
                            Path.Combine(Path.GetTempPath(), "galatea-m2-" + Guid.NewGuid().ToString("N"))

                        Directory.CreateDirectory root |> ignore

                        let names =
                            [ "ANTHROPIC_API_KEY"
                              "OPENAI_API_KEY"
                              "DEEPSEEK_API_KEY"
                              "GALATEA_M2_CUSTOM"
                              "GALATEA_HOME" ]

                        let previous =
                            names |> List.map (fun name -> name, Environment.GetEnvironmentVariable name)

                        try
                            Environment.SetEnvironmentVariable("GALATEA_HOME", root)
                            let defaultAuth = Path.Combine(root, "chatgpt", "default.json")

                            Directory.CreateDirectory(Path.GetDirectoryName defaultAuth |> nonNull)
                            |> ignore

                            File.WriteAllText(defaultAuth, "{}")
                            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "secret-never-in-snapshot")
                            Environment.SetEnvironmentVariable("OPENAI_API_KEY", null)
                            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", "deepseek-private")
                            Environment.SetEnvironmentVariable("GALATEA_M2_CUSTOM", "private-value")
                            let auth = Path.Combine(root, "auth.json")
                            File.WriteAllText(auth, "{}")

                            let providers =
                                Map.ofList
                                    [ "a",
                                      { kind = "anthropic"
                                        key_env = Some "ANTHROPIC_API_KEY"
                                        auth_file = None
                                        base_url = None }
                                      "custom",
                                      { kind = "openai"
                                        key_env = Some "GALATEA_M2_CUSTOM"
                                        auth_file = None
                                        base_url = None }
                                      "chat",
                                      { kind = "chatgpt"
                                        key_env = None
                                        auth_file = Some auth
                                        base_url = None } ]

                            let config =
                                { SettingsFixtures.unconfigured.config with
                                    providers = Some providers }

                            File.WriteAllText(Path.Combine(root, "config.json"), HostJson.serialize config)
                            let service = ClientSettings.State(root, Config.load root |> ok)
                            let snapshot = service.Get None |> ok
                            Expect.isTrue snapshot.provider_readiness["a"].credential_present "API variable present"

                            Expect.isTrue
                                snapshot.provider_readiness["custom"].credential_present
                                "custom variable checked"

                            Expect.isTrue
                                snapshot.provider_readiness["chat"].credential_present
                                "file existence does not claim valid authentication"

                            Expect.contains snapshot.preset_env_present "ANTHROPIC_API_KEY" "starter presence"
                            Expect.contains snapshot.preset_env_present "DEEPSEEK_API_KEY" "DeepSeek preset presence"
                            Expect.isFalse (List.contains "OPENAI_API_KEY" snapshot.preset_env_present) "absent starter"
                            let encoded = HostJson.serialize snapshot

                            for secret in [ "secret-never-in-snapshot"; "deepseek-private"; "private-value" ] do
                                Expect.isFalse (encoded.Contains secret) "never emits credential values"

                            Expect.contains
                                snapshot.preset_env_present
                                ProviderPresets.chatGptAuthPreset
                                "default auth file presence"

                            File.Delete defaultAuth
                            File.Delete auth
                            Environment.SetEnvironmentVariable("GALATEA_M2_CUSTOM", null)
                            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", null)
                            let refreshed = service.Get None |> ok

                            Expect.isFalse
                                (List.contains "DEEPSEEK_API_KEY" refreshed.preset_env_present)
                                "removed DeepSeek credential"

                            Expect.isFalse
                                (List.contains ProviderPresets.chatGptAuthPreset refreshed.preset_env_present)
                                "removed default registration"

                            Expect.isFalse refreshed.provider_readiness["chat"].credential_present "removed file"

                            Expect.isFalse
                                refreshed.provider_readiness["custom"].credential_present
                                "missing custom credential"
                        finally
                            for name, value in previous do
                                Environment.SetEnvironmentVariable(name, value)

                            Directory.Delete(root, true) ]
          ) ]
