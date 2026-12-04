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
    {
        group_id = None
        session = id
        selector = id
        title = Some "Report"
        preview = ""
        parent = parent
        state = SessionRunState.Idle
        stepping = false
        binding =
            {
                provider = None
                model = "fixture"
                reasoning_effort = None
                tools = [ "file.read" ]
                permission_mode = SessionPermissionMode.Ask
            }
        todos = None
        question = None
        root = "root"
        profile = None
        workspace = WorkspaceSnapshot.Dir("/report", SnapshotAccess.ReadWrite)
        head = None
        budget_limit = Some 1000L
        revision = 0L
        instance = "fixture"
        tokens_charged = 600L
        context =
            {
                estimated_tokens = Some 123L
                window_tokens = 4096L
            }
    }

let private initial panelName =
    let created = ClientState.create "/report" "draft"
    let selected = session "root" None

    { created with
        connected = true
        sessions = Map.ofList [ selected.session, selected ]
        conversations =
            created.conversations.Add(
                "draft",
                ({ created.conversations["draft"] with
                    workdir = (WorkspaceSnapshot.directory selected.workspace |> Option.get)
                 }
                 |> ConversationState.bind (selected.session))
            )
        panel =
            Some(ClientPanel.create (PanelId 0L) created.selected ((PanelRouter.tryCreate panelName "" |> Option.get)))
    }

let private inspectSized columns lines state verify =
    task {
        let mutable published = state, []
        let snapshot () = Volatile.Read(&published)

        let act action =
            let current, effects = snapshot ()
            let next, emitted = ClientTransition.update 0L (ClientEvent.Act action) current
            Volatile.Write(&published, (next, effects @ emitted))

        let panels =
            {
                dispatch = act
                palette = TerminalTheme.createForBackground None
            }

        let presentation = TestPresentation(columns, lines)
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

        let app, running =
            startView
                presentation
                (fun () -> ClientPresentationFixture.renderPanels panels (fst (snapshot ())) columns lines)
                cancellation.Token

        let update action =
            task {
                let! _ = presentation.PostAndWaitForFrame(action, cancellation.Token)
                return ()
            }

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
        let! frame = presentation.PostAndWaitForFrame(ignore, token)

        let bounds =
            frame.ClippedBounds key
            |> Option.defaultWith (fun () -> failtestf "Missing control %s. Screen:\n%s" key frame.Screen)

        presentation.ClickAt(bounds.X, bounds.Y)
    }

