module Galatea.App.ClientControlPanelTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.ClientPresentationFixture
open Galatea.App.TerminalInteractionTests

let private session id parent =
    { session = id
      selector = id
      title = Some "Report"
      preview = ""
      parent = parent
      state = SessionRunState.Idle
      stepping = false
      binding =
        { provider = None
          model = "fixture"
          reasoning_effort = None
          workdir = "/report"
          tools = [ "file.read" ]
          permission_mode = SessionPermissionMode.Ask }
      question = None
      root = "root"
      profile = None
      workspace_write = None
      head = None
      budget_limit = Some 1000L
      instance = "fixture"
      tokens_charged = 600L
      context =
        { estimated_tokens = Some 123L
          window_tokens = 4096L } }

let private initial panelName =
    let created = ClientState.create "/report" "draft"
    let selected = session "root" None

    { created with
        connected = true
        sessions = Map.ofList [ selected.session, selected ]
        conversations =
            created.conversations.Add(
                "draft",
                { created.conversations["draft"] with
                    session = Some selected.session
                    workdir = selected.binding.workdir }
            )
        panel = Some(ClientPanel.create created.selected ((PanelState.tryCreate panelName |> Option.get))) }

let private postAndWaitForFrame (app: UiApp) (token: CancellationToken) update =
    let committed =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    app.Post(fun () ->
        update ()
        // A frame already in flight can complete before the updated view is drawn.
        app.BeforeFrame <-
            fun () ->
                app.BeforeFrame <- ignore

                app.FrameCompleted <-
                    fun _ ->
                        app.FrameCompleted <- ignore
                        committed.SetResult())

    committed.Task.WaitAsync token

let private inspectSized columns lines state verify =
    task {
        let mutable published = state, []
        let snapshot () = Volatile.Read(&published)

        let act action =
            let current, effects = snapshot ()
            let next, emitted = ClientTransition.update (ClientEvent.Act action) current
            Volatile.Write(&published, (next, effects @ emitted))

        let panels =
            { dispatch = act
              palette = TerminalTheme.createForBackground None }

        let presentation = TestPresentation(columns, lines)
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

        let app, running =
            startView
                presentation
                (fun () -> ClientPresentationFixture.renderPanels panels (fst (snapshot ())) columns lines)
                cancellation.Token

        let update = postAndWaitForFrame app cancellation.Token

        let replace next =
            update (fun () -> Volatile.Write(&published, (next, snd (snapshot ()))))

        let actOnLoop action = update (fun () -> act action)

        do!
            withAsyncCleanup (fun () -> verify presentation cancellation.Token actOnLoop replace snapshot) (fun () ->
                stopView app running)
    }

let private inspect state verify =
    task { return! inspectSized 110 32 state verify }

let private shown (presentation: TestPresentation) (token: CancellationToken) value =
    task { return! presentation.WaitFor(value, token) }

let private absent (presentation: TestPresentation) (token: CancellationToken) value =
    task { return! presentation.WaitForAbsent(value, token) }

let private click (presentation: TestPresentation) token key =
    task {
        do! postAndWaitForFrame presentation.App.Value token ignore
        let! bounds = presentation.WaitForBounds(key, token)
        let x, y = bounds.X + 1, bounds.Y + 1
        return presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
    }

let private focusEditor (presentation: TestPresentation) token key =
    task {
        do! click presentation token key
        return! presentation.WaitForFocusedMetric(key, token)
    }