let private focusEditor (presentation: TestPresentation) token key =
    task {
        do! click presentation token key
        return! presentation.WaitForFocusedMetric(key, token)
    }

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "avatar command roots show the overlay toggle and search opens Appearance on Display"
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
                                    avatar = Some options
                                }
                            interaction =
                                { state.interaction with
                                    avatar = Some avatar
                                }
                        }

                    let omni query snapshot =
                        OmniPalette.completion
                            { OmniPaletteState.create () with
                                editor = TextEditor query
                            }
                            snapshot
                        |> CommandCompletion.matches

                    let names choices =
                        choices
                        |> List.map (fun (choice: CommandSuggestion<ClientAction>) -> choice.name)

                    let slashed, _ =
                        ClientTransition.update 0L (ClientEvent.Act(ClientAction.InsertComposerText "/")) state

                    let slash = CommandRegistry.slash slashed |> Option.get |> CommandCompletion.matches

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
                            0L
                            (ClientEvent.Act(ClientAction.Avatar AvatarAction.ToggleUiOverlay))
                            state

                    Expect.contains (names (omni "" hidden)) "Show UI" "hidden avatar offers Show UI"

                    let matchDisplay = omni "Avatar: Display" state |> List.head
                    Expect.equal matchDisplay.name "Avatar: Display" "Display is discoverable in search"

                    let config, _ =
                        ClientTransition.update 0L (ClientEvent.Act matchDisplay.action) state

                    let key =
                        {
                            panel = PanelKind.Settings
                            slot = "settings-fields"
                        }

                    Expect.equal
                        config.focusOrigin.key
                        (Some(config.panel.Value.keyScope.key (key.terminalKey)))
                        "Config opens on its settings list"

                    Expect.equal
                        (config.panel.Value.selectedList key)
                        (Some((FormField.Avatar AvatarSettingField.Display).key))
                        "Display is selected"

                testCaseTask "Config filters the full list while editors receive digits"
                <| fun () ->
                    task {
                        use peer = new Galatea.App.ClientConnectionFixture()
                        use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                        let token = lifetime.Token
                        let presentation = TestPresentation(110, 32)

                        let running =
                            TerminalClient.runWith
                                presentation.Device
                                presentation.Attach
                                (fun _ -> Ok())
                                "/report"
                                "draft"
                                peer.Connection
                                token

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let list = PanelKeys.list PanelKind.Settings "settings-fields"
                                        do! presentation.WaitForFocusedRegion("composer", token)
                                        presentation.Push "/config\r"
                                        do! presentation.WaitForFocusedMetric(list, token)

                                        let filter = PanelKeys.entry PanelKind.Settings FormField.SettingsFilter
                                        presentation.Push "/1234"
                                        do! presentation.WaitForFocusedMetric(filter, token)
                                        do! shown presentation token "⌕ 1234 (0/"
                                        presentation.Push "\r"
                                        do! presentation.WaitForFocusedMetric(list, token)
                                        do! shown presentation token "No matching items."

                                        presentation.Push "4"
                                        do! presentation.WaitForFocusedMetric(list, token)
                                        do! shown presentation token "No matching items."
                                        presentation.Push "\u001b"
                                        do! absent presentation token "1234"

                                        presentation.Push "/Backdrop"
                                        do! shown presentation token "Backdrop dim"
                                        presentation.Push "\u001b[B\r"
                                        let number = PanelKeys.entry PanelKind.BackdropDim FormField.BackdropDim
                                        do! presentation.WaitForFocusedMetric(number, token)
                                        presentation.Push "\u001537"
                                        do! shown presentation token "▸ 37"
                                        do! presentation.WaitForFocusedMetric(number, token)
                                    })
                                (fun () ->
                                    task {
                                        lifetime.Cancel()
                                        do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                    })
                    }

                testCase "Closing restored child Config returns to the composer after visiting root budget"
                <| fun () ->
                    for close in [ ClientAction.Escape; ClientAction.ClosePanel ] do
                        let act action state =
                            ClientTransition.update 0L (ClientEvent.Act action) state |> fst

                        let initial = ClientState.create "/report" "child-id"
                        let root = session "root" None
                        let child = session "child-id" (Some "root")

                        let initial =
                            { initial with
                                connected = true
                                sessions = Map.ofList [ root.session, root; child.session, child ]
                                conversations =
                                    initial.conversations.Add(
                                        child.session,
                                        initial.conversations[child.session] |> ConversationState.bind child.session
                                    )
                                interaction =
                                    { initial.interaction with
                                        terminal =
                                            { initial.interaction.terminal with
                                                FocusedKey = "conversation"
                                                FocusedRegion = "conversation"
                                            }
                                    }
                            }

                        let filter state =
                            state
                            |> act (ClientAction.FocusPanelFilter FormField.SettingsFilter)
                            |> act (
                                ClientAction.UpdatePanel(
                                    PanelAction.SetFieldText(FormField.SettingsFilter, "Token budget")
                                )
                            )
                            |> act (ClientAction.FocusPanelList "settings-fields")

                        let childConfig =
                            initial |> act (ClientAction.OpenPanel PanelKind.Settings) |> filter

                        let rootConfig =
                            childConfig
                            |> act (ClientAction.VisitSession("root", SessionDestination.Panel PanelKind.Settings))
                            |> filter

                        let budget =
                            rootConfig
                            |> act (ClientAction.Detail(DetailAction.Open SettingsDetail.TokenBudget))

                        Expect.equal budget.selected "root" "the budget editor belongs to root"
                        Expect.equal budget.panel.Value.name PanelKind.SettingsDetail "Total token limit opens"

                        let back = budget |> act close
                        Expect.equal back.panel.Value.name PanelKind.Settings "first Escape returns to root Config"
                        let cleared = back |> act ClientAction.Escape
                        Expect.equal (ClientState.pageText FormField.SettingsFilter "" cleared) "" "root filter clears"
                        let restored = cleared |> act close
                        Expect.equal restored.selected "child-id" "third Escape restores the child session"
                        Expect.equal restored.panel.Value.name PanelKind.Settings "child Config is restored"
                        Expect.equal restored.focusOrigin.region FocusRegion.Panel "focus stays inside restored Config"

                        Expect.isNone
                            (FocusReturns.surface restored.interaction.focusReturns)
                            "nested budget does not save panel focus as a surface"


                        Expect.equal
                            (ClientState.pageText FormField.SettingsFilter "" restored)
                            "Token budget"
                            "the child filter is retained"

                        Expect.equal
                            restored.focusOrigin.key
                            (Some(
                                restored.panel.Value.keyScope.key (PanelKeys.list PanelKind.Settings "settings-fields")
                            ))
                            "the restored Config list receives focus"

                        let clearedChild = restored |> act ClientAction.Escape

                        Expect.equal
                            (ClientState.pageText FormField.SettingsFilter "" clearedChild)
                            ""
                            "child filter clears"

                        let closed = clearedChild |> act close
                        Expect.isNone closed.panel "fifth Escape closes child Config"
                        Expect.isEmpty closed.coveredPanels "the panel stack is consumed"
                        Expect.isTrue (ClientState.composerFocused closed) "typing reaches the composer"

                        Expect.isNone
                            (FocusReturns.surface closed.interaction.focusReturns)
                            "the focus return is consumed"

                        let typed = closed |> act (ClientAction.TypeComposerText "/status")

                        let _, effects =
                            ClientTransition.update 0L (ClientEvent.Act ClientAction.ComposerEnter) typed

                        Expect.isTrue
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.HostStatus _) -> true
                                 | _ -> false))
                            "typing /status and Enter sends host_status after Config closes"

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
                                        ((state.conversations["draft"]) |> ConversationState.bind (child.session))
                                    )
                            }

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    do! shown presentation token "Token budget"
                                    do! shown presentation token "1000"

                                    let key = PanelKeys.list PanelKind.Settings "settings-fields"

                                    do! presentation.TabToMetric(key, token)
                                    presentation.Push(String.replicate 5 "\u001b[B")

                                    let! selected =
                                        TestWait.Until(
                                            (fun () ->
                                                presentation.FocusedListItem
                                                |> Option.exists (fun row ->
                                                    row.StartsWith("Token budget", StringComparison.Ordinal))),
                                            2000
                                        )

                                    Expect.isTrue selected "keyboard navigation reaches the child's budget row"
                                    presentation.Push "\r"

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
                            {
                                name = "file.read"
                                description = "Read a file"
                                description_truncated = None
                                source = "built-in"
                                selected = true
                            }

                        let state = initial PanelKind.Tools

                        let state =
                            ClientConversations.change
                                "draft"
                                (fun view ->
                                    { view with
                                        capabilities =
                                            Some
                                                {
                                                    query = ""
                                                    entries = [ entry ]
                                                    cursor = None
                                                    sessionId = Some "root"
                                                    baseline = DraftToolBaseline.Pending
                                                    status = CapabilityStatus.Ready
                                                    notice = None
                                                }
                                    })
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
                            PanelRouter.update
                                (fun panel ->
                                    { panel with
                                        request = Some "settings-get"
                                    })
                                settled

                        do!
                            inspect pending (fun presentation token _ replace _ ->
                                task {
                                    return!
                                        task {
                                            let key = pending.panel.Value.keyScope.key "heading"

                                            let! loadingBounds =
                                                presentation.WaitForFrame(
                                                    "loading Settings heading",
                                                    (fun frame ->
                                                        frame.Bounds key
                                                        |> Option.filter (fun _ -> frame.ScreenContains "Loading")),
                                                    token
                                                )

                                            do! replace settled

                                            let! frame =
                                                presentation.WaitForFrame(
                                                    "settled Settings",
                                                    (fun frame ->
                                                        if frame.ScreenContains "Loading" then None else Some frame),
                                                    token
                                                )

                                            return
                                                Expect.equal
                                                    (frame.Bounds key |> Option.map _.Y)
                                                    (Some loadingBounds.Y)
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
                                [
                                    "Profile", "Profile used to create this chat."
                                    "Raw prompt", "Raw prompt behavior is fixed at creation."
                                    "Instructions", "Session instructions are fixed at creation."
                                ] do
                                do!
                                    act (
                                        ClientAction.UpdatePanel(
                                            PanelAction.SetFieldText(FormField.SettingsFilter, description)
                                        )
                                    )

                                do! shown presentation token label
                                do! shown presentation token description
                                do! shown presentation token "Read only"

                                let key =
                                    ({
                                        panel = PanelKind.Settings
                                        slot = "settings-fields"
                                    }
                                    : ListSelection)
                                        .terminalKey

                                do! presentation.TabToMetric(key, token)
                                presentation.Push "\r\t"

                                do!
                                    waitUntil
                                        (TimeSpan.FromSeconds 5.)
                                        (fun _ ->
                                            token.ThrowIfCancellationRequested()

                                            presentation.FocusedNode
                                            |> Option.exists (fun node -> node.MetricName <> key)
                                            |> Task.FromResult)
                                        "Tab moves focus after Enter on the read-only row"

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
                        |> PanelRouter.openPanel ((PanelRouter.tryCreate PanelKind.Settings "" |> Option.get))

                    inspect state (fun presentation token act _ snapshot ->
                        task {
                            do! act (ClientAction.Detail(DetailAction.Open SettingsDetail.Instructions))

                            let entry =
                                PanelKeys.entry PanelKind.SettingsDetail (FormField.Detail ConfigFieldId.Instructions)

                            let save = PanelKeys.button PanelKind.SettingsDetail "detail:save"

                            do! presentation.TabToMetric(entry, token)
                            presentation.Push("first\rsecond")

                            let! edited =
                                TestWait.Until(
                                    (fun () ->
                                        ClientState.pageText
                                            (FormField.Detail ConfigFieldId.Instructions)
                                            ""
                                            (fst (snapshot ()))
                                            =
                                            "first\nsecond"),
                                    2000
                                )

                            Expect.isTrue edited "plain Enter inserts a newline"
                            presentation.Push "\t"
                            do! presentation.WaitForFocusedMetric(save, token)
                            presentation.Push "\r"

                            let! saved =
                                TestWait.Until(
                                    (fun () ->
                                        (ClientState.conversation (fst (snapshot ()))).setup.instructions =
                                            Some "first\nsecond"),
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
                        |> PanelRouter.openPanel (
                            PanelPage.SettingsDetail(
                                ConfigDetailModel.Create(SettingsDetail.Provider None, Some SettingsFixtures.defaults)
                            )
                        )

                    inspect start (fun presentation token _ replace snapshot ->
                        task {
                            do! shown presentation token "[‹]"
                            do! shown presentation token "openai"

                            let field = FormField.Detail(ConfigFieldId.Provider ProviderField.Kind)

                            do!
                                replace (
                                    ClientPanelUpdate.update

                                        (PanelAction.SetFieldText(field, "unexpected"))
                                        start
                                    |> PanelRouter.update (fun panel ->
                                        { panel with
                                            notice = Some(PanelNotice.Attention "Unexpected form value.")
                                        })
                                )

                            do! shown presentation token "Unexpected form value."

                            let key = PanelKeys.button PanelKind.SettingsDetail ("detail:choice:provider:kind")

                            do! click presentation token key

                            let! changed =
                                TestWait.Until(
                                    (fun () -> ClientState.pageText field "" (fst (snapshot ())) = "openai-compat"),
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
                            workspace = WorkspaceSnapshot.Dir("/report", SnapshotAccess.ReadWrite)
                        }

                    let arguments = """{"path":"retained-arguments.txt"}"""

                    let toolTask =
                        { HistoryResponseFixtures.task "child" "one" "probe-call" "probe" TaskRunState.Running with
                            arguments = arguments
                        }

                    let receive notification state =
                        ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

                    let state =
                        { initial with
                            sessions = initial.sessions.Add("child", child)
                        }
                        |> ClientConversations.change "draft" (fun view -> (view |> ConversationState.bind ("child")))
                        |> receive (
                            ServerFrame.Event(
                                HostEvent.Message(
                                    HistoryResponseFixtures.assistant
                                        "child"
                                        "issuing-turn"
                                        None
                                        1L
                                        ""
                                        [ HistoryResponseFixtures.call "probe-call" "probe" arguments ]
                                )
                            )
                        )
                        |> receive (ServerFrame.Event(HostEvent.Task toolTask))

                    let opened, effects =
                        ClientTransition.update 0L (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status)) state

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.HostStatus id) -> Some id
                            | _ -> None)

                    let status =
                        {
                            instance = "fixture"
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
                                [
                                    {
                                        session = "child"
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
                                            [
                                                {
                                                    task_id = "one"
                                                    name = "probe"
                                                    state = HostTaskState.Running
                                                    elapsed_ms = Some 110L
                                                }
                                            ]
                                    }
                                ]
                        }

                    let state, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Reply(HostReply.HostStatus(id, status))))
                            opened

                    inspectSized 110 43 state (fun presentation token _ replace snapshot ->
                        task {
                            for text in
                                [
                                    "reviewer"
                                    "dir rw"
                                    "14087"
                                    "32s"
                                    "120.6 KiB"
                                    "96.5 KiB"
                                    "53 KiB"
                                    "1 running"
                                    "2 queued"
                                    "19 turn steps"
                                    "3 consecutive tool failures"
                                    "110 ms"
                                ] do
                                do! shown presentation token text

                            let offline =
                                { state with
                                    connected = false
                                    sessions =
                                        state.sessions.Add(
                                            "child",
                                            { child with
                                                workspace = WorkspaceSnapshot.None
                                            }
                                        )
                                }

                            do! replace offline
                            do! shown presentation token "none"
                            do! shown presentation token "reviewer"
                            do! absent presentation token "14087"

                            do! replace state

                            do! presentation.TabToMetric(state.panel.Value.keyScope.key "sessions", token)

                            presentation.Push "\u001b[B\r"
                            do! shown presentation token "retained-arguments.txt"
                            do! shown presentation token "probe · running"

                            let opened, _ = snapshot ()

                            Expect.equal
                                opened.panel.Value.state
                                (PanelPage.Call { callId = "task/one" })
                                "the task row opens its alias"

                            let outcome =
                                HistoryResponseFixtures.outcome OutcomeKind.Returned "retained tool output"

                            do!
                                replace (
                                    receive
                                        (ServerFrame.Event(
                                            HostEvent.Task
                                                { toolTask with
                                                    state = TaskRunState.Done outcome
                                                }
                                        ))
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
                            key_env = Some "GATEWAY_KEY"
                        }

                    let state =
                        start
                        |> ClientConversations.change "draft" (fun view ->
                            (view
                             |> ConversationState.providerChoice (BindingChoice.Inherited(Some "openai"))
                             |> ConversationState.modelChoice (BindingChoice.Inherited(Some "fixture"))))
                        |> PanelRouter.update (
                            ClientPanel.acceptSettings
                                { snapshot with
                                    config =
                                        { config with
                                            providers = Some(config.providers.Value.Add("remote", other))
                                        }
                                    provider_models =
                                        Map.ofList [ "openai", [ "fixture" ]; "remote", [ "grok-3-mini" ] ]
                                }
                        )

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            let key = PanelKeys.list PanelKind.ModelPicker ""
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
                                    model = Some "grok-3-mini"
                                    reasoning_effort = Galatea.Protocol.Change.Set "high"
                                }
                                "the target provider, model, and effort travel together"
                        })

                testCaseTask "The Model command clears effort for a different unknown model"
                <| fun () ->
                    let catalog =
                        { SettingsFixtures.defaults with
                            provider_models = Map.ofList [ "openai", [ "fixture"; "next" ] ]
                            model_choices = [ "fixture"; "next" ]
                        }

                    let state =
                        initial PanelKind.Settings
                        |> PanelRouter.showConversation
                        |> ClientConversations.change "draft" (fun view ->
                            (view |> ConversationState.modelChoice (BindingChoice.Inherited(Some "fixture"))))
                        |> ClientEditors.set (EditorKey.Message "draft") (TextEditor "/model")
                        |> ClientTransition.update 0L (ClientEvent.Act ClientAction.ComposerEnter)
                        |> fst
                        |> PanelRouter.update (ClientPanel.acceptSettings catalog)

                    Expect.equal state.panel.Value.name PanelKind.ModelPicker "/model opens the picker"

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            let key = PanelKeys.list PanelKind.ModelPicker ""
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
                                        provider = Some "openai"
                                        model = Some "next"
                                        reasoning_effort = Galatea.Protocol.Change.Clear
                                    })
                                "unknown model clears stale effort"
                        })

                testCaseTask "tool markers survive narrow layouts and CJK details wrap and scroll"
                <| fun () ->
                    let entry =
                        {
                            name = "file.read"
                            description = "首行说明\n读取指定文件内容并保留原样。\n第三行描述。\n最后一行仍可滚动查看。"
                            description_truncated = Some true
                            source = "MCP (workspace-files)"
                            selected = true
                        }

                    let state =
                        initial PanelKind.Tools
                        |> ClientConversations.change "draft" (fun view ->
                            { view with
                                capabilities =
                                    Some
                                        {
                                            query = ""
                                            entries = [ entry ]
                                            cursor = None
                                            sessionId = Some "root"
                                            baseline = DraftToolBaseline.Pending
                                            status = CapabilityStatus.Ready
                                            notice = None
                                        }
                            })

                    inspectSized 40 18 state (fun presentation token actOnLoop _ _ ->
                        task {
                            do! shown presentation token "[✓] file.read"
                            do! shown presentation token "首行说明"

                            for query in [ "WoRkSpAcE"; "读取指定" ] do
                                do!
                                    actOnLoop (
                                        ClientAction.UpdatePanel(
                                            PanelAction.SetFieldText(FormField.CapabilityQuery, query)
                                        )
                                    )

                                do! shown presentation token "[✓] file.read"

                            do! shown presentation token "MCP · workspace-files"
                            do! shown presentation token "1,024 UTF-8 bytes"

                            let key = PanelKeys.scroll PanelKind.Tools ("tool:" + entry.name)

                            do! presentation.TabToMetric(key, token)
                            presentation.Push "\u001b[6~\u001b[6~"
                            do! shown presentation token "最后一行仍可滚动查看。"
                        })

                testCaseTask "Allowed tools opens the checklist and Enter and Space toggle cumulatively"
                <| fun () ->
                    let entry name =
                        {
                            name = name
                            description = name + " description"
                            description_truncated = None
                            source = "built-in"
                            selected = false
                        }

                    let state =
                        initial PanelKind.Settings
                        |> PanelRouter.update (
                            PanelInteraction.update (
                                PanelAction.SelectList(
                                    {
                                        panel = PanelKind.Settings
                                        slot = "settings-fields"
                                    },
                                    (FormField.Session SettingField.Tools).key
                                )
                            )
                        )
                        |> ClientConversations.change "draft" (fun view ->
                            { view with
                                capabilities =
                                    Some
                                        {
                                            query = ""
                                            entries = [ entry "file.read"; entry "file.write" ]
                                            cursor = None
                                            sessionId = Some "root"
                                            baseline = DraftToolBaseline.Pending
                                            status = CapabilityStatus.Ready
                                            notice = None
                                        }
                            })

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            let settingsKey = PanelKeys.list PanelKind.Settings "settings-fields"

                            let toolsKey = PanelKeys.list PanelKind.Tools "capabilities"
                            do! presentation.TabToMetric(settingsKey, token)
                            presentation.Push "\r"
                            do! shown presentation token "◇ Allowed tools"
                            do! shown presentation token "[✓] file.read"
                            do! shown presentation token "/ filter"
                            do! absent presentation token "Filter…"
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

                            presentation.Push "\u001b"
                            do! shown presentation token "◇ Config"
                            do! presentation.TabToMetric(settingsKey, token)
                            let returned, _ = snapshot ()

                            Expect.equal
                                returned.focusOrigin.key
                                (Some(returned.panel.Value.keyScope.key (settingsKey)))
                                "focus returns to the settings list"

                            let key =
                                {
                                    panel = PanelKind.Settings
                                    slot = "settings-fields"
                                }

                            Expect.equal
                                (returned.panel.Value.selectedList key)
                                (Some (FormField.Session SettingField.Tools).key)
                                "the Allowed tools row stays selected"
                        })

                testCase "Tools focuses loaded entries and Escape clears search before returning to the composer"
                <| fun () ->
                    let act action =
                        ClientTransition.update 0L (ClientEvent.Act action)

                    let state = initial PanelKind.Tools |> PanelRouter.showConversation
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Tools) state
                    let tools = PanelKeys.list PanelKind.Tools "capabilities"

                    Expect.equal
                        opened.focusOrigin.key
                        (Some(opened.panel.Value.keyScope.key (tools)))
                        "list gets focus while loading"

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.Capabilities _)) -> Some id
                            | _ -> None)

                    let loaded, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    HostReply.Capabilities(
                                        id,
                                        {
                                            session_id = Some "root"
                                            entries =
                                                [
                                                    {
                                                        name = "file.read"
                                                        description = "Read"
                                                        description_truncated = None
                                                        source = "built-in"
                                                        selected = true
                                                    }
                                                ]
                                            cursor = None
                                            inherited_tools = None
                                        }
                                    )
                                )
                            ))
                            opened

                    Expect.equal
                        loaded.focusOrigin.key
                        (Some(loaded.panel.Value.keyScope.key (tools)))
                        "the checklist gets focus when results arrive"

                    let filtered, _ =
                        act
                            (ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.CapabilityQuery, "read")))
                            loaded

                    let cleared, _ = act ClientAction.Escape filtered
                    Expect.equal cleared.panel.Value.name PanelKind.Tools "first Escape keeps the checklist open"

                    Expect.equal
                        (ClientState.pageText FormField.CapabilityQuery "" cleared)
                        ""
                        "search clears from the list"

                    let closed, _ = act ClientAction.Escape cleared
                    Expect.isNone closed.panel "second Escape closes Tools"
                    Expect.equal closed.focusOrigin.region FocusRegion.Composer "direct Tools returns to the composer"

                for kind in [ "chatgpt"; "anthropic"; "openai"; "openai-compat" ] do
                    testCaseTask ("the model picker discovers " + kind + " tiers and applies a listed slug")
                    <| fun () ->
                        task {
                            let saved = SettingsFixtures.defaults

                            let providers =
                                saved.config.providers.Value.Add(
                                    "z-plan",
                                    {
                                        kind = kind
                                        base_url = None
                                        key_env = None
                                        key_file = None
                                        auth_file = None
                                    }
                                )

                            let state =
                                initial PanelKind.ModelPicker
                                |> ClientConversations.change "draft" (fun view ->
                                    view |> ConversationState.modelChoice (BindingChoice.Inherited(Some "fixture")))
                                |> PanelRouter.update (
                                    ClientPanel.acceptSettings
                                        { saved with
                                            config =
                                                { saved.config with
                                                    providers = Some providers
                                                }
                                            provider_models =
                                                Map.ofList [ "openai", [ "fixture" ]; "z-plan", [ "local-plan" ] ]
                                        }
                                )

                            do!
                                inspect state (fun presentation token _ replace snapshot ->
                                    task {
                                        do! shown presentation token "1. fixture · ✓"
                                        do! shown presentation token "1. local-plan"
                                        let key = PanelKeys.list PanelKind.ModelPicker ""
                                        do! presentation.TabToMetric(key, token)
                                        presentation.Push "\u001b[B\u001b[B"
                                        do! shown presentation token "Loading models from z-plan…"

                                        let current, effects = snapshot ()

                                        let request =
                                            effects
                                            |> List.pick (function
                                                | ClientEffect.Send(Request.Settings(id,
                                                                                     SettingsRequest.AvailableModels(Some "z-plan"))) ->
                                                    Some id
                                                | _ -> None)

                                        let reply =
                                            {
                                                provider = Some "z-plan"
                                                models =
                                                    [
                                                        {
                                                            slug = "remote-plan"
                                                            display_name = "Remote plan model"
                                                            reasoning_levels = Some [ "small"; "large" ]
                                                            context_window = None
                                                            default_reasoning_level = Some "large"
                                                        }
                                                    ]
                                            }

                                        let updated, _ =
                                            ClientTransition.update
                                                0L
                                                (ClientEvent.Received(
                                                    ServerFrame.Reply(HostReply.AvailableModels(request, reply))
                                                ))
                                                current

                                        Expect.equal
                                            ((snd updated.modelCapabilities["z-plan"]).TryFind "remote-plan")
                                            (List.tryHead reply.models)
                                            "cache ready for Config"

                                        do! replace updated
                                        do! shown presentation token "Remote plan model · remote-plan"
                                        do! absent presentation token "1. local-plan"
                                        do! shown presentation token "‹ large ›"

                                        presentation.Push "/"
                                        let filterKey = PanelKeys.entry PanelKind.ModelPicker FormField.ModelFilter
                                        do! presentation.WaitForBounds(filterKey, token) :> Task
                                        do! presentation.TabToMetric(filterKey, token)
                                        presentation.Push "ReMoTe"
                                        do! absent presentation token "1. fixture"
                                        do! shown presentation token "Remote plan model"
                                        presentation.Push "\u001b"
                                        do! shown presentation token "1. fixture"
                                        do! presentation.TabToMetric(key, token)

                                        presentation.Push "\r"

                                        let submitted () =
                                            snd (snapshot ())
                                            |> List.exists (function
                                                | ClientEffect.Send(Request.Control(_,
                                                                                    ControlRequest.Bind("root", binding))) ->
                                                    binding.provider = Some "z-plan"
                                                    && binding.model = Some "remote-plan"
                                                    && binding.reasoning_effort = Galatea.Protocol.Change.Set "large"
                                                | _ -> false)

                                        let! bound = TestWait.Until(submitted, 2000)
                                        Expect.isTrue bound "Enter applies the listed slug"
                                    })
                        }

                testCaseTask "Enter applies the catalog or custom model and saves both defaults"
                <| fun () ->
                    task {
                        let state =
                            initial PanelKind.ModelPicker
                            |> ClientConversations.change "draft" (fun view ->
                                (view |> ConversationState.modelChoice (BindingChoice.Inherited(Some "gpt-5.4"))))
                            |> PanelRouter.update (
                                ClientPanel.acceptSettings
                                    { SettingsFixtures.defaults with
                                        provider_models = Map.ofList [ "openai", [ "gpt-5.4"; "gpt-5.1" ] ]
                                        model_choices = [ "gpt-5.4"; "gpt-5.1" ]
                                    }
                            )

                        for model in [ "gpt-5.1"; "custom-id" ] do
                            do!
                                inspect state (fun presentation token _ _ snapshot ->
                                    task {
                                        let key = PanelKeys.list PanelKind.ModelPicker ""
                                        do! shown presentation token "[x] Also save as default for new chats"
                                        do! shown presentation token "1. gpt-5.4 · ✓"
                                        do! presentation.TabToMetric(key, token)
                                        presentation.Push "\u001b[C"
                                        do! shown presentation token "‹ high ›"

                                        if model = "gpt-5.1" then
                                            presentation.Push "\u001b[B\r"
                                        else
                                            presentation.Push "\u001b[B\u001b[B\r"
                                            do! shown presentation token "Custom model ID"

                                            let custom = PanelKeys.entry PanelKind.ModelPicker FormField.CustomModel

                                            do! presentation.TabToMetric(custom, token)
                                            presentation.Push "\u0001\u000bcustom-id\r"

                                        let mutations effects =
                                            effects
                                            |> List.filter (function
                                                | ClientEffect.Send(Request.Settings(_,
                                                                                     SettingsRequest.AvailableModels _)) ->
                                                    false
                                                | _ -> true)

                                        let! applied =
                                            TestWait.Until(
                                                (fun () -> not ((mutations (snd (snapshot ()))).IsEmpty)),
                                                2000
                                            )

                                        Expect.isTrue applied "Enter issues the Session binding first"
                                        let pending, effects = snapshot ()

                                        let id, change =
                                            match mutations effects with
                                            | [ ClientEffect.Send(Request.Control(id,
                                                                                  ControlRequest.Bind("root", change))) ] ->
                                                id, change
                                            | _ -> failtestf "Expected only Bind alongside discovery, got %O" effects

                                        Expect.equal change.model (Some model) "Session binding model"
                                        let expectedEffort = if model = "gpt-5.1" then Some "high" else None

                                        Expect.equal
                                            change.reasoning_effort
                                            (Change.ofOverride (Some expectedEffort))
                                            "Session effort"

                                        let accepted, saves =
                                            ClientTransition.update
                                                0L
                                                (ClientEvent.Received(
                                                    ServerFrame.Reply(
                                                        HostReply.Accepted(
                                                            AdmissionKind.Control,
                                                            id,
                                                            "root",
                                                            "control-" + id,
                                                            0L
                                                        )
                                                    )
                                                ))
                                                pending


                                        match saves with
                                        | [ ClientEffect.Send(Request.Settings(_,
                                                                               SettingsRequest.Update(version, edits))) ] ->
                                            Expect.equal
                                                (SettingsRequest.Update(version, edits))
                                                (SettingsFixtures.update
                                                    SettingsFixtures.defaults
                                                    [
                                                        ConfigurationSection.Model(
                                                            Some
                                                                { SettingsFixtures.defaults.config.model.Value with
                                                                    model = model
                                                                    reasoning_effort = expectedEffort
                                                                }
                                                        )
                                                    ])
                                                "defaults saved after acceptance"
                                        | _ -> failtestf "Expected follow-up default save, got %O" saves

                                        Expect.isNone accepted.panel "Enter closes the model picker"
                                    })
                    }

                testCaseTask "Alerts keep recovered text with restore and copy actions"
                <| fun () ->
                    let initial = initial PanelKind.Notice

                    let draft =
                        {
                            surface = ActiveSurface.Session "draft"
                            editor = TextEditor("refused message")
                            attachments = []
                            admission = AdmissionState.Refused
                        }

                    let state =
                        { initial with
                            drafts = Map.ofList [ "request", PromptDraft.Recovered draft ]
                        }

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            do! shown presentation token "refused message"
                            do! shown presentation token "Restore to empty composer"
                            let scope = initial.panel.Value.keyScope
                            let! _ = presentation.WaitForBounds(scope.key "copy-recovered:request", token)
                            do! click presentation token (scope.key "restore-recovered:request")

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
                                    reasoning_effort = Some "high"
                                }
                            context =
                                {
                                    estimated_tokens = Some 12400L
                                    window_tokens = 200000L
                                }
                        }

                    let settings = SettingsFixtures.defaults

                    let defaults =
                        { settings with
                            saved =
                                Some
                                    { settings.saved.Value with
                                        kind = Galatea.App.Common.ProviderKind.OpenAi
                                        key_env = Some "TEST_KEY_ENV"
                                        base_url = "https://example.test/v1"
                                    }
                        }

                    let state =
                        { state with
                            sessions = state.sessions.Add(root.session, idle)
                            conversationDefaults = Some defaults
                        }
                        |> ClientConversations.change "draft" (fun view ->
                            { view with
                                gitBranchCache = Some(view.workdir, view.session, Some "topic")
                            })

                    inspect state (fun presentation token _ _ _ ->
                        task {
                            do! shown presentation token "12.4k / 200k tokens"

                            for label, value in
                                [
                                    "Title", "Report"
                                    "Session", "root"
                                    "Directory", "/report"
                                    "Git branch", "topic"
                                    "Connection", "connected"
                                    "Model", "fixture"
                                    "Reasoning effort", "high"
                                    "Default provider", "openai"
                                    "API key env", "TEST_KEY_ENV"
                                    "Base URL", "https://example.test/v1"
                                ] do
                                Expect.isTrue
                                    (presentation.Screen.Split('\n')
                                     |> Array.exists (fun row ->
                                         row.Contains(label, StringComparison.Ordinal)
                                         && row.Contains(value, StringComparison.Ordinal)))
                                    ("Status displays " + label)

                            for hidden in
                                [
                                    "Quit"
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
                                    "Reconnect"
                                ] do
                                Expect.isFalse (presentation.ScreenContains hidden) ("Status omits " + hidden)
                        })

                testCaseTask "Archived attention row opens a source view while Session details load"
                <| fun () ->
                    task {
                        let row =
                            TestJson.element (
                                TestJson.objectValue
                                    [
                                        "session", box ("root")
                                        "parent", box ("")
                                        "selector", box ("root")
                                        "title", box ("Report")
                                        "preview", box ("")
                                        "state", box ("closed")
                                        "priority", box (0)
                                        "activity", box ("Needs resolution: check")
                                        "last_activity", box (1)
                                        "workspace", box (WorkspaceSnapshot.Dir("/report", SnapshotAccess.ReadWrite))
                                    ]
                            )

                        let state = initial PanelKind.Hub

                        let state =
                            { state with
                                sessions = Map.empty
                                panel =
                                    Some
                                        { state.panel.Value with
                                            state =
                                                PanelPage.Hub
                                                    { HubModel.Empty with
                                                        focusedRow = Some(HubRowId.Session "root")
                                                        page =
                                                            Some(
                                                                "",
                                                                {
                                                                    entries = [ QueryResponseFixtures.entry row ]
                                                                    cursor = None
                                                                }
                                                            )
                                                    }
                                        }
                            }

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! presentation.TabToMetric("hub:list", token)
                                            presentation.Push "a"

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
                                                         | ClientEffect.Send(Request.GetSession(_, target)) ->
                                                             target = "root"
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
                                tokens_charged = 100L
                            }

                        let state =
                            let opened = initial PanelKind.Settings

                            { opened with
                                sessions = opened.sessions.Add(child.session, child)
                            }
                            |> ClientConversations.change "draft" (fun view ->
                                (view |> ConversationState.bind (child.session)))

                        let horizon =
                            BottomChrome.horizonSpans (TerminalTheme.createForBackground None) 100 0 state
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
                                            0L
                                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status))
                                            state
                                        |> fst

                                    do! replace status
                                    do! shown presentation token "Child charged tokens"
                                    do! shown presentation token "Root charged tokens"

                                    let rows =
                                        StatusPanel.sections (TerminalTheme.createForBackground None) status
                                        |> List.collect snd
                                        |> Map.ofList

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
                                (ConversationItems.put (
                                    { ClientConversations.item
                                          "input:prompt"
                                          ItemKind.User
                                          "You"
                                          "Original prompt"
                                          (ClientItemSource.Record 1L)
                                          ItemState.Included with
                                        record = Some(RecordId.create input)
                                    }
                                    |> ClientItem.metadata (
                                        Some
                                            { ItemMetadata.empty with
                                                starts_turn = Some true
                                            }
                                    )
                                ))

                        do!
                            inspect state (fun terminal token _ _ snapshot ->
                                task {
                                    do! shown terminal token "Restore a prior prompt to the composer"
                                    do! terminal.TabToMetric(state.panel.Value.keyScope.key "prompts", token)
                                    terminal.Push "\r"

                                    let! sent =
                                        TestWait.Until(
                                            (fun () ->
                                                snapshot ()
                                                |> snd
                                                |> List.exists (function
                                                    | ClientEffect.Send(Request.ReadHistory(_,
                                                                                            {
                                                                                                view = HistoryReadView.InputDraft draft
                                                                                            })) -> draft.value = input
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
                                        ({ ClientConversations.item
                                               ("input:" + id)
                                               ItemKind.User
                                               "You"
                                               ("Prompt " + id)
                                               (ClientItemSource.Record index)
                                               ItemState.Included with
                                            record = Some(RecordId.create id)
                                         }
                                         |> ClientItem.metadata (
                                             Some
                                                 { ItemMetadata.empty with
                                                     starts_turn = Some true
                                                 }
                                         ))
                                        view))

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    do! shown presentation token "0 subsequent turn(s)"
                                    do! presentation.TabToMetric(state.panel.Value.keyScope.key "prompts", token)

                                    Expect.stringContains
                                        (presentation.FocusedListItem |> Option.defaultValue "")
                                        "Prompt 3"
                                        "opens on the latest prompt"

                                    let screen = presentation.Screen

                                    Expect.isTrue
                                        (screen.IndexOf("Prompt 1", StringComparison.Ordinal) <
                                            screen.IndexOf("Prompt 3", StringComparison.Ordinal))
                                        "older prompts are above newer prompts"

                                    presentation.Push "\u001b[A"
                                    do! shown presentation token "1 subsequent turn(s)"
                                    presentation.Push "\u001b[D"
                                    do! shown presentation token "2 subsequent turn(s)"
                                    presentation.Push "\u001b[C"
                                    do! shown presentation token "1 subsequent turn(s)"
                                    presentation.Push "\u001b[B"
                                    do! shown presentation token "0 subsequent turn(s)"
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
                                                state = SessionRunState.Waiting
                                            }))
                                records =
                                    Map.ofList
                                        [
                                            "root",
                                            SessionRecords.addTasks
                                                [
                                                    HistoryResponseFixtures.task
                                                        "root"
                                                        "approval-call"
                                                        "approval-call"
                                                        "check"
                                                        TaskRunState.Waiting
                                                ]
                                                SessionRecords.empty
                                        ]
                            }
                            |> ClientActions.actOpenCall "task/approval-call"
                            |> fst

                        do!
                            inspect state (fun presentation token _ replace _ ->
                                task {
                                    return!
                                        task {
                                            do! absent presentation token "The task outcome is unknown"
                                            do! shown presentation token TranscriptPresentation.awaitingApproval
                                            do! absent presentation token "Resolution evidence"
                                            do! absent presentation token "Mark failed"

                                            let unknown =
                                                { state with
                                                    records =
                                                        Map.ofList
                                                            [
                                                                "root",
                                                                SessionRecords.addTasks
                                                                    [
                                                                        HistoryResponseFixtures.task
                                                                            "root"
                                                                            "approval-call"
                                                                            "approval-call"
                                                                            "check"
                                                                            (TaskRunState.Done(
                                                                                HistoryResponseFixtures.outcome
                                                                                    OutcomeKind.Unknown
                                                                                    "unobserved"
                                                                            ))
                                                                    ]
                                                                    SessionRecords.empty
                                                            ]
                                                }

                                            do! replace unknown
                                            do! shown presentation token "The task outcome is unknown"

                                            let settled =
                                                { state with
                                                    records =
                                                        Map.ofList
                                                            [
                                                                "root",
                                                                SessionRecords.addTasks
                                                                    [
                                                                        HistoryResponseFixtures.task
                                                                            "root"
                                                                            "approval-call"
                                                                            "approval-call"
                                                                            "check"
                                                                            (TaskRunState.Done(
                                                                                HistoryResponseFixtures.outcome
                                                                                    OutcomeKind.Returned
                                                                                    "done"
                                                                            ))
                                                                    ]
                                                                    SessionRecords.empty
                                                            ]
                                                }

                                            do! replace settled
                                            do! absent presentation token "The task outcome is unknown"
                                            return! absent presentation token "Mark failed"
                                        }
                                })

                    }
            ]
    ]


let private profileNames (panel: ClientPanel) =
    match panel.state with
    | PanelPage.Profiles local -> local.names
    | _ -> failtest "Expected Profiles"

let private profileMode (panel: ClientPanel) =
    match panel.state with
    | PanelPage.ProfileDetail local -> local.mode
    | _ -> failtest "Expected Profile detail"


module private PanelInteraction =

    open System
    open System.Collections.Generic
    open Expecto
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui
    open Galatea.TestSupport

    open Galatea.App.ClientPanelTestFixture

    let tests =
        testList
            "tools and profiles interaction/unit"
            [
                for key in [ "Space"; "Enter" ] do
                    testCase ("Tools " + key + " toggles selected tool")
                    <| fun () ->
                        expectAction
                            key
                            (PanelKeys.list PanelKind.Tools "capabilities")
                            (ClientAction.ToggleTool "read")
                            (tools ())
                testCase "Tools r refreshes and m loads more"
                <| fun () ->
                    let key = PanelKeys.list PanelKind.Tools "capabilities"
                    expectAction "r" key ClientAction.SearchCapabilities (tools ())
                    expectAction "m" key (ClientAction.RefreshCapabilities("", Some "more")) (tools ())
                for key, expected in
                    [
                        "Enter", DetailAction.OpenProfile "reviewer"
                        "n", DetailAction.NewProfile
                        "s", DetailAction.StartProfileNamed("reviewer", false)
                        "w", DetailAction.StartProfileNamed("reviewer", true)
                        "d", DetailAction.ConfirmProfileDeleteNamed "reviewer"
                    ] do
                    testCase ("Profiles " + key + " acts on selected profile")
                    <| fun () ->
                        let state = profiles ()

                        Expect.equal
                            state.focusOrigin.key
                            (Some(state.panel.Value.keyScope.key (main PanelKind.Profiles)))
                            "profile list first"

                        expectAction key (main PanelKind.Profiles) (ClientAction.Detail expected) state
                        let next, _ = invoke key (main PanelKind.Profiles) state

                        match key with
                        | "s" ->
                            Expect.equal
                                (ClientState.conversation next).setup.profile
                                (Some "reviewer")
                                "starts draft with profile"
                        | "w" ->
                            Expect.equal next.panel.Value.name PanelKind.PathPicker "opens folder picker"

                            let picked =
                                let picker =
                                    match next.panel.Value.state with
                                    | PanelPage.PathPicker value -> value
                                    | _ -> failtest "picker"

                                let id, _, _ = picker.reading.Value

                                ClientTransition.update
                                    0L
                                    (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected "/chosen")))
                                    next
                                |> fst

                            Expect.equal
                                (ClientState.conversation picked).setup.profile
                                (Some "reviewer")
                                "folder retains profile binding"

                            Expect.equal (ClientState.conversation picked).workdir "/chosen" "chosen folder used"
                        | "d" ->
                            Expect.equal
                                next.panel.Value.state
                                (PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.ConfirmDelete "reviewer")))
                                "direct confirmation"
                        | _ -> ()
                testCase "profile delete cancellation restores its exact list or edited form"
                <| fun () ->
                    let listed = profiles ()

                    let confirmed =
                        listed
                        |> apply (ClientAction.Detail(DetailAction.ConfirmProfileDeleteNamed "reviewer"))

                    let cancelled = confirmed |> apply ClientAction.Escape

                    Expect.equal
                        cancelled.panel.Value.scope
                        listed.panel.Value.scope
                        "direct confirmation returns to list"

                    let edited =
                        listed
                        |> PanelRouter.openPanel (
                            PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Edit("reviewer", None)))
                        )
                        |> set (FormField.Detail(ConfigFieldId.Profile ProfileField.DisplayName)) "Unsaved name"

                    let confirmed =
                        edited |> apply (ClientAction.Detail DetailAction.ConfirmProfileDelete)

                    let cancelled = confirmed |> apply ClientAction.Escape

                    Expect.equal
                        cancelled.panel.Value.scope
                        edited.panel.Value.scope
                        "editor confirmation returns to same form"

                    Expect.equal
                        (ClientEditors.pageText
                            cancelled.panel.Value
                            (FormField.Detail(ConfigFieldId.Profile ProfileField.DisplayName))
                            "")
                        "Unsaved name"
                        "unsaved form preserved"

                    for confirmed in
                        [
                            confirmed
                            listed
                            |> apply (ClientAction.Detail(DetailAction.ConfirmProfileDeleteNamed "reviewer"))
                        ] do
                        let deleting, effects =
                            act (ClientAction.Detail DetailAction.DeleteProfile) confirmed

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Profile(id, ProfileRequest.Delete "reviewer")) -> Some id
                                | _ -> None)

                        let deleted =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(HostReply.Profile(id, ProfileReply.Deleted "reviewer"))
                                ))
                                deleting
                            |> fst

                        Expect.equal (profileNames deleted.panel.Value) [] "successful deletion returns to updated list"
                testCase "Profiles keybar keeps Esc close visible at 84x24"
                <| fun () ->
                    let screen, _ = frame 84 24 ignore (profiles ())

                    Expect.stringContains
                        screen
                        "↑↓ · Enter edit · n new · s start · w folder · d del · / filter"
                        "all profile shortcuts fit on one row"
                testCase "empty Profiles keeps initial list focus and n opens New profile"
                <| fun () ->
                    let state = profiles () |> panelState (PanelPage.Profiles(ProfilesModel.Create []))
                    let screen, _ = frame 110 40 ignore state
                    Expect.stringContains screen "No profiles saved yet." "empty state"

                    let focused = resolveFocused state

                    Expect.equal
                        focused.focusOrigin.key
                        (Some(focused.panel.Value.keyScope.key (main PanelKind.Profiles)))
                        "empty list is focusable"

                    let created, _ = routeFocused "n" state

                    Expect.equal (profileMode created.panel.Value) ProfileDetail.New "n creates"
                testCase "Profiles n stays scoped to its list target"
                <| fun () ->
                    let empty = profiles () |> panelState (PanelPage.Profiles(ProfilesModel.Create []))
                    let scroll = routeFocused "Shift+Tab" empty |> fst

                    Expect.equal
                        scroll.focusOrigin.key
                        (Some(empty.panel.Value.keyScope.key "scroll"))
                        "keyboard reaches scroll body"

                    let unchanged, effects = routeFocused "n" scroll
                    Expect.equal unchanged.panel scroll.panel "scroll body has no profile shortcut"
                    Expect.isEmpty effects "non-list n emits nothing"
                for covered in [ false; true ] do
                    testCase (sprintf "delayed profile delete after Escape removes matching editors covered=%b" covered)
                    <| fun () ->
                        let edited =
                            profiles ()
                            |> PanelRouter.openPanel (
                                PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Edit("reviewer", None)))
                            )
                            |> set (FormField.Detail(ConfigFieldId.Profile ProfileField.DisplayName)) "Unsaved"

                        let confirmation =
                            edited |> apply (ClientAction.Detail DetailAction.ConfirmProfileDelete)

                        let deleting, effects =
                            confirmation |> routeFocused "Left" |> fst |> routeFocused "Enter"

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Profile(id, ProfileRequest.Delete "reviewer")) -> Some id
                                | _ -> None)

                        let escaped = routeFocused "Esc" deleting |> fst

                        Expect.equal
                            escaped.panel.Value.state
                            edited.panel.Value.state
                            "Escape uncovers editor before reply"

                        let waiting =
                            if covered then
                                escaped |> openPanel PanelKind.Notice
                            else
                                escaped

                        let deleted, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(HostReply.Profile(id, ProfileReply.Deleted "reviewer"))
                                ))
                                waiting

                        Expect.isFalse
                            (PanelRouter.exists
                                (fun panel ->
                                    match panel.state with
                                    | PanelPage.ProfileDetail {
                                                                  mode = ProfileDetail.Edit("reviewer", _)
                                                              } -> true
                                    | _ -> false)
                                deleted)
                            "no active or covered editor can recreate the profile"

                        let listed =
                            if covered then
                                routeFocused "Esc" deleted |> fst
                            else
                                deleted

                        Expect.equal (profileNames listed.panel.Value) [] "returns to cleaned list"

                        let _, effects = routeFocused "Ctrl+S" listed
                        Expect.isEmpty effects "Save after the late reply cannot recreate the profile"
                testCase "delayed Tools refresh preserves active filter focus and r m remain text"
                <| fun () ->
                    let refreshing, effects = routeFocused "r" (tools ())

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Settings(id, SettingsRequest.Capabilities _)) -> Some id
                            | _ -> None)

                    let filtering = routeFocused "/" refreshing |> fst

                    let replied, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    HostReply.Capabilities(
                                        id,
                                        {
                                            session_id = Some "root"
                                            entries = (ClientState.conversation refreshing).capabilities.Value.entries
                                            cursor = Some "more"
                                            inherited_tools = None
                                        }
                                    )
                                )
                            ))
                            filtering

                    Expect.isEmpty effects "reply only updates the checklist"

                    Expect.equal
                        replied.focusOrigin.key
                        (Some(
                            replied.panel.Value.keyScope.key (PanelKeys.entry PanelKind.Tools FormField.CapabilityQuery)
                        ))
                        "reply leaves filter focused"

                    let typed, effects = typeFocused "rm" replied
                    Expect.isEmpty effects "typing r m never refreshes or pages"

                    Expect.equal
                        (ClientEditors.pageText typed.panel.Value FormField.CapabilityQuery "")
                        "rm"
                        "filter receives both letters"
                for loading in [ false; true ] do
                    testCase (sprintf "Profiles loading=%b routes its first n through the focused list" loading)
                    <| fun () ->
                        let state =
                            if loading then
                                initial () |> openPanel PanelKind.Profiles
                            else
                                profiles () |> panelState (PanelPage.Profiles(ProfilesModel.Create []))

                        let focused = resolveFocused state

                        Expect.equal
                            focused.focusOrigin.key
                            (Some(focused.panel.Value.keyScope.key (main PanelKind.Profiles)))
                            "list owns initial focus"

                        let _, tree = frame 110 40 ignore focused

                        find (PanelKeys.button PanelKind.Profiles "detail:new") tree |> ignore

                        let created, effects = routeFocused "n" focused

                        Expect.equal (profileMode created.panel.Value) ProfileDetail.New "n opens form"

                        Expect.isEmpty effects "opening the form sends no mutation"

                        if loading then
                            let replied, _ =
                                ClientTransition.update
                                    0L
                                    (ClientEvent.Received(
                                        ServerFrame.Reply(
                                            HostReply.Profile(
                                                state.panel.Value.request.Value,
                                                ProfileReply.Listed [ "late" ]
                                            )
                                        )
                                    ))
                                    created

                            Expect.equal replied.panel created.panel "late list reply preserves the new form"

                            Expect.isTrue
                                (PanelRouter.exists
                                    (fun panel ->
                                        match panel.state with
                                        | PanelPage.Profiles { names = [ "late" ] } -> true
                                        | _ -> false)
                                    replied)
                                "covered list receives its reply"

                for kind, create, field, letters, emptyNote in
                    [
                        PanelKind.Profiles,
                        (fun () ->
                            profiles ()
                            |> panelState (PanelPage.Profiles(ProfilesModel.Create [ "reviewer"; "nswd" ]))),
                        FormField.ProfileFilter,
                        "nswd",
                        "No matching profiles."
                    ] do
                    for activate in [ "/"; "Up" ] do
                        for accept in [ "Enter"; "Down" ] do
                            testCase (
                                sprintf
                                    "%O %s filter consumes shortcut letters and %s returns to its list"
                                    kind
                                    activate
                                    accept
                            )
                            <| fun () ->
                                let state = create () |> resolveFocused
                                let screen, tree = frame 110 40 ignore state
                                Expect.stringContains screen "2 items" "heading counts loaded entries"
                                let row = (find (main kind) tree).Bounds.Y
                                let filtering, effects = routeFocused activate state
                                Expect.isEmpty effects "filter opens locally"

                                Expect.equal
                                    filtering.focusOrigin.key
                                    (Some(filtering.panel.Value.keyScope.key (PanelKeys.entry kind field)))
                                    "filter receives focus"

                                let filtered, effects = typeFocused letters filtering
                                Expect.isEmpty effects "shortcut letters emit no requests"

                                Expect.equal
                                    filtered.panel.Value.scope
                                    state.panel.Value.scope
                                    "no list operation opens a form"

                                Expect.equal
                                    (ClientEditors.pageText filtered.panel.Value field "")
                                    letters
                                    "all letters insert text"

                                let screen, tree = frame 110 40 ignore filtered
                                Expect.stringContains screen "(1/2)" "heading counts matches"
                                Expect.equal (find (main kind) tree).Bounds.Y row "filter does not move rows"
                                let accepted, effects = routeFocused accept filtered
                                Expect.isEmpty effects "local filter acceptance sends no request"

                                Expect.equal
                                    accepted.focusOrigin.key
                                    (Some(accepted.panel.Value.keyScope.key (main kind)))
                                    "returns to list"

                                let cleared, _ = routeFocused "Esc" accepted

                                Expect.equal
                                    (ClientEditors.pageText cleared.panel.Value field "")
                                    ""
                                    "first Escape clears"

                                Expect.equal
                                    cleared.focusOrigin.key
                                    (Some(cleared.panel.Value.keyScope.key (main kind)))
                                    "clear restores list focus"

                                Expect.isNone (routeFocused "Esc" cleared |> fst).panel "second Escape closes"

                                let unmatched = typeFocused "unmatched" filtering |> fst
                                let screen, _ = frame 110 40 ignore unmatched
                                Expect.stringContains screen emptyNote "filtered empty note is specific"
                                Expect.stringContains screen "(0/2)" "zero matches retain total"
            ]


let tests =
    testList "client control panels" (existingTests @ [ PanelInteraction.tests ])