let tests =
    testList
        "client control panels"
        [ testList
              "unit"
              [ testCase "avatar command roots show the overlay toggle and search opens Config on Display"
                <| fun () ->
                    let state = ClientState.create (Path.GetTempPath()) "main"

                    let options =
                        Path.Combine(Path.GetTempPath(), "avatar.pmx")
                        |> AvatarSettingFields.defaultsForModel

                    let avatar = AvatarInteraction.create options

                    let state =
                        { state with
                            preferences =
                                { ClientPreferences.defaults with
                                    avatar = Some options }
                            interaction =
                                { state.interaction with
                                    avatar = Some avatar } }

                    let omni query snapshot =
                        CommandSuggestions.omni
                            { OmniPaletteState.create () with
                                editor = TextEditor query }
                            snapshot
                        |> CommandCompletion.matches

                    let names choices =
                        choices
                        |> List.map (fun (choice: CommandSuggestion<ClientAction>) -> choice.name)

                    let slashed, _ =
                        ClientTransition.update (ClientEvent.Act(ClientAction.InsertComposerText "/")) state

                    let slash =
                        CommandSuggestions.slash slashed |> Option.get |> CommandCompletion.matches

                    Expect.isFalse
                        (slash |> List.exists (fun choice -> choice.name = "Hide UI"))
                        "slash excludes quick actions"

                    for root in [ omni "" state ] do
                        let overlay = root |> List.find (fun choice -> choice.name = "Hide UI")

                        Expect.stringContains overlay.description "Alt+V" "omni advertises the overlay shortcut"

                        Expect.equal
                            overlay.action
                            (ClientAction.Avatar AvatarAction.ToggleUiOverlay)
                            "the menu routes the same action as the shortcut"

                        Expect.isFalse (List.contains "Render mode" (names root)) "the root omits blind cycling"
                        Expect.isFalse (List.contains "Avatar: Display" (names root)) "Display lives in search"

                    let hidden, _ =
                        ClientTransition.update
                            (ClientEvent.Act(ClientAction.Avatar AvatarAction.ToggleUiOverlay))
                            state

                    Expect.contains (names (omni "" hidden)) "Show UI" "hidden avatar offers Show UI"

                    let matchDisplay = omni "Avatar: Display" state |> List.head
                    Expect.equal matchDisplay.name "Avatar: Display" "Display is discoverable in search"
                    let config, _ = ClientTransition.update (ClientEvent.Act matchDisplay.action) state

                    let key =
                        { panel = PanelKind.Settings
                          slot = PanelListSlot.SettingsFields }

                    Expect.equal config.focusOrigin.key (Some key.terminalKey) "Config opens on its settings list"

                    Expect.equal
                        (config.panel.Value.listSelections.TryFind key)
                        (Some((PanelField.Avatar AvatarSettingField.Display).key))
                        "Display is selected"

                testCaseTask "child Token budget opens root Config without a child mutation"
                <| fun () ->
                    task {
                        let state = initial PanelKind.Settings
                        let child = session "child" (Some "root")

                        let state =
                            { state with
                                sessions = state.sessions.Add(child.session, child)
                                conversations =
                                    state.conversations.Add(
                                        "draft",
                                        { state.conversations["draft"] with
                                            session = Some child.session }
                                    ) }

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    do! shown presentation token "Token budget"
                                    do! shown presentation token "1000"
                                    let key = PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields
                                    do! presentation.TabToMetric(key, token)
                                    presentation.Push "\u001b[B\u001b[B\u001b[B\u001b[B\r"

                                    let! arrived =
                                        TestWait.Until((fun () -> (fst (snapshot ())).selected = "root"), 2000)

                                    Expect.isTrue arrived "activating the budget row visits its root"
                                    let current, effects = snapshot ()
                                    Expect.equal current.panel.Value.name PanelKind.Settings "root Config opens"

                                    Expect.isFalse
                                        (effects
                                         |> List.exists (function
                                             | ClientEffect.Send(Request.Control(_, ControlRequest.Budget _)) -> true
                                             | _ -> false))
                                        "visiting the root sends no budget mutation"
                                })
                    }

                testCaseTask "Tools shows the Session selection"
                <| fun () ->
                    task {
                        let entry: CapabilityEntry =
                            { name = "file.read"
                              description = "Read a file"
                              source = "built-in"
                              selected = true }

                        let state = initial PanelKind.Tools

                        let state =
                            ClientConversations.change
                                "draft"
                                (fun view ->
                                    { view with
                                        capabilities =
                                            Some
                                                { query = ""
                                                  entries = [ entry ]
                                                  cursor = None
                                                  sessionId = "root"
                                                  status = CapabilityStatus.Ready
                                                  notice = None } })
                                state

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Allowed tools"
                                            do! shown presentation token "file.read"

                                            do! shown presentation token "[✓] file.read"

                                            return! shown presentation token "Read a file"
                                        }
                                })

                    }

                testCaseTask "a pending panel response does not move the controls below the title"
                <| fun () ->
                    task {
                        let settled = initial PanelKind.Settings

                        let pending =
                            ClientPanels.update
                                (fun panel ->
                                    { panel with
                                        request = Some "settings-get" })
                                settled

                        do!
                            inspect pending (fun presentation token _ replace _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Loading"

                                            let tabRow () =
                                                presentation.Bounds "settings:button:tab:settings" |> Option.map _.Y

                                            let! loadingBounds =
                                                presentation.WaitForBounds("settings:button:tab:settings", token)

                                            let loadingY = Some loadingBounds.Y
                                            do! replace settled
                                            do! absent presentation token "Loading"

                                            return
                                                Expect.equal
                                                    (tabRow ())
                                                    loadingY
                                                    "the response leaves each control in place"
                                        }
                                })

                    }
                testCaseTask "Config focuses and filters post-creation read-only rows"
                <| fun () ->
                    let state = initial PanelKind.Settings

                    inspect state (fun presentation token act _ snapshot ->
                        task {
                            for label, description in
                                [ "Profile", "Profile used to create this chat."
                                  "Raw prompt", "Raw prompt behavior is fixed at creation."
                                  "Instructions", "Session instructions are fixed at creation." ] do
                                do!
                                    act (
                                        ClientAction.UpdatePanel(
                                            PanelOwner.Active,
                                            PanelAction.SetFieldText(PanelField.SettingsFilter, description)
                                        )
                                    )

                                do! shown presentation token label
                                do! shown presentation token description
                                do! shown presentation token "Read only"

                                let key =
                                    ({ panel = PanelKind.Settings
                                       slot = PanelListSlot.SettingsFields }
                                    : PanelListKey)
                                        .terminalKey

                                do! presentation.TabToMetric(key, token)
                                presentation.Push "\r"
                                let current, effects = snapshot ()

                                Expect.isNone
                                    current.panel.Value.settingField
                                    "Enter leaves the immutable setting closed"

                                Expect.isEmpty effects "read-only rows perform no write"
                        })

                testCaseTask "Draft instructions accept standard Enter and Tab to save"
                <| fun () ->
                    let state =
                        ClientState.create "/work" "draft"
                        |> ClientPanels.openPanel ((PanelState.tryCreate PanelKind.Settings |> Option.get))

                    inspect state (fun presentation token act _ snapshot ->
                        task {
                            do! act (ClientAction.Detail(DetailAction.Open SettingsDetail.Instructions))

                            let entry =
                                PanelControlKey.entry
                                    PanelKind.SettingsDetail
                                    (PanelField.Detail DetailFieldId.Instructions)

                            let save = PanelControlKey.button PanelKind.SettingsDetail PanelButton.Save

                            do! presentation.TabToMetric(entry, token)
                            presentation.Push("first\rsecond")

                            let! edited =
                                TestWait.Until(
                                    (fun () ->
                                        ClientState.pageText
                                            (PanelField.Detail DetailFieldId.Instructions)
                                            ""
                                            (fst (snapshot ())) = "first\nsecond"),
                                    2000
                                )

                            Expect.isTrue edited "plain Enter inserts a newline"
                            presentation.Push "\t"
                            do! presentation.WaitForFocusedMetric(save, token)
                            presentation.Push "\r"

                            let! saved =
                                TestWait.Until(
                                    (fun () ->
                                        (ClientState.conversation (fst (snapshot ()))).setup.instructions = Some
                                            "first\nsecond"),
                                    2000
                                )

                            Expect.isTrue saved "Enter on Save applies both lines"
                            Expect.equal (fst (snapshot ())).panel.Value.name PanelKind.Settings "returns to Config"
                            do! act (ClientAction.Detail(DetailAction.Open SettingsDetail.Instructions))
                            do! presentation.TabToMetric(entry, token)
                            presentation.Push " discarded\u001b"

                            let! cancelled =
                                TestWait.Until(
                                    (fun () -> (fst (snapshot ())).panel.Value.name = PanelKind.Settings),
                                    2000
                                )

                            Expect.isTrue cancelled "Escape cancels the editor"

                            Expect.equal
                                (ClientState.conversation (fst (snapshot ()))).setup.instructions
                                (Some "first\nsecond")
                                "cancellation preserves the saved text"
                        })

                testCaseTask "detail choices render a safe default for missing or unexpected editor values"
                <| fun () ->
                    let start =
                        initial PanelKind.Settings
                        |> ClientPanels.openPanel (
                            PanelState.SettingsDetail(SettingsDetail.PermissionsMode, Some SettingsFixtures.defaults)
                        )

                    inspect start (fun presentation token _ replace snapshot ->
                        task {
                            do! shown presentation token "Permission mode · auto"

                            let field = PanelField.Detail DetailFieldId.PermissionsMode

                            do!
                                replace (
                                    ClientPanelUpdate.update
                                        PanelOwner.Active
                                        (PanelAction.SetFieldText(field, "unexpected"))
                                        start
                                    |> ClientPanels.update (fun panel ->
                                        { panel with
                                            notice = Some "Unexpected form value." })
                                )

                            do! shown presentation token "Unexpected form value."

                            let key =
                                PanelControlKey.button
                                    PanelKind.SettingsDetail
                                    (PanelButton.CycleChoice DetailFieldId.PermissionsMode)

                            do! click presentation token key

                            let! changed =
                                TestWait.Until(
                                    (fun () -> ClientState.pageText field "" (fst (snapshot ())) = "ask"),
                                    2000
                                )

                            Expect.isTrue changed "cycling an unknown value advances from the first choice"
                        })

                testCaseTask "Status renders host measurements and opens retained tool call details"
                <| fun () ->
                    let initial = initial PanelKind.Status

                    let child =
                        { session "child" (Some "root") with
                            profile = Some "reviewer"
                            workspace_write = Some true }

                    let arguments = """{"path":"retained-arguments.txt"}"""

                    let toolTask =
                        { HistoryResponseFixtures.task "child" "one" "probe-call" "probe" TaskRunState.Running with
                            arguments = arguments }

                    let receive notification state =
                        ClientTransition.update (ClientEvent.Received notification) state |> fst

                    let state =
                        { initial with
                            sessions = initial.sessions.Add("child", child) }
                        |> ClientConversations.change "draft" (fun view -> { view with session = Some "child" })
                        |> receive (
                            Notification.Message(
                                HistoryResponseFixtures.assistant
                                    "child"
                                    "issuing-turn"
                                    None
                                    1L
                                    ""
                                    [ HistoryResponseFixtures.call "probe-call" "probe" arguments ]
                            )
                        )
                        |> receive (Notification.Task toolTask)

                    let opened, effects =
                        ClientTransition.update (ClientEvent.Act(ClientAction.SwitchPanel PanelKind.Status)) state

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.HostStatus id) -> Some id
                            | _ -> None)

                    let status =
                        { instance = "fixture"
                          pid = 14087
                          uptime_ms = 32123L
                          connected_clients = 4
                          db_bytes = 123456L
                          wal_bytes = 98765L
                          sessions_dir_bytes = 54321L
                          leaf_tasks_running = 1
                          leaf_tasks_pending = 2
                          leaf_tasks_limit = 4
                          sessions =
                            [ { session = "child"
                                selector = "child"
                                title = Some "Child"
                                parent = Some "root"
                                workdir = "/report"
                                model = "fixture"
                                state = SessionRunState.Running
                                stepping = true
                                turn_steps = 19
                                consecutive_tool_failures = 3
                                tokens_charged = 200L
                                budget_limit = None
                                last_activity = 0L
                                tasks =
                                  [ { task_id = "one"
                                      name = "probe"
                                      state = HostTaskState.Running
                                      elapsed_ms = Some 110L } ] } ] }

                    let state, _ =
                        ClientTransition.update (ClientEvent.Received(Notification.HostStatus(id, status))) opened

                    inspectSized 110 43 state (fun presentation token _ replace snapshot ->
                        task {
                            for text in
                                [ "reviewer"
                                  "read-write"
                                  "14087"
                                  "32123 ms"
                                  "123456 bytes"
                                  "98765 bytes"
                                  "54321 bytes"
                                  "1 running"
                                  "2 queued"
                                  "19 turn steps"
                                  "3 consecutive tool failures"
                                  "110 ms" ] do
                                do! shown presentation token text

                            let offline =
                                { state with
                                    connected = false
                                    sessions = state.sessions.Add("child", { child with workspace_write = None }) }

                            do! replace offline
                            do! shown presentation token "read-only"
                            do! shown presentation token "reviewer"
                            do! absent presentation token "14087"

                            do! replace state

                            do!
                                presentation.TabToMetric(
                                    PanelControlKey.list PanelKind.Status PanelListSlot.Main,
                                    token
                                )

                            presentation.Push "\u001b[B\r"
                            do! shown presentation token "retained-arguments.txt"
                            do! shown presentation token "probe · running"

                            let opened, _ = snapshot ()

                            Expect.equal
                                opened.panel.Value.state
                                (PanelState.Call "task/one")
                                "the task row opens its alias"

                            let outcome =
                                HistoryResponseFixtures.outcome OutcomeKind.Returned "retained tool output"

                            do!
                                replace (
                                    receive
                                        (Notification.Task
                                            { toolTask with
                                                state = TaskRunState.Done outcome })
                                        opened
                                )

                            do! shown presentation token "retained tool output"
                            do! shown presentation token "probe · returned"
                        })

                testCaseTask "The model list crosses provider headings with the arrow keys"
                <| fun () ->
                    let start = initial PanelKind.ModelPicker
                    let snapshot = SettingsFixtures.defaults
                    let config = snapshot.config

                    let other =
                        { config.providers.Value["openai"] with
                            kind = "openai-compat"
                            key_env = Some "GATEWAY_KEY" }

                    let state =
                        start
                        |> ClientConversations.change "draft" (fun view ->
                            { view with
                                providerChoice = BindingChoice.Inherited(Some "openai")
                                modelChoice = BindingChoice.Inherited(Some "fixture") })
                        |> ClientPanels.update (
                            ClientPanel.acceptSettings
                                { snapshot with
                                    config =
                                        { config with
                                            providers = Some(config.providers.Value.Add("remote", other)) }
                                    provider_models =
                                        Map.ofList [ "openai", [ "fixture" ]; "remote", [ "target-model" ] ] }
                        )

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            let key = PanelControlKey.list PanelKind.ModelPicker PanelListSlot.Main
                            do! shown presentation token "remote"
                            do! presentation.TabToMetric(key, token)
                            presentation.Push "\u001b[B\u001b[B\u001b[C\r"

                            let binding () =
                                snd (snapshot ())
                                |> List.tryPick (function
                                    | ClientEffect.Send(Request.Control(_, ControlRequest.Bind("root", binding))) ->
                                        Some binding
                                    | _ -> None)

                            let! submitted = TestWait.Until((fun () -> (binding ()).IsSome), 2000)
                            Expect.isTrue submitted "Enter applies across a provider heading"

                            Expect.equal
                                (binding ()).Value
                                { BindingRequest.empty with
                                    provider = Some "remote"
                                    model = Some "target-model"
                                    reasoning_effort = Some(Some "low") }
                                "the target provider, model, and effort travel together"
                        })

                testCaseTask "Settings preserves an edited global field and saves it with Enter"
                <| fun () ->
                    let settings = SettingsFixtures.defaults

                    let state =
                        initial PanelKind.Settings
                        |> ClientPanels.update (ClientPanel.acceptSettings settings)
                        |> ClientPanelUpdate.update
                            PanelOwner.Active
                            (PanelAction.EditSetting(PanelField.Default SettingField.Model, settings.saved.Value.model))

                    inspectSized 110 50 state (fun presentation token act _ snapshot ->
                        task {
                            let key = "settings:entry:default:model"
                            let field = PanelField.Default SettingField.Model

                            let editor () =
                                ClientEditors.pageEditor (snapshot () |> fst).panel.Value field ""

                            do! focusEditor presentation token key
                            presentation.Push "\u001b[H"

                            let! atStart = Galatea.TestSupport.TestWait.Until((fun () -> (editor ()).Cursor = 0), 2000)

                            Expect.isTrue atStart "the cursor moved without changing text"

                            Expect.equal
                                (snapshot () |> fst).panel.Value.settingField
                                state.panel.Value.settingField
                                "cursor movement leaves the selected field's draft unchanged"

                            Expect.equal
                                (editor ()).Text
                                settings.saved.Value.model
                                "cursor movement leaves the saved text"

                            Expect.isEmpty (snapshot () |> snd) "cursor movement emits no save or other effect"

                            presentation.Push "next-"
                            do! shown presentation token "next-echo"
                            let edited = editor ()

                            do! act (ClientAction.OpenPanel PanelKind.Help)
                            do! presentation.WaitForNoBounds(key, token)
                            do! act ClientAction.ClosePanel
                            do! shown presentation token "next-echo"

                            let restored = editor ()
                            Expect.equal restored.Text edited.Text "returning restores the edited text"
                            Expect.equal restored.Cursor edited.Cursor "returning restores the insertion cursor"
                            Expect.equal (restored.Undo()).Text "echo" "returning preserves undo history"

                            do! presentation.TabToMetric(key, token)
                            presentation.Push "\r"
                            do! shown presentation token "Saving default setting"

                            let sent =
                                snapshot ()
                                |> snd
                                |> List.choose (function
                                    | ClientEffect.Send(Request.Settings(_, (SettingsRequest.Update _ as update))) ->
                                        Some update
                                    | _ -> None)

                            Expect.equal
                                sent
                                [ SettingsFixtures.update settings [ SettingEdit.Model(Some "next-echo") ] ]
                                "Enter saves only the edited field with its displayed version"
                        })

                testCaseTask "The Model command applies a listed model without changing effort"
                <| fun () ->
                    let catalog =
                        { SettingsFixtures.defaults with
                            provider_models = Map.ofList [ "openai", [ "fixture"; "next" ] ]
                            model_choices = [ "fixture"; "next" ] }

                    let state =
                        initial PanelKind.Settings
                        |> ClientPanels.showConversation
                        |> ClientConversations.change "draft" (fun view ->
                            { view with
                                modelChoice = BindingChoice.Inherited(Some "fixture") })
                        |> ClientEditors.set (EditorKey.Message "draft") (TextEditor "/model")
                        |> ClientTransition.update (ClientEvent.Act ClientAction.ComposerEnter)
                        |> fst
                        |> ClientPanels.update (ClientPanel.acceptSettings catalog)

                    Expect.equal state.panel.Value.name PanelKind.ModelPicker "/model opens the picker"

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            let key = PanelControlKey.list PanelKind.ModelPicker PanelListSlot.Main
                            do! presentation.TabToMetric(key, token)
                            presentation.Push "\u001b[B\r"

                            let sent () =
                                snd (snapshot ())
                                |> List.tryPick (function
                                    | ClientEffect.Send(Request.Control(_, ControlRequest.Bind("root", binding))) ->
                                        Some binding
                                    | _ -> None)

                            let! submitted = TestWait.Until((fun () -> (sent ()).IsSome), 2000)
                            Expect.isTrue submitted "Enter sends a Session binding"

                            Expect.equal
                                (sent ())
                                (Some
                                    { BindingRequest.empty with
                                        model = Some "next" })
                                "only the model changes"
                        })

                testCaseTask "Allowed tools opens the checklist and Enter and Space toggle cumulatively"
                <| fun () ->
                    let entry name =
                        { name = name
                          description = name + " description"
                          source = "built-in"
                          selected = false }

                    let state =
                        initial PanelKind.Settings
                        |> ClientConversations.change "draft" (fun view ->
                            { view with
                                capabilities =
                                    Some
                                        { query = ""
                                          entries = [ entry "file.read"; entry "file.write" ]
                                          cursor = None
                                          sessionId = "root"
                                          status = CapabilityStatus.Ready
                                          notice = None } })

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            let settingsKey =
                                PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields

                            let toolsKey = PanelControlKey.list PanelKind.Tools PanelListSlot.Capabilities
                            do! presentation.TabToMetric(settingsKey, token)
                            presentation.Push "\u001b[B\u001b[B\u001b[B\r"
                            do! shown presentation token "Allowed tools · 1 selected"
                            do! shown presentation token "Search tools…"
                            do! absent presentation token "◂Config▸"
                            do! presentation.TabToMetric(toolsKey, token)
                            presentation.Push "\r\u001b[B "
                            do! shown presentation token "[✓] file.write"

                            let bindings =
                                snd (snapshot ())
                                |> List.choose (function
                                    | ClientEffect.Send(Request.Control(_, ControlRequest.Bind("root", binding))) ->
                                        binding.tools
                                    | _ -> None)

                            Expect.equal
                                bindings
                                [ []; [ "file.write" ] ]
                                "a rapid second toggle uses the pending allowlist"

                            do! click presentation token (PanelControlKey.button PanelKind.Tools PanelButton.Back)
                            do! shown presentation token "◂Config▸"
                            let returned, _ = snapshot ()

                            Expect.equal
                                returned.focusOrigin.key
                                (Some settingsKey)
                                "focus returns to the settings list"

                            let key =
                                { panel = PanelKind.Settings
                                  slot = PanelListSlot.SettingsFields }

                            Expect.equal
                                (returned.panel.Value.listSelections.TryFind key)
                                (Some (PanelField.Session SettingField.Tools).key)
                                "the Allowed tools row stays selected"
                        })

                testCase "Tools focuses loaded entries and Escape clears search before returning to the composer"
                <| fun () ->
                    let act action =
                        ClientTransition.update (ClientEvent.Act action)

                    let state = initial PanelKind.Tools |> ClientPanels.showConversation
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Tools) state
                    let search = PanelControlKey.entry PanelKind.Tools PanelField.CapabilityQuery
                    let tools = PanelControlKey.list PanelKind.Tools PanelListSlot.Capabilities
                    Expect.equal opened.focusOrigin.key (Some search) "search gets focus while loading"

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.Capabilities _)) -> Some id
                            | _ -> None)

                    let loaded, _ =
                        ClientTransition.update
                            (ClientEvent.Received(
                                Notification.Capabilities(
                                    id,
                                    { session_id = "root"
                                      entries =
                                        [ { name = "file.read"
                                            description = "Read"
                                            source = "built-in"
                                            selected = true } ]
                                      cursor = None }
                                )
                            ))
                            opened

                    Expect.equal loaded.focusOrigin.key (Some tools) "the checklist gets focus when results arrive"

                    let filtered, _ =
                        act
                            (ClientAction.UpdatePanel(
                                PanelOwner.Active,
                                PanelAction.SetFieldText(PanelField.CapabilityQuery, "read")
                            ))
                            loaded

                    let cleared, _ = act ClientAction.Escape filtered
                    Expect.equal cleared.panel.Value.name PanelKind.Tools "first Escape keeps the checklist open"

                    Expect.equal
                        (ClientState.pageText PanelField.CapabilityQuery "" cleared)
                        ""
                        "search clears from the list"

                    let closed, _ = act ClientAction.Escape cleared
                    Expect.isNone closed.panel "second Escape closes Tools"
                    Expect.equal closed.focusOrigin.region FocusRegion.Composer "direct Tools returns to the composer"

                testCaseTask "Enter applies the catalog or custom model and saves both defaults"
                <| fun () ->
                    task {
                        let state =
                            initial PanelKind.ModelPicker
                            |> ClientConversations.change "draft" (fun view ->
                                { view with
                                    modelChoice = BindingChoice.Inherited(Some "fixture") })
                            |> ClientPanels.update (
                                ClientPanel.acceptSettings
                                    { SettingsFixtures.defaults with
                                        provider_models = Map.ofList [ "openai", [ "fixture"; "next" ] ]
                                        model_choices = [ "fixture"; "next" ] }
                            )

                        for model in [ "next"; "custom-id" ] do
                            do!
                                inspect state (fun presentation token _ _ snapshot ->
                                    task {
                                        let key = PanelControlKey.list PanelKind.ModelPicker PanelListSlot.Main
                                        do! shown presentation token "↑↓ model · ←→ effort · Enter apply · Esc cancel"
                                        do! shown presentation token "1. fixture · ✓"
                                        do! presentation.TabToMetric(key, token)
                                        presentation.Push "\u001b[C"
                                        do! shown presentation token "◂ low ▸"

                                        if model = "next" then
                                            presentation.Push "\u001b[B\r"
                                        else
                                            presentation.Push "\u001b[B\u001b[B\r"
                                            do! shown presentation token "Custom model ID"

                                            let custom =
                                                PanelControlKey.entry PanelKind.ModelPicker PanelField.CustomModel

                                            do! presentation.TabToMetric(custom, token)
                                            presentation.Push "\u0001\u000bcustom-id\r"

                                        let! applied = TestWait.Until((fun () -> (snd (snapshot ())).Length = 2), 2000)
                                        Expect.isTrue applied "Enter issues the Session binding and default save"

                                        let current, effects = snapshot ()

                                        match effects with
                                        | [ ClientEffect.Send(Request.Control(_, ControlRequest.Bind("root", change)))
                                            ClientEffect.Send(Request.Settings(_,
                                                                               SettingsRequest.Update(version, edits))) ] ->
                                            Expect.equal change.model (Some model) "the Session binding uses the model"

                                            Expect.equal
                                                change.reasoning_effort
                                                (Some(Some "low"))
                                                "the effort applies with the model"

                                            Expect.equal
                                                version
                                                SettingsFixtures.defaults.version
                                                "the save uses the loaded version"

                                            Expect.equal
                                                (SettingsRequest.Update(version, edits))
                                                (SettingsFixtures.update
                                                    SettingsFixtures.defaults
                                                    [ SettingEdit.Model(Some model)
                                                      SettingEdit.ReasoningEffort(Some "low") ])
                                                "the same settings become defaults"
                                        | _ -> failtestf "Expected a binding and default save, got %A" effects

                                        Expect.isNone current.panel "Enter closes the model picker"
                                    })
                    }

                testCaseTask "Alerts keep recovered text with restore and copy actions"
                <| fun () ->
                    let initial = initial PanelKind.Notice

                    let draft =
                        { surface = ActiveSurface.Session "draft"
                          editor = TextEditor("refused message")
                          attachments = []
                          admission = AdmissionState.Refused }

                    let state =
                        { initial with
                            drafts = Map.ofList [ "request", PromptDraft.Recovered draft ] }

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            do! shown presentation token "refused message"
                            do! shown presentation token "Restore to empty composer"
                            let! _ = presentation.WaitForBounds("notice:button:copy-recovered:request", token)
                            do! click presentation token "notice:button:restore-recovered:request"

                            let! restored =
                                TestWait.Until(
                                    (fun () ->
                                        snapshot ()
                                        |> fst
                                        |> ClientState.composerEditor
                                        |> fun editor -> editor.Text = draft.editor.Text),
                                    2000
                                )

                            Expect.isTrue restored "the recovery action still restores the original message"
                        })

                testCaseTask "Status displays diagnostics without empty rows or copy buttons"
                <| fun () ->
                    let state = initial PanelKind.Status
                    let root = state.sessions["root"]

                    let idle =
                        { root with
                            tokens_charged = 0L
                            budget_limit = None
                            binding =
                                { root.binding with
                                    reasoning_effort = Some "high" }
                            context =
                                { estimated_tokens = Some 12400L
                                  window_tokens = 200000L } }

                    let settings = SettingsFixtures.defaults

                    let defaults =
                        { settings with
                            saved =
                                Some
                                    { settings.saved.Value with
                                        kind = Galatea.App.Common.ProviderKind.OpenAi
                                        key_env = Some "TEST_KEY_ENV"
                                        base_url = "https://example.test/v1" } }

                    let state =
                        { state with
                            sessions = state.sessions.Add(root.session, idle)
                            conversationDefaults = Some defaults }
                        |> ClientConversations.change "draft" (fun view ->
                            { view with
                                gitBranchCache = Some(view.workdir, view.session, Some "topic") })

                    inspect state (fun presentation token _ _ _ ->
                        task {
                            do! shown presentation token "12.4k / 200k tokens"

                            for label, value in
                                [ "Title", "Report"
                                  "Session", "root"
                                  "Directory", "/report"
                                  "Git branch", "topic"
                                  "Connection", "connected"
                                  "Model", "fixture"
                                  "Reasoning effort", "high"
                                  "Default provider", "openai"
                                  "API key env", "TEST_KEY_ENV"
                                  "Base URL", "https://example.test/v1" ] do
                                Expect.isTrue
                                    (presentation.Screen.Split('\n')
                                     |> Array.exists (fun row ->
                                         row.Contains(label, StringComparison.Ordinal)
                                         && row.Contains(value, StringComparison.Ordinal)))
                                    ("Status displays " + label)

                            for hidden in
                                [ "Quit"
                                  "Launch mode"
                                  "Copy full status"
                                  "Parent"
                                  "Execution"
                                  "Activity"
                                  "Budget"
                                  "Charged tokens"
                                  "Running tasks"
                                  "Blocked calls"
                                  "Alerts"
                                  "Reconnect" ] do
                                Expect.isFalse (presentation.ScreenContains hidden) ("Status omits " + hidden)
                        })

                testCaseTask "Archived attention row opens a source view while Session details load"
                <| fun () ->
                    task {
                        let row =
                            HostJson.serializeToElement
                                {| session = "root"
                                   parent = ""
                                   selector = "root"
                                   title = "Report"
                                   preview = ""
                                   state = "closed"
                                   priority = 0
                                   activity = "Needs resolution: check"
                                   last_activity = 1
                                   binding = {| workdir = "/report" |} |}

                        let state = initial PanelKind.Sessions

                        let state =
                            { state with
                                sessions = Map.empty
                                panel =
                                    Some
                                        { state.panel.Value with
                                            state =
                                                PanelState.Sessions
                                                    { SessionBrowserState.Empty with
                                                        focusedSessionId = Some "root"
                                                        page =
                                                            Some(
                                                                "",
                                                                { entries = [ QueryResponseFixtures.entry row ]
                                                                  cursor = None }
                                                            ) } } }

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "View alert"

                                            do! click presentation token "sessions:button:open-attention-reason"

                                            do! shown presentation token "Session details are loading"
                                            let opened, effects = snapshot ()

                                            Expect.equal
                                                opened.panel.Value.name
                                                PanelKind.Status
                                                "known attention leads to Status source"

                                            return
                                                Expect.isTrue
                                                    (effects
                                                     |> List.exists (function
                                                         | ClientEffect.Send(Request.Sessions(_, body)) ->
                                                             body.session_id = Some "root"
                                                         | _ -> false))
                                                    "the retained Session metadata is loaded"
                                        }
                                })

                    }


                testCaseTask "child budget is shared across Config, Status, and the horizon"
                <| fun () ->
                    task {
                        let root = session "root" None

                        let child =
                            { session "child" (Some root.session) with
                                budget_limit = None
                                tokens_charged = 100L }

                        let state =
                            let opened = initial PanelKind.Settings

                            { opened with
                                sessions = opened.sessions.Add(child.session, child) }
                            |> ClientConversations.change "draft" (fun view ->
                                { view with
                                    session = Some child.session })

                        let horizon =
                            ClientChrome.horizonSpans (TerminalTheme.createForBackground None) 100 0 false state
                            |> List.map _.Text
                            |> String.concat ""

                        Expect.stringContains horizon "   600/  1.0k tok" "the horizon shows the inherited limit"

                        do!
                            inspect state (fun presentation token _ replace _ ->
                                task {
                                    do! shown presentation token "1000"
                                    do! shown presentation token "Token budget"

                                    let status =
                                        ClientTransition.update
                                            (ClientEvent.Act(ClientAction.SwitchPanel PanelKind.Status))
                                            state
                                        |> fst

                                    do! replace status
                                    do! shown presentation token "Child charged tokens"
                                    do! shown presentation token "Root charged tokens"
                                    let rows = StatusPanel.sections status |> List.collect snd |> Map.ofList

                                    Expect.equal
                                        rows["Child charged tokens"].text
                                        "100"
                                        "child spend has its own scope"

                                    Expect.equal rows["Root charged tokens"].text "600" "root spend remains visible"

                                    Expect.equal
                                        rows["Budget"].text
                                        "1000 tokens (400 left)"
                                        "the root sets the shared limit"
                                })
                    }

                testCaseTask "rewind Enter directly requests the selected prompt"
                <| fun () ->
                    task {
                        let input = "prompt"

                        let state =
                            initial PanelKind.Rewind
                            |> ClientConversations.change
                                "draft"
                                (ConversationItems.put
                                    { ClientConversations.item
                                          "input:prompt"
                                          ItemKind.User
                                          "You"
                                          "Original prompt"
                                          (ClientItemSource.Record 1L)
                                          ItemState.Included with
                                        record = Some(RecordId.create input)
                                        metadata =
                                            Some
                                                { ItemMetadata.empty with
                                                    starts_turn = Some true } })

                        do!
                            inspect state (fun terminal token _ _ snapshot ->
                                task {
                                    do! shown terminal token "Restore a prior prompt to the composer"
                                    do! terminal.TabToMetric("rewind:list", token)
                                    terminal.Push "\r"

                                    let! sent =
                                        TestWait.Until(
                                            (fun () ->
                                                snapshot ()
                                                |> snd
                                                |> List.exists (function
                                                    | ClientEffect.Send(Request.ReadHistory(_,
                                                                                            { view = HistoryReadView.InputDraft draft })) ->
                                                        draft.value = input
                                                    | _ -> false)),
                                            TimeSpan.FromSeconds 3.
                                        )

                                    Expect.isTrue sent "Enter immediately requests the selected draft"
                                })
                    }

                testCaseTask "rewind counts newer prompts from the selected prompt"
                <| fun () ->
                    task {
                        let state =
                            initial PanelKind.Rewind
                            |> ClientConversations.change "draft" (fun view ->
                                (view, [ 1L .. 3L ])
                                ||> List.fold (fun view index ->
                                    let id = string<int64> index

                                    ConversationItems.put
                                        { ClientConversations.item
                                              ("input:" + id)
                                              ItemKind.User
                                              "You"
                                              ("Prompt " + id)
                                              (ClientItemSource.Record index)
                                              ItemState.Included with
                                            record = Some(RecordId.create id)
                                            metadata =
                                                Some
                                                    { ItemMetadata.empty with
                                                        starts_turn = Some true } }
                                        view))

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    do! shown presentation token "0 subsequent turn(s)"
                                    do! presentation.TabToMetric("rewind:list", token)
                                    presentation.Push "\u001b[B"
                                    do! shown presentation token "1 subsequent turn(s)"
                                    presentation.Push "\u001b[B"
                                    do! shown presentation token "2 subsequent turn(s)"
                                })
                    }

                testCaseTask "unknown outcomes remain inspectable without result replacement controls"
                <| fun () ->
                    task {
                        let setup = initial PanelKind.Status

                        let state =
                            { setup with
                                sessions =
                                    setup.sessions
                                    |> Map.change
                                        "root"
                                        (Option.map (fun session ->
                                            { session with
                                                state = SessionRunState.Waiting }))
                                records =
                                    Map.ofList
                                        [ "root",
                                          SessionRecords.addTasks
                                              [ HistoryResponseFixtures.task
                                                    "root"
                                                    "approval-call"
                                                    "approval-call"
                                                    "check"
                                                    TaskRunState.Waiting ]
                                              SessionRecords.empty ] }
                            |> ClientTransition.update (ClientEvent.Act(ClientAction.OpenCall "task/approval-call"))
                            |> fst

                        do!
                            inspect state (fun presentation token _ replace _ ->
                                task {
                                    return!
                                        task {
                                            do! absent presentation token "Resolution evidence"
                                            do! absent presentation token "Mark failed"

                                            let settled =
                                                { state with
                                                    records =
                                                        Map.ofList
                                                            [ "root",
                                                              SessionRecords.addTasks
                                                                  [ HistoryResponseFixtures.task
                                                                        "root"
                                                                        "approval-call"
                                                                        "approval-call"
                                                                        "check"
                                                                        (TaskRunState.Done(
                                                                            HistoryResponseFixtures.outcome
                                                                                OutcomeKind.Returned
                                                                                "done"
                                                                        )) ]
                                                                  SessionRecords.empty ] }

                                            do! replace settled
                                            return! absent presentation token "Mark failed"
                                        }
                                })

                    } ] ]
