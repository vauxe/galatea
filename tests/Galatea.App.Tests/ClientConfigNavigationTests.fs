module Galatea.App.ClientConfigNavigationTests

open Galatea.Core
open System
open System.Collections.Generic
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.App.Common
open Galatea.Terminal
open Galatea.Tui
open Galatea.TestSupport

open Galatea.App.ClientTestFixture
open Galatea.App.ClientTestFixture.Config


let private choice action (state: ClientSnapshot) =
    act (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.ChoicePicker action)) state

let private listed levels slug name =
    SettingsFixtures.availableModel slug name (Some levels) None

let private complete provider models effects state =
    let id =
        requests effects
        |> List.pick (function
            | Request.Settings(id, SettingsRequest.AvailableModels(Some name)) when name.value = provider -> Some id
            | _ -> None)

    receive
        (ServerFrame.Reply(
            id,
            HostReply.AvailableModels(
                {
                    provider = Some provider
                    models = models
                }
            )
        ))
        state
    |> fst

let private withProvider provider dto catalog =
    { settings with
        config =
            { settings.config with
                providers = Some(settings.config.providers.Value.Add(provider, dto))
            }
        provider_models = catalog
    }

let tests =
    testList
        "config navigation/unit"
        [
            testList
                "config"
                [
                    testCase "Config and its detail menus show one Escape hint"
                    <| fun () ->
                        let state = config ()

                        let menus =
                            [
                                SettingsDetail.Collection SettingsCollection.Providers, "↑↓ move · Enter open"
                                SettingsDetail.SessionProfile [ "reviewer" ], "↑↓ select · Enter open"
                            ]

                        let picker = state |> openPicker

                        for panel, keycap, hint in
                            [
                                state, "[Esc Close]", ""
                                for target, hint in menus do
                                    let menu =
                                        PanelRouter.openPanel
                                            (PanelPage.SettingsDetail(ConfigDetailModel.Create(target, None)))
                                            state

                                    menu, "[Esc Back]", hint
                                detail (SettingsDetail.Provider None) state, "[Esc Back]", "↑↓ field"
                                detail SettingsDetail.Instructions state, "[Esc Back]", "Enter newline"
                                picker, "[Esc Back]", "Enter"
                                setField FormField.ModelFilter "echo" picker, "[Esc Clear filter]", "Enter"
                            ] do
                            let screen, _ = frame 110 40 ignore panel

                            if hint <> "" then
                                Expect.stringContains screen hint "navigation hint"

                            Expect.stringContains screen keycap "the keybar owns Escape"

                            let escapeTokens = System.Text.RegularExpressions.Regex.Matches(screen, @"\bEsc\b")
                            Expect.equal escapeTokens.Count 1 "Escape appears only in the keycap"

                    testCase "Config groups the settings in order"
                    <| fun () ->
                        let state =
                            config ()
                            |> ClientConversations.change
                                "draft"
                                (ConversationState.editDraft (fun draft ->
                                    { draft with
                                        setup.model = Some "gpt-6.2-astra"
                                    }))

                        Expect.equal
                            state.focusOrigin.key
                            (Some(state.panel.Value.ControlKey(listKey)))
                            "list owns initial focus"

                        let spec = list state

                        let labels =
                            spec.Items
                            |> Seq.map (fun row -> row.Split("  ", StringSplitOptions.None)[0])
                            |> Seq.toList

                        Expect.equal
                            labels
                            [
                                "Session"
                                "Model"
                                "Reasoning effort"
                                "Permission mode"
                                "Escalation policy"
                                "Working directory"
                                "Allowed tools"
                                "Token budget"
                                "Profile"
                                "Instructions"
                                "Raw prompt"
                                ""
                                "Setup"
                                "Configure provider & model"
                                ""
                                "Providers & extensions"
                                "Providers"
                                "Classifier model"
                                "Permission rules"
                                "Allow unsandboxed"
                                "Shell pass_env"
                                "MCP mounts"
                                "Lifecycle hooks"
                                ""
                                "Client"
                                "Theme"
                                "Backdrop dim"
                                "Avatar model"
                                "Companion"
                                "Companion display"
                                "Companion color"
                                "Companion emotes"
                                "Notifications"
                            ]
                            "Config rows and order"

                        Expect.isNone state.panel.Value.settingField "no inline editor"

                        let palette = TerminalTheme.createForBackground None

                        for label, expected in
                            [
                                "Reasoning effort",
                                ListRangeStyle.Value(TerminalTheme.reasoningEffortStyle palette "medium")
                                "Permission mode", ListRangeStyle.SecondaryAccent
                                "Theme", ListRangeStyle.SecondaryAccent
                                "Notifications", ListRangeStyle.SecondaryAccent
                            ] do
                            let index = List.findIndex ((=) label) labels
                            let column, length, tone = List.exactlyOne spec.StyledRanges[index]
                            let value = spec.Items[index][column..]
                            Expect.stringStarts value "‹ " "choice opens with a left marker"
                            Expect.isTrue (value.EndsWith " ›") "choice closes with a right marker"
                            Expect.equal length value.Length "the range covers the full choice"
                            Expect.equal tone expected label
                    testCase "filter activation stays on the top rule and Escape clears before closing"
                    <| fun () ->
                        let state = config ()
                        let screen, baseline = frame 84 24 ignore state
                        Expect.stringContains screen "◇ Config · " "idle top rule names Config"
                        let actions = ResizeArray<ClientAction>()
                        let _, tree = frame 84 24 actions.Add state
                        press "/" (find listKey tree)
                        let active = actions |> Seq.fold (fun state action -> apply action state) state

                        Expect.equal
                            active.focusOrigin.key
                            (Some(active.panel.Value.ControlKey(filterKey)))
                            "slash activates filter"

                        let screen, tree = frame 84 24 ignore active
                        Expect.stringContains screen "◇ Config · ⌕ " "editing top rule still names Config"

                        Expect.equal
                            (find filterKey tree).Bounds.Y
                            (find "inspector.sheet" baseline).Bounds.Y
                            "editor lives on rule"

                        Expect.equal (find listKey tree).Bounds.Y (find listKey baseline).Bounds.Y "list never shifts"
                        Expect.stringContains screen "[Esc Clear filter]" "active empty filter is visible"
                        let filtered = setField FormField.SettingsFilter "model" active
                        let screen, _ = frame 84 24 ignore filtered

                        let total =
                            (list state).Items.Length
                            - (list state).SectionHeaders.Count
                            - (list state).Dividers.Count

                        let matched =
                            (list filtered).Items.Length
                            - (list filtered).SectionHeaders.Count
                            - (list filtered).Dividers.Count

                        Expect.stringContains screen (sprintf "(%d/%d)" matched total) "live matched and total counts"

                        let keybar =
                            screen.Split('\n') |> Array.find (fun row -> row.Contains "[Esc Clear filter]")

                        Expect.isTrue (keybar.EndsWith "[Esc Clear filter]") "the keybar owns the clear target"
                        let cleared = apply ClientAction.Escape filtered
                        Expect.equal (ClientState.pageText FormField.SettingsFilter "" cleared) "" "Escape clears query"

                        Expect.equal
                            cleared.focusOrigin.key
                            (Some(cleared.panel.Value.ControlKey(listKey)))
                            "Escape restores list"

                        Expect.isNone (apply ClientAction.Escape cleared).panel "next Escape closes Config"

                        let empty =
                            config ()
                            |> apply (ClientAction.FocusPanelFilter FormField.SettingsFilter)
                            |> apply ClientAction.Escape

                        Expect.equal
                            empty.focusOrigin.key
                            (Some(empty.panel.Value.ControlKey(listKey)))
                            "empty active filter also exits"
                    testCase "the Config filter keeps its title and query at 24 columns"
                    <| fun () ->
                        let state =
                            config ()
                            |> apply (ClientAction.FocusPanelFilter FormField.SettingsFilter)
                            |> setField FormField.SettingsFilter "backdrop"

                        let actions = ResizeArray<ClientAction>()
                        let screen, tree = frame 24 24 actions.Add state
                        let editor = find filterKey tree

                        let expectHeading (screen: string) =
                            let row = screen.Split('\n')[editor.Bounds.Y]
                            Expect.stringContains row "◇ Config" "Config stays visible"
                            Expect.stringContains row "⌕ backdrop" "the prompt and typed query fit together"

                        expectHeading screen

                        for key in [ "Enter"; "Down" ] do
                            actions.Clear()
                            press key editor
                            let focused = actions |> Seq.fold (fun state action -> apply action state) state

                            Expect.equal
                                focused.focusOrigin.key
                                (Some(focused.panel.Value.ControlKey(listKey)))
                                "focus returns to the list"

                            let screen, _ = frame 24 24 ignore focused
                            expectHeading screen
                    testCase "returning to an empty filter still focuses SettingsFields"
                    <| fun () ->
                        let state = config () |> setField FormField.SettingsFilter "no rows match"

                        let returned =
                            state |> detail SettingsDetail.Instructions |> apply ClientAction.Escape

                        Expect.equal
                            returned.focusOrigin.key
                            (Some(returned.panel.Value.ControlKey(listKey)))
                            "list focus is restored"

                        let actions = ResizeArray<ClientAction>()
                        let screen, tree = frame 84 24 actions.Add returned
                        let target = find listKey tree
                        Expect.isTrue (UiLayout.isFocusable target.Element) "empty result remains focusable"
                        Expect.stringContains screen "No matching items." "empty result is explicit"
                        press "/" target

                        Expect.contains
                            (actions |> Seq.toList |> List.collect actionsOnly)
                            (ClientAction.FocusPanelFilter FormField.SettingsFilter)
                            "filter remains reachable"
                    testCase "Up at the first selectable row activates filter"
                    <| fun () ->
                        let actions = ResizeArray<ClientAction>()
                        let _, tree = frame 84 24 actions.Add (config ())
                        press "Up" (find listKey tree)

                        Expect.contains
                            (actions |> Seq.toList |> List.collect actionsOnly)
                            (ClientAction.FocusPanelFilter FormField.SettingsFilter)
                            "Up reaches filter"
                    for key, expected in
                        [
                            "Left", PermissionMode.Bypass
                            "Right", PermissionMode.Plan
                            "Space", PermissionMode.Plan
                        ] do
                        testCase ("permission step " + key)
                        <| fun () ->
                            let state =
                                config () |> select (FormField.SettingsRow SettingsRowId.PermissionMode).key

                            let actions = ResizeArray<ClientAction>()
                            let _, tree = frame 110 40 actions.Add state
                            press key (find listKey tree)

                            let next, effects =
                                actions
                                |> Seq.fold
                                    (fun (state, effects) action ->
                                        let next, emitted = act action state in next, effects @ emitted)
                                    (state, [])

                            let _, version, sections = defaultSave effects
                            Expect.equal version settings.version "uses the loaded configuration version"

                            Expect.equal
                                sections
                                [
                                    ConfigurationSection.Permissions(
                                        Some
                                            { PermissionsDto.empty with
                                                mode = Some expected
                                            }
                                    )
                                ]
                                "the key also saves the global permission mode"

                            Expect.equal
                                (ClientState.conversation next).setup.permission_mode
                                (Some expected)
                                "session mode stepped"

                    testCase "raw prompt choices respect direction when inheriting a profile"
                    <| fun () ->
                        let state =
                            config ()
                            |> ClientConversations.change "draft" (fun view ->
                                (view
                                 |> ConversationState.setup (
                                     { view.setup with
                                         profile = Some "reviewer"
                                         raw_prompt = None
                                     }
                                 )))

                        for key, expected in [ "Left", Some false; "Right", Some true; "Space", Some true ] do
                            let actions = ResizeArray<ClientAction>()

                            let selected =
                                select (FormField.SettingsRow SettingsRowId.SessionRawPrompt).key state

                            let _, tree = frame 110 40 actions.Add selected
                            press key (find listKey tree)
                            let changed = actions |> Seq.fold (fun state action -> apply action state) selected

                            Expect.equal
                                (ClientState.conversation changed).setup.raw_prompt
                                expected
                                (key + " follows the choice direction")
                    testCase "created profile, raw prompt and instructions remain read-only"
                    <| fun () ->
                        let state =
                            session ()
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured settings

                        for id in
                            [
                                SettingsRowId.SessionProfile
                                SettingsRowId.SessionRawPrompt
                                SettingsRowId.SessionInstructions
                            ] do
                            let actions = ResizeArray<ClientAction>()
                            let state = select (FormField.SettingsRow id).key state
                            let _, tree = frame 110 40 actions.Add state

                            for key in [ "Enter"; "Space"; "Left"; "Right" ] do
                                press key (find listKey tree)

                            Expect.isEmpty actions "read-only rows have no actions"
                    testCase "General Model opens the same picker and restores the retained Config list"
                    <| fun () ->
                        let selected = (FormField.Session SettingField.Model).key

                        let state =
                            config () |> setField FormField.SettingsFilter "model" |> select selected

                        let actions = ResizeArray<ClientAction>()
                        let _, tree = frame 110 40 actions.Add state
                        press "Enter" (find listKey tree)

                        Expect.contains
                            (actions |> Seq.toList |> List.collect actionsOnly)
                            ClientAction.OpenModelSettings
                            "the Config row uses the shared picker"

                        let picker = actions |> Seq.fold (fun state action -> apply action state) state
                        let returned = apply ClientAction.Escape picker
                        Expect.equal returned.panel.Value.scope state.panel.Value.scope "covered origin retained"

                        Expect.equal
                            (ClientState.pageText FormField.SettingsFilter "" returned)
                            "model"
                            "query retained"

                        Expect.equal
                            (ClientTestFixture.Config.settingsSelection returned.panel.Value)
                            (ClientTestFixture.Config.settingsSelection state.panel.Value)
                            "selection retained"

                        Expect.equal
                            returned.focusOrigin.key
                            (Some(returned.panel.Value.ControlKey(listKey)))
                            "list focus restored"
                    for loaded, limit, expected in
                        [ false, None, "Unavailable"; true, None, "No limit"; true, Some 123L, "123" ] do
                        testCase (sprintf "child budget root loaded=%b limit=%O displays %s" loaded limit expected)
                        <| fun () ->
                            let child =
                                { QueryResponseFixtures.snapshot "child" with
                                    root = "absent-root"
                                    parent = Some "absent-root"
                                }

                            let state = withSession child

                            let state =
                                if loaded then
                                    receive
                                        (ServerFrame.Event(
                                            HostEvent.Session
                                                { QueryResponseFixtures.snapshot child.root with
                                                    root = child.root
                                                    parent = None
                                                    budget_limit = limit
                                                }
                                        ))
                                        state
                                    |> fst
                                else
                                    state

                            let state =
                                state
                                |> apply (ClientAction.OpenPanel PanelKind.Settings)
                                |> QueryResponseFixtures.configured settings
                                |> setField FormField.SettingsFilter "Token budget"

                            let screen, _ = frame 84 24 ignore state

                            let budget =
                                screen.Split '\n'
                                |> Array.find (fun row -> row.Contains "Token budget" && not (row.Contains "◇"))

                            Expect.stringContains budget expected "loaded, unlimited and unavailable remain distinct"

                            if not loaded then
                                Expect.isFalse (budget.Contains "No limit") "unknown budget is never unlimited"
                                let spec = list state
                                let index = spec.Items |> Seq.findIndex (fun row -> row.Contains "Token budget")

                                Expect.equal
                                    (spec.StyledRanges[index] |> List.map (fun (_, _, style) -> style))
                                    [ ListRangeStyle.Muted ]
                                    "unavailable value is muted"
                    testCase "a closed child can visit its open root from the Token budget row"
                    <| fun () ->
                        let root =
                            { QueryResponseFixtures.snapshot "root" with
                                budget_limit = Some 123L
                            }

                        let child =
                            { QueryResponseFixtures.snapshot "child" with
                                parent = Some root.session
                                root = root.session
                                state = SessionRunState.Closed
                            }

                        let state =
                            withSession child
                            |> receive (ServerFrame.Event(HostEvent.Session root))
                            |> fst
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> setField FormField.SettingsFilter "Token budget"
                            |> select FormField.TokenBudget.key

                        let actions = ResizeArray<ClientAction>()
                        let _, tree = frame 84 24 actions.Add state
                        press "Enter" (find listKey tree)
                        let visited = actions |> Seq.fold (fun state action -> apply action state) state
                        Expect.equal visited.selected root.session "activation visits the root"
                        Expect.equal visited.panel.Value.name PanelKind.Settings "the root opens in Config"
                    for value, expected in [ "123", 123L; "", 0L; "0", 0L ] do
                        testCase (sprintf "compact Token budget saves %O" value)
                        <| fun () ->
                            let root =
                                { QueryResponseFixtures.snapshot "root" with
                                    root = "root"
                                    parent = None
                                    state = SessionRunState.Idle
                                }

                            let state =
                                withSession root
                                |> apply (ClientAction.OpenPanel PanelKind.Settings)
                                |> QueryResponseFixtures.configured settings
                                |> detail SettingsDetail.TokenBudget

                            let saved, effects =
                                state
                                |> setField (field ConfigFieldId.TokenBudget) value
                                |> act (ClientAction.Detail DetailAction.Save)

                            Expect.contains
                                (requests effects
                                 |> List.map (function
                                     | Request.Control(_, control) -> Some control
                                     | _ -> None))
                                (Some(ControlRequest.Budget("root", expected)))
                                "Budget semantics"

                            Expect.equal saved.panel.Value.name PanelKind.Settings "returns to Config"

                            Expect.equal
                                saved.focusOrigin.key
                                (Some(saved.panel.Value.ControlKey(listKey)))
                                "returns to list"
                    for value in [ "-1"; "bad"; "9223372036854775808" ] do
                        testCase ("budget rejects " + value)
                        <| fun () ->
                            let root =
                                { QueryResponseFixtures.snapshot "root" with
                                    root = "root"
                                    parent = None
                                    state = SessionRunState.Idle
                                }

                            let state =
                                withSession root
                                |> apply (ClientAction.OpenPanel PanelKind.Settings)
                                |> QueryResponseFixtures.configured settings
                                |> detail SettingsDetail.TokenBudget
                                |> setField (field ConfigFieldId.TokenBudget) value

                            let refused, effects = act (ClientAction.Detail DetailAction.Save) state
                            Expect.isEmpty effects "invalid budget never sends"
                            Expect.equal refused.panel.Value.name PanelKind.SettingsDetail "keeps editable text"
                            Expect.stringContains refused.notice.Value "nonnegative integer" "clear refusal"
                ]
            testList
                "model picker"
                [
                    testCase "default-save uncertainty survives reconnect until dismissal or a successful model save"
                    <| fun () ->
                        let pending, effects = config () |> openPicker |> act choose

                        let id, _, _ = defaultSave effects
                        let disconnected, _ = update (ClientEvent.Disconnected "transport lost") pending
                        Expect.isFalse (disconnected.pending.ContainsKey id) "uncertain write is retired"
                        let reconnected, _ = update ClientEvent.Reconnected disconnected

                        let warning =
                            "Applied to this chat; saving global default was unconfirmed after disconnect."

                        Expect.equal
                            reconnected.notice
                            (Some warning)
                            "persistent partial success outlives connection notice"

                        Expect.equal
                            (QueryResponseFixtures.model reconnected)
                            (Some "next")
                            "draft keeps selected model"

                        let screen, _ = frame 110 40 ignore reconnected
                        Expect.stringContains screen warning "Config still surfaces uncertainty"
                        let alerts = apply (ClientAction.OpenPanel PanelKind.Notice) reconnected
                        let screen, _ = frame 110 40 ignore alerts
                        Expect.stringContains screen warning "Alerts retain uncertainty"

                        let dismissed = apply ClientAction.DismissNotice reconnected

                        Expect.isTrue
                            dismissed.feedback.conditions[(FeedbackOwner.ChatDefaultSave DefaultSaveSection.Model)]
                                .dismissed
                            "explicit dismissal"

                        let retry, effects = reconnected |> openPicker |> act choose

                        Expect.equal retry.notice (Some warning) "starting another save does not erase uncertainty"
                        let retryId, _, _ = defaultSave effects

                        let saved, _ =
                            receive
                                (ServerFrame.Reply(retryId, HostReply.Settings({ settings with version = "saved" })))
                                retry

                        Expect.isFalse
                            (saved.feedback.conditions.ContainsKey(
                                FeedbackOwner.ChatDefaultSave DefaultSaveSection.Model
                            ))
                            "confirmed save supersedes warning"
                    testCase "late bind success and default failure remain visible in another chat's Config"
                    <| fun () ->
                        let pending, effects = session () |> openPicker |> act choose

                        let bindId, _ = binding effects

                        let other, _ =
                            receive
                                (ServerFrame.Event(HostEvent.Session(QueryResponseFixtures.snapshot "other")))
                                pending

                        let other =
                            other
                            |> apply (ClientAction.SelectSession "other")
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured settings

                        let bound, effects =
                            receive
                                (ServerFrame.Reply(
                                    bindId,
                                    HostReply.Accepted(AdmissionKind.Control, "root", "control-" + bindId, 0L)
                                ))
                                other

                        let saveId, _, _ = defaultSave effects
                        let failed, _ = refuse saveId "disk full" bound
                        Expect.equal failed.selected "other" "stays in the second chat"
                        Expect.equal failed.panel.Value.name PanelKind.Settings "second chat's Config stays open"
                        let warning = "Applied to this chat; saving global default failed: disk full"

                        let condition =
                            failed.feedback.conditions[(FeedbackOwner.ChatDefaultSave DefaultSaveSection.Model)]

                        Expect.isNone condition.target "warning is shared across conversations"
                        Expect.stringContains condition.text "root" "warning identifies the originating chat"
                        let screen, tree = frame 110 40 ignore failed
                        Expect.stringContains screen warning "partial success is visible in the second Config"
                        let palette = TerminalTheme.createForBackground None

                        Expect.isTrue
                            (nodes tree
                             |> Seq.exists (fun node ->
                                 match node.Element.Node with
                                 | Label(lines, _) ->
                                     lines
                                     |> List.collect id
                                     |> List.exists (fun span ->
                                         span.Text.Contains warning
                                         && span.Style =
                                             (TerminalTheme.foreground palette.Attention
                                              |> Style.withAttributes TextAttributes.Bold))
                                 | _ -> false))
                            "partial-success warning uses amber"
                    for active in [ false; true ] do
                        testCase (sprintf "Model picker shows the current provider and model active=%b" active)
                        <| fun () ->
                            let state =
                                if active then
                                    let current = QueryResponseFixtures.snapshot "root"

                                    withSession
                                        { current with
                                            binding =
                                                { current.binding with
                                                    model = "chat-override"
                                                }
                                        }
                                else
                                    initial ()
                                    |> ClientConversations.change
                                        "draft"
                                        (ConversationState.editDraft (fun draft ->
                                            { draft with
                                                setup.model = Some "chat-override"
                                            }))

                            let picker = openPicker state

                            let screen, _ = frame 84 24 ignore picker

                            Expect.stringContains
                                screen
                                "Select model · openai / chat-override"
                                "current provider and model"

                            Expect.isFalse (screen.Contains "Also save as default") "defaults save automatically"

                    testCase "Model picker uses saved settings to discover models while the draft binding is unresolved"
                    <| fun () ->
                        let waiting, _ =
                            update
                                ClientEvent.LoadConfiguration
                                { initial () with
                                    projectDefaults = None
                                }

                        let picker, effects = act ClientAction.OpenModelSettings waiting
                        let screen, _ = frame 84 24 ignore picker

                        Expect.stringContains screen "Select model · Not set" "the draft binding is still unknown"
                        Expect.isFalse (screen.Contains "echo · ✓") "the saved default is not an active binding"

                        Expect.isTrue
                            (requests effects
                             |> List.exists (function
                                 | Request.Settings(_, SettingsRequest.AvailableModels(Some provider)) ->
                                     provider.value = "openai"
                                 | _ -> false))
                            "the saved provider remains a discovery hint"

                    testCase
                        "Reopening Model reuses a live catalog and highlights the discovered binding online and offline"
                    <| fun () ->
                        let discovered: AvailableModel =
                            SettingsFixtures.availableModel
                                "account/discovered"
                                "Discovered model"
                                (Some [ "low"; "high" ])
                                (Some "low")

                        let session = QueryResponseFixtures.snapshot "root"

                        let state =
                            withSession
                                { session with
                                    binding =
                                        { session.binding with
                                            provider = Some "openai"
                                            model = discovered.slug
                                            reasoning_effort = Some "high"
                                        }
                                }

                        Expect.isFalse
                            (List.contains discovered.slug settings.provider_models["openai"])
                            "the binding only exists in the live catalog"

                        let opened, effects = act ClientAction.OpenModelSettings state

                        let discoverId =
                            requests effects
                            |> List.pick (function
                                | Request.Settings(id, SettingsRequest.AvailableModels _) -> Some id
                                | _ -> None)

                        let closedWhileLoading = apply ClientAction.ClosePanel opened
                        let loading, effects = act ClientAction.OpenModelSettings closedWhileLoading

                        let discoveryRequests effects =
                            requests effects
                            |> List.choose (function
                                | Request.Settings(_, SettingsRequest.AvailableModels provider) -> Some provider
                                | _ -> None)

                        Expect.isEmpty (discoveryRequests effects) "in-flight discovery is shared on reopen"

                        let ready, _ =
                            receive
                                (ServerFrame.Reply(
                                    discoverId,
                                    HostReply.AvailableModels(
                                        {
                                            provider = Some "openai"
                                            models = [ discovered ]
                                        }
                                    )
                                ))
                                loading

                        let closed = apply ClientAction.ClosePanel ready

                        let offline, _ = update (ClientEvent.Disconnected "offline") closed

                        for state in [ closed; offline ] do
                            let reopened, effects = act ClientAction.OpenModelSettings state

                            Expect.isEmpty (discoveryRequests effects) "healthy cached catalog is reused"
                            let screen, tree = frame 80 24 ignore reopened

                            match (find pickerKey tree).Element.Node with
                            | ListBox spec ->
                                Expect.stringContains
                                    spec.Items[spec.Selected]
                                    discovered.slug
                                    "bound catalog row is highlighted"
                            | _ -> failtest "Expected the Model list"

                            Expect.stringContains screen "Reasoning effort" "reasoning control is visible immediately"
                            Expect.stringContains screen "‹ high ›" "the current effort is visible"

                    testCase "Reopening Model retries empty and failed discovery"
                    <| fun () ->
                        for cached in [ AvailableModelState.Ready []; AvailableModelState.Failed("offline", None) ] do
                            let opened = openPicker (initial ())
                            let closed = apply ClientAction.ClosePanel opened
                            let target = Some "openai"

                            let entry =
                                { opened.availableModels[target] with
                                    state = cached
                                }

                            let reopened, effects =
                                act
                                    ClientAction.OpenModelSettings
                                    { closed with
                                        availableModels = closed.availableModels.Add(target, entry)
                                    }

                            let discovery =
                                requests effects
                                |> List.choose (function
                                    | Request.Settings(_, SettingsRequest.AvailableModels provider) -> Some provider
                                    | _ -> None)

                            Expect.equal
                                (discovery
                                 |> List.map (Option.map (fun (provider: ProviderName) -> provider.value)))
                                [ target ]
                                "reopen starts one discovery for the provider"

                            match reopened.availableModels[target].state with
                            | AvailableModelState.Loading _ -> ()
                            | state -> failtestf "Expected discovery in flight, got %O" state

                    testCase "Model discovery and keyboard navigation keep the list anchored in the compact dock"
                    <| fun () ->
                        let config =
                            withProvider
                                "z-plan"
                                settings.config.providers.Value["openai"]
                                (settings.provider_models.Add("z-plan", [ "remote" ]))

                        let opened, effects =
                            act
                                ClientAction.OpenModelSettings
                                { initial () with
                                    conversationDefaults = Some config
                                }

                        let palette = TerminalTheme.createForBackground None

                        let layout state =
                            let buffer, tree = drawFrame palette 48 40 ignore state
                            let panel = state.panel.Value
                            let scope = panel.keyScope
                            let bounds key = (find key tree).Bounds
                            let heading = bounds (scope.key "heading")
                            let scroll = bounds (scope.key "scroll")
                            let keybar = bounds (scope.key "keybar")
                            let models = bounds pickerKey
                            let dock = bounds "compact.dock"
                            Expect.equal models.Y heading.Bottom "the list follows the filter rule"
                            Expect.equal models.Y scroll.Y "the list is the first body row"
                            Expect.equal keybar.Height 1 "status takes no additional rows"
                            buffer, tree, models, dock, models.Bottom, keybar.Y

                        let openingBuffer, _, listBounds, dockBounds, _, y = layout opened
                        let openingRow = openingBuffer.RowText y

                        Expect.isSome
                            (PanelRouter.activeRequest opened opened.panel.Value)
                            "the settings read is also in flight"

                        Expect.stringContains
                            openingRow
                            "Loading models from openai…"
                            "opening shows provider discovery in the keybar"

                        Expect.isFalse (openingRow.Contains "Loading…") "discovery replaces the generic loading status"

                        let settingsReady =
                            receive
                                (ServerFrame.Reply(
                                    (PanelRouter.activeRequest opened opened.panel.Value).Value,
                                    HostReply.Settings(config)
                                ))
                                opened
                            |> fst

                        let ready =
                            complete
                                "openai"
                                [ listed [ "low"; "high" ] "echo" "echo"; listed [] "next" "next" ]
                                effects
                                settingsReady

                        let check state =
                            let buffer, tree, models, dock, effortY, footerY = layout state
                            Expect.equal models listBounds "model list bounds are unchanged"
                            Expect.equal dock dockBounds "the compact dock bounds are unchanged"
                            buffer, tree, effortY, footerY

                        let buffer, tree, effortY, y = check ready
                        let effortKey = PanelWidgets.buttonKey ready.panel.Value "reasoning"
                        Expect.equal (find effortKey tree).Bounds.Y effortY "reasoning directly follows the list"

                        Expect.stringContains
                            (buffer.RowText effortY)
                            "Reasoning effort"
                            "the supported model has a control"

                        Expect.isFalse ((buffer.RowText y).Contains "Loading models") "the footer clears when settled"

                        let route key state =
                            ClientTestFixture.Panel.routeFocused key state

                        let unsupported, _ = route "Down" ready
                        let custom, _ = route "Down" unsupported

                        for state, selection in
                            [
                                unsupported, ModelSelection.Model(Some "openai", "next")
                                custom, ModelSelection.Custom(Some "openai")
                                route "Up" custom |> fst, ModelSelection.Model(Some "openai", "next")
                            ] do
                            match state.panel.Value.state with
                            | PanelPage.ModelPicker local ->
                                Expect.equal local.selected (Some selection) "the key moves the highlight"
                            | _ -> failtest "Expected ModelPicker"

                            let buffer, _, effortY, _ = check state
                            Expect.equal ((buffer.RowText effortY).Trim()) "" "the fixed effort row is blank"

                        let other, effects = route "Down" custom
                        let buffer, _, _, y = check other

                        Expect.stringContains
                            (buffer.RowText y)
                            "Loading models from z-plan…"
                            "switching providers uses the same footer row"

                        let otherReady = complete "z-plan" [ listed [] "remote" "remote" ] effects other
                        check otherReady |> ignore

                    testCase "Provider catalogs survive navigation, filter by label, and refresh only the target"
                    <| fun () ->
                        let original = settings.config.providers.Value["openai"]

                        let gateway =
                            SettingsFixtures.changeProvider
                                original
                                (Some ProviderKind.OpenAiCompat)
                                (Some(Some "https://gateway.test/v1"))
                                None
                                None
                                None

                        let config = withProvider "router" gateway settings.provider_models

                        let initial =
                            { initial () with
                                conversationDefaults = Some config
                            }

                        let picker, requests = act ClientAction.OpenModelSettings initial

                        let listed = listed [ "low"; "high" ]

                        let select key (state: ClientSnapshot) =
                            act
                                (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.SelectModel(Some key)))
                                state

                        let otherPending, routerRequests =
                            select (ModelSelection.Custom(Some "router")) picker

                        let back, duplicate = select (ModelSelection.Custom(Some "openai")) otherPending

                        Expect.isEmpty duplicate "switching back shares the original discovery"
                        let background = complete "router" [ listed "remote" "Remote" ] routerRequests back

                        Expect.equal
                            (ClientState.availableModelsTarget background.panel.Value background)
                            (Some(Some "openai"))
                            "off-screen reply preserves highlight"

                        Expect.isTrue
                            (background.availableModels[Some "router"].state.models
                             |> Option.exists (List.exists (fun model -> model.slug = "remote")))
                            "off-screen capabilities cached"

                        Expect.equal
                            background.availableModels[Some "router"].state
                            (AvailableModelState.Ready [ listed "remote" "Remote" ])
                            "off-screen catalog cached"

                        let first = complete "openai" [ listed "a" "Alpha" ] requests background
                        let _, cached = select (ModelSelection.Custom(Some "router")) first
                        Expect.isEmpty cached "returning uses off-screen reply"

                        let singleProvider, originalRequests = act ClientAction.OpenModelSettings initial

                        let singleProvider =
                            receive
                                (ServerFrame.Reply(
                                    (PanelRouter.activeRequest singleProvider singleProvider.panel.Value).Value,
                                    HostReply.Settings(config)
                                ))
                                singleProvider
                            |> fst

                        let catalog =
                            [ for i in 1..15 -> let slug = sprintf "model-%02d" i in listed slug slug ]

                        let discovered = complete "openai" catalog originalRequests singleProvider

                        let ready, _ = select (ModelSelection.Model(Some "openai", "model-01")) discovered

                        let readyScreen, tree = frame 110 40 ignore ready
                        Expect.isFalse (readyScreen.Contains "model-01 · model-01") "matching slug and name appear once"
                        Expect.stringContains readyScreen "model-01" "first model is visible"
                        Expect.isFalse (readyScreen.Contains "R refresh models · / filter") "no redundant ready banner"
                        Expect.stringContains readyScreen "R refresh" "wide hint advertises refresh"

                        Expect.stringContains
                            (frame 80 24 ignore ready |> fst)
                            "R refresh"
                            "standard width shows the refresh key"

                        let refreshing, effects = act ClientAction.RefreshAvailableModels ready
                        let refreshed = complete "openai" catalog effects refreshing

                        for state, busy in [ refreshing, true; refreshed, false ] do
                            let screen, current = frame 110 40 ignore state
                            let scope = state.panel.Value.keyScope
                            let footer = find (scope.key "keybar") current
                            let row = screen.Split('\n')[footer.Bounds.Y]

                            Expect.equal
                                (row.Contains "Refreshing models from openai…")
                                busy
                                "refresh text is scoped to the keybar"

                            for key in [ pickerKey; "compact.dock" ] do
                                Expect.equal
                                    (find key current).Bounds
                                    (find key tree).Bounds
                                    "refresh keeps the list and dock in place"

                        let first = complete "openai" [ listed "a" "Alpha" ] requests picker
                        let other, requests = select (ModelSelection.Custom(Some "router")) first

                        let second =
                            complete "router" [ for i in 1..405 -> listed $"vendor/{i}" $"Local {i}" ] requests other

                        let advanced, requests = select ModelSelection.Advanced second
                        Expect.isEmpty requests "advanced does not query"

                        let again, requests = select (ModelSelection.Model(Some "openai", "a")) advanced

                        Expect.equal again.availableModels.Count 2 "both catalogs retained"
                        Expect.isEmpty requests "revisiting a loaded provider is local"
                        let filtered = setField FormField.ModelFilter "LOCAL 405" again
                        let screen, _ = frame 110 40 ignore filtered
                        Expect.stringContains screen "vendor/405" "filter matches display name"
                        Expect.isFalse (screen.Contains "vendor/404") "other models are hidden"
                        Expect.stringContains screen "[Esc Clear filter]" "the keybar owns clearing the filter"

                        Expect.equal
                            (ClientState.availableModelsTarget filtered.panel.Value filtered)
                            (Some(Some "router"))
                            "actions follow visible row"

                        let cleared = apply ClientAction.Escape filtered
                        Expect.equal cleared.panel.Value.name PanelKind.ModelPicker "first Escape clears filter"

                        let chosen, _ = select (ModelSelection.Model(Some "router", "vendor/405")) cleared

                        let actions = ResizeArray<ClientAction>()
                        let _, tree = frame 110 40 actions.Add chosen
                        let key = PanelWidgets.buttonKey chosen.panel.Value "reasoning"
                        Expect.isTrue (tryPressFocused "R" key tree) "refresh from reasoning control"

                        Expect.equal
                            (actions |> Seq.toList |> List.collect actionsOnly)
                            [ ClientAction.RefreshAvailableModels ]
                            "refresh is a panel shortcut"

                        let refreshing, effects = act ClientAction.RefreshAvailableModels chosen

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Settings(id, SettingsRequest.AvailableModels(Some provider))) when
                                    provider.value = "router"
                                    ->
                                    Some id
                                | _ -> None)

                        Expect.equal
                            refreshing.availableModels[Some "openai"]
                            first.availableModels[Some "openai"]
                            "unrelated catalog preserved"

                        Expect.isEmpty (snd (act ClientAction.RefreshAvailableModels refreshing)) "single flight"
                        let failed, _ = refuse id "offline" refreshing
                        let palette = TerminalTheme.createForBackground None
                        let buffer, tree = drawFrame palette 110 40 ignore failed

                        let x, y =
                            [ 0..39 ]
                            |> List.pick (fun y ->
                                let x = (buffer.RowText y).IndexOf("router: offline", StringComparison.Ordinal) in
                                if x < 0 then None else Some(x, y))

                        Expect.equal
                            buffer[x, y].Style.Foreground
                            palette.Attention
                            "failed provider uses attention color"

                        let models = (find pickerKey tree).Bounds
                        Expect.isGreaterThanOrEqual y models.Bottom "failure is below the list"

                        let empty = complete "router" [] effects refreshing
                        let screen, tree = frame 110 40 ignore empty
                        let rows = screen.Split('\n')

                        let row =
                            rows
                            |> Array.findIndex (fun row -> row.Contains "No models returned by router · R refresh")

                        let models = (find pickerKey tree).Bounds
                        Expect.isGreaterThanOrEqual row models.Bottom "empty results are below the list"
                    testCase
                        "Picker reports loading, unavailable settings, empty providers and preserved unknown effort"
                    <| fun () ->
                        let empty = ClientState.create "/project" "draft"
                        let waiting, effects = act ClientAction.OpenModelSettings empty
                        let screen state = fst (frame 110 40 ignore state)
                        Expect.stringContains (screen waiting) "Loading model settings…" "waiting for settings"

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Settings(id, SettingsRequest.Get _)) -> Some id
                                | _ -> None)

                        let unavailable, _ = refuse id "offline" waiting
                        Expect.stringContains (screen unavailable) "Model settings unavailable." "failed settings"

                        let unconfigured, _ =
                            receive (ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.unconfigured))) waiting

                        Expect.stringContains (screen unconfigured) "No providers configured." "no configuration"
                        Expect.isFalse ((screen unconfigured).Contains "Also save as default") "no dead toggle"

                        let unknown =
                            initial ()
                            |> ClientConversations.change "draft" (fun view ->
                                view
                                |> ConversationState.editDraft (fun draft ->
                                    { draft with
                                        setup.model = Some "private"
                                    })
                                |> ConversationState.editDraft (fun draft ->
                                    { draft with
                                        setup.reasoning_effort = Change.Set "bespoke"
                                    }))
                            |> openPicker

                        Expect.stringContains
                            (fst (frame 80 24 ignore unknown))
                            "bespoke (custom · /config)"
                            "existing custom effort is visible"
                    testCase "removing the edited provider clears its field and refuses stale apply actions"
                    <| fun () ->
                        let picker, effects = act ClientAction.OpenModelSettings (session ())

                        let edit =
                            apply (ClientAction.ModelPicker(ModelPickerAction.EditCustom(Some "openai"))) picker

                        let withEffort =
                            PanelRouter.update
                                (fun panel ->
                                    match panel.state with
                                    | PanelPage.ModelPicker local ->
                                        { panel with
                                            state =
                                                PanelPage.ModelPicker
                                                    { local with
                                                        effort = Some "high"
                                                        selected = Some(ModelSelection.Custom(Some "openai"))
                                                    }
                                        }
                                    | _ -> failtest "Expected picker")
                                edit

                        let id =
                            requests effects
                            |> List.pick (function
                                | Request.Settings(id, SettingsRequest.Get _) -> Some id
                                | _ -> None)

                        let removed, _ =
                            receive
                                (ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.unconfigured)))
                                withEffort

                        let panel = removed.panel.Value

                        match panel.state with
                        | PanelPage.ModelPicker local ->
                            Expect.equal
                                (local.customModel, local.effort, local.selected, panel.settingField)
                                (None, None, None, None)
                                "editor and selection cleared"
                        | _ -> failtest "Expected picker"

                        let screen, _ = frame 110 40 ignore removed
                        Expect.stringContains screen "No providers configured" "empty state"
                        Expect.isFalse (screen.Contains "Custom model ID") "editor hidden"
                        let refused, effects = act choose removed
                        Expect.isEmpty effects "stale apply cannot bind or save"
                        Expect.equal refused.notice (Some "Choose a configured provider.") "validation"

                    testCase "Model changes report progress and confirm a saved draft or provider-only switch"
                    <| fun () ->
                        let draft, effects = initial () |> openPicker |> act choose
                        Expect.equal draft.notice (Some "Saving default model…") "default write pending"
                        let id, _, _ = defaultSave effects
                        let saved, _ = receive (ServerFrame.Reply(id, HostReply.Settings(settings))) draft
                        Expect.equal saved.notice (Some ClientFeedback.defaultsSavedNotice) "default write confirmed"
                        Expect.isSome (ClientFeedback.confirmationId saved.feedback) "confirmation severity"
                        let original = QueryResponseFixtures.snapshot "root"

                        let bound =
                            { withSession original with
                                conversationDefaults = None
                            }
                            |> openPicker

                        let switching, _ =
                            act
                                (ClientAction.ModelPicker(
                                    ModelPickerAction.ApplyProvider(Some "other", original.binding.model)
                                ))
                                bound

                        Expect.equal switching.notice (Some "Updating model…") "bind pending"

                        let changed, _ =
                            receive
                                (ServerFrame.Event(
                                    HostEvent.Session
                                        { original with
                                            binding =
                                                { original.binding with
                                                    provider = Some "other"
                                                }
                                        }
                                ))
                                switching

                        Expect.stringContains changed.notice.Value "other / " "provider-only change confirmed"
                    testCase "Reapplying the current session model finishes progress on Bind acceptance"
                    <| fun () ->
                        let original = QueryResponseFixtures.snapshot "root"

                        let state =
                            { withSession original with
                                conversationDefaults = None
                            }
                            |> openPicker

                        let pending, effects =
                            act
                                (ClientAction.ModelPicker(
                                    ModelPickerAction.ApplyProvider(original.binding.provider, original.binding.model)
                                ))
                                state

                        let id, _ = binding effects

                        let accepted, _ =
                            receive
                                (ServerFrame.Reply(
                                    id,
                                    HostReply.Accepted(AdmissionKind.Control, "root", "control-" + id, 0L)
                                ))
                                pending

                        Expect.isSome
                            (ClientFeedback.confirmationId accepted.feedback)
                            "unchanged binding needs no snapshot delta"
                    testCase "Interactive binds before saving defaults and bind refusal skips save"
                    <| fun () ->
                        let state = session () |> openPicker
                        let pending, effects = act choose state
                        let id, _ = binding effects
                        Expect.equal (requests effects).Length 1 "only Bind initially"

                        match pending.pending[id].context with
                        | RequestContext.SaveDefaultAfterBind(version, ConfigurationSection.Model(Some model)) ->
                            Expect.equal version settings.version "follow-up version is captured"
                            Expect.equal model.model "next" "follow-up selection is captured"
                        | _ -> failtest "Bind owns follow-up default save"

                        let refused, effects = refuse id "bind refused" pending
                        Expect.isEmpty effects "failed Bind cannot save defaults"
                        Expect.equal refused.notice (Some "bind refused") "bind error is visible"

                        let accepted, effects =
                            receive
                                (ServerFrame.Reply(
                                    id,
                                    HostReply.Accepted(AdmissionKind.Control, "root", "control-" + id, 0L)
                                ))
                                pending

                        let saveId, _, _ = defaultSave effects
                        let snapshot = QueryResponseFixtures.snapshot "root"

                        let applied, _ =
                            receive
                                (ServerFrame.Event(
                                    HostEvent.Session
                                        { snapshot with
                                            binding = { snapshot.binding with model = "next" }
                                        }
                                ))
                                accepted

                        let failed, _ = refuse saveId "version conflict" applied

                        Expect.equal
                            failed.notice
                            (Some "Applied to this chat; saving global default failed: version conflict")
                            "explicit partial success"

                        Expect.equal (QueryResponseFixtures.model failed) (Some "next") "chat binding retained"
                    testCase "Config owns Bind and preference saves confirmed in a choice picker"
                    <| fun () ->
                        let state =
                            session ()
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> settlePanelRequests

                        let scope = state.panel.Value.scope

                        let confirm field (value: SettingChoice) state =
                            state
                            |> apply (ClientAction.OpenSettingChoice field)
                            |> choice (ChoicePickerAction.Confirm value.key)

                        let expectSaving (pending: ClientSnapshot) =
                            Expect.equal pending.panel.Value.scope scope "returns to the originating Config"
                            let screen, _ = frame 110 40 ignore pending
                            Expect.stringContains screen "Saving…" "Config shows progress"

                        let expectFailure (failed: ClientSnapshot) =
                            Expect.equal failed.panel.Value.scope scope "failure stays in Config"

                            Expect.equal
                                failed.panel.Value.notice
                                (Some(PanelNotice.Attention "refused"))
                                "panel notice"

                        let bindingState, effects =
                            confirm
                                (FormField.SettingsRow SettingsRowId.PermissionMode)
                                (SettingChoice.Permission PermissionMode.Bypass)
                                state

                        let id, _ = binding effects

                        Expect.equal
                            (PanelRouter.activeRequest bindingState bindingState.panel.Value)
                            (Some id)
                            "owned Bind"

                        expectSaving bindingState
                        refuse id "refused" bindingState |> fst |> expectFailure

                        let saving, effects =
                            confirm FormField.Theme (SettingChoice.Theme ClientTheme.Light) state

                        let id =
                            effects
                            |> List.pick (function
                                | ClientEffect.SavePreferences(id, _) -> Some id
                                | _ -> None)

                        Expect.equal
                            saving.preferencesPending.Value.origin
                            (PreferenceSaveOrigin.Config(Some scope))
                            "owned save"

                        expectSaving saving

                        update (ClientEvent.PreferencesSaved(id, Error "refused")) saving
                        |> fst
                        |> expectFailure

                        let picker = saving |> apply (ClientAction.OpenSettingChoice FormField.Theme)
                        let rejected, effects = choice (ChoicePickerAction.Confirm "dark") picker
                        Expect.isEmpty effects "busy preferences refuse a second save"
                        Expect.equal rejected.panel.Value.scope picker.panel.Value.scope "picker remains open"

                        Expect.equal
                            rejected.panel.Value.notice
                            (Some(PanelNotice.Attention "Choice not applied. Retry after the current save."))
                            "picker shows the refusal"

                    testCase "Permission mode writes the default only after Bind and preserves rules"
                    <| fun () ->
                        let field = FormField.SettingsRow SettingsRowId.PermissionMode

                        let permissions =
                            { PermissionsDto.empty with
                                mode = Some PermissionMode.Bypass
                                allow_unsandboxed = Some false
                                deny = Some [ "file.write" ]
                            }

                        let configured =
                            { settings with
                                config =
                                    { settings.config with
                                        permissions = Some permissions
                                    }
                            }

                        let openConfig source =
                            source
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured configured

                        let openMode = apply (ClientAction.OpenSettingChoice field)

                        let choose mode =
                            choice (ChoicePickerAction.Confirm((SettingChoice.Permission mode).key))

                        let accept id state =
                            receive
                                (ServerFrame.Reply(
                                    id,
                                    HostReply.Accepted(AdmissionKind.Control, "root", "control-" + id, 0L)
                                ))
                                state

                        let expectDefault mode effects =
                            let id, version, sections = defaultSave effects
                            Expect.equal version configured.version "uses the loaded version"

                            Expect.equal
                                sections
                                [ ConfigurationSection.Permissions(Some { permissions with mode = Some mode }) ]
                                "saves the selected mode and preserves every other policy field"

                            id

                        let state = session () |> openConfig
                        let picker = openMode state
                        let screen, _ = frame 84 24 ignore picker
                        Expect.isFalse (screen.Contains "Also save as default") "defaults save automatically"
                        let requested, effects = choose PermissionMode.Default picker
                        let id, request = binding effects

                        Expect.equal request.permission_mode (Some PermissionMode.Default) "applies to this chat first"

                        let _, refused = refuse id "permission refused" requested
                        Expect.isEmpty refused "refused Bind stops the workflow"

                        Expect.hasLength (requests effects) 1 "Bind precedes the write"
                        let accepted, effects = accept id requested
                        let save = expectDefault PermissionMode.Default effects

                        let failed, _ = refuse save "disk full" accepted

                        Expect.stringContains
                            failed.notice.Value
                            "Applied to this chat; saving global default failed"
                            "partial success is visible"

                        for status in [ SessionRunState.Running; SessionRunState.Waiting; SessionRunState.Closed ] do
                            let snapshot = QueryResponseFixtures.snapshot "root"

                            let blocked =
                                withSession
                                    { snapshot with
                                        state = status
                                        stepping = status = SessionRunState.Running
                                    }
                                |> openConfig

                            let _, effects = choose PermissionMode.Plan (openMode blocked)
                            Expect.isEmpty effects "no Bind or default write while Plan is unavailable"

                            let _, effects =
                                blocked
                                |> apply (
                                    ClientAction.OpenSettingChoice(FormField.SettingsRow SettingsRowId.Escalation)
                                )
                                |> choice (
                                    ChoicePickerAction.Confirm((SettingChoice.Escalation EscalationPolicy.Deny).key)
                                )

                            Expect.isEmpty effects "no Bind or default write while Deny is unavailable"

                        let draft, effects =
                            initial () |> openConfig |> openMode |> choose PermissionMode.Bypass

                        defaultSave effects |> ignore

                        Expect.equal
                            (ClientState.conversation draft).setup.permission_mode
                            (Some PermissionMode.Bypass)
                            "draft stores an explicit mode"

                        for change, mode in
                            [
                                act (ClientAction.StepSetting(field, 1)), PermissionMode.Plan
                                (openMode >> choose PermissionMode.Default), PermissionMode.Default
                                act (ClientAction.Detail(DetailAction.SetSessionPermission PermissionMode.Default)),
                                PermissionMode.Default
                            ] do
                            let pending, effects = change state
                            let id, request = binding effects
                            Expect.equal request.permission_mode (Some mode) "updates the active Session"
                            Expect.hasLength (requests effects) 1 "Bind precedes the write"
                            expectDefault mode (accept id pending |> snd) |> ignore

                        let draft = initial () |> openConfig
                        let updated, effects = act (ClientAction.StepSetting(field, 1)) draft
                        let applied = (ClientState.conversation updated).setup.permission_mode
                        Expect.isSome applied "the inline step updates the draft"
                        expectDefault applied.Value effects |> ignore

                        for action in [ ClientAction.CyclePermissionMode; ClientAction.TogglePlanMode ] do
                            let pending, effects = act action state
                            let id, request = binding effects

                            Expect.equal
                                request.permission_mode
                                (Some PermissionMode.Plan)
                                "quick toggle binds the Session"

                            Expect.isEmpty (accept id pending |> snd) "quick toggle never saves defaults"

                        let noDefaults =
                            { state with
                                conversationDefaults = None
                            }

                        let pending, effects = act (ClientAction.StepSetting(field, 1)) noDefaults
                        let id, request = binding effects
                        Expect.isSome request.permission_mode "Config still binds without defaults"
                        Expect.isEmpty (accept id pending |> snd) "missing configuration leaves a chat-only edit"

                    testCase "draft default failure preserves explicit binding"
                    <| fun () ->
                        let state = config () |> openPicker
                        let pending, effects = act choose state

                        Expect.equal (QueryResponseFixtures.model pending) (Some "next") "draft updates immediately"

                        let id, _, _ = defaultSave effects
                        let failed, _ = refuse id "disk full" pending

                        Expect.equal
                            (QueryResponseFixtures.model failed)
                            (Some "next")
                            "failed save keeps draft binding"

                        Expect.equal
                            failed.notice
                            (Some "Applied to this chat; saving global default failed: disk full")
                            "same partial success notice"

                        let screen, _ = frame 110 40 ignore failed

                        Expect.stringContains
                            screen
                            "Applied to this chat; saving global default failed: disk full"
                            "partial success remains visible over Config"
                    testCase "saved profile permissions override global defaults until explicitly changed"
                    <| fun () ->
                        let defaults =
                            { settings with
                                config.permissions =
                                    Some
                                        { PermissionsDto.empty with
                                            mode = Some PermissionMode.Default
                                            escalation = Some EscalationPolicy.Deny
                                        }
                            }

                        let profiles =
                            initial ()
                            |> QueryResponseFixtures.configured defaults
                            |> PanelRouter.openPanel (PanelPage.Profiles(ProfilesModel.Create [ "bypass-profile" ]))

                        Expect.equal (ClientChrome.permissionLabel profiles) "default · deny" "global permissions"

                        let loading, effects =
                            profiles
                            |> act (ClientAction.Detail(DetailAction.StartProfileNamed("bypass-profile", false)))

                        Expect.equal loading.selected profiles.selected "the draft waits for the profile"
                        Expect.equal (ClientChrome.permissionLabel loading) "Loading profile…" "no guessed permissions"
                        let dismissed = loading |> apply ClientAction.ClosePanel

                        Expect.equal
                            (resolveProfile (dismissed, effects)).selected
                            profiles.selected
                            "late reply ignored"

                        let draft = resolveProfile (loading, effects)
                        Expect.equal (ClientChrome.permissionLabel draft) "bypass · auto" "profile permissions"

                        let view = ClientState.conversation draft
                        Expect.equal view.setup.profile (Some "bypass-profile") "Session will inherit the profile"
                        Expect.isNone view.setup.permission_mode "no explicit draft choice yet"

                        let field = FormField.SettingsRow SettingsRowId.PermissionMode

                        let picker =
                            draft
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured defaults
                            |> apply (ClientAction.OpenSettingChoice field)

                        Expect.equal
                            (ClientTestFixture.Config.choiceSelection picker.panel.Value)
                            (Some "bypass")
                            "picker starts at the saved mode"

                        let confirmed, effects =
                            choice
                                (ChoicePickerAction.Confirm((SettingChoice.Permission PermissionMode.Default).key))
                                picker

                        defaultSave effects |> ignore
                        Expect.equal (ClientChrome.permissionLabel confirmed) "default · auto" "only mode is overridden"

                        Expect.equal
                            (ClientState.conversation confirmed).setup.permission_mode
                            (Some PermissionMode.Default)
                            "explicit confirmation overrides inherited permission"

                        let _, effects =
                            confirmed
                            |> apply ClientAction.ClosePanel
                            |> apply (ClientAction.InsertComposerText "hello")
                            |> act ClientAction.ComposerEnter

                        match requests effects with
                        | [ Request.Message {
                                                target = MessageTarget.Selector(_, setup)
                                            } ] ->
                            Expect.isNone setup.escalation "inherited escalation stays implicit"
                            Expect.equal setup.profile (Some "bypass-profile") "creation still selects the profile"

                            Expect.equal
                                setup.permission_mode
                                (Some PermissionMode.Default)
                                "creation sends the explicit override"
                        | actual -> failtestf "Expected a draft message, got %O" actual
                    for label, field, value, section in
                        [
                            "Permission mode",
                            FormField.SettingsRow SettingsRowId.PermissionMode,
                            SettingChoice.Permission PermissionMode.Default,
                            DefaultSaveSection.Permissions
                            "Escalation policy",
                            FormField.SettingsRow SettingsRowId.Escalation,
                            SettingChoice.Escalation EscalationPolicy.Deny,
                            DefaultSaveSection.Permissions
                            "Reasoning effort",
                            FormField.Session SettingField.ReasoningEffort,
                            SettingChoice.Effort "high",
                            DefaultSaveSection.Model
                        ] do
                        for connected, reason in
                            [
                                false, "Reconnect to save configuration."
                                true, "A default settings save is already pending."
                            ] do
                            testCase
                                $"Draft {label} confirmation closes its picker when saving defaults fails: {reason}"
                            <| fun () ->
                                let state = config ()
                                let staleBinding = not connected && section = DefaultSaveSection.Model

                                let state =
                                    if staleBinding then
                                        let model =
                                            SettingsFixtures.availableModel
                                                "echo"
                                                "Echo"
                                                (Some [ "low"; "high" ])
                                                (Some "low")

                                        ClientState.cacheModels (Some settings) "openai" [ model ] state
                                    else
                                        state
                                        |> ClientConversations.change "draft" (fun view ->
                                            view
                                            |> ConversationState.editDraft (fun draft ->
                                                { draft with
                                                    setup.model = Some "gpt-5.4"
                                                })
                                            |> ConversationState.editDraft (fun draft ->
                                                { draft with
                                                    setup.reasoning_effort = Change.Set "low"
                                                }))

                                let state =
                                    if connected then
                                        ClientState.querySettings
                                            None
                                            RequestContext.Default
                                            (SettingsRequest.Update(
                                                settings.version,
                                                [ ConfigurationSection.Model settings.config.model ]
                                            ))
                                            state
                                        |> fst
                                    else
                                        { state with
                                            connection = ConnectionState.Disconnected
                                        }

                                let picker = apply (ClientAction.OpenSettingChoice field) state

                                let picker, staleOwner =
                                    if staleBinding then
                                        let feedback =
                                            ClientRequests.localFeedback
                                                ClientOperation.Binding
                                                "Previous binding failed."
                                                picker

                                        { picker with feedback = feedback }, Some feedback.actionOwner.Value
                                    else
                                        picker, None

                                let confirmed, effects = choice (ChoicePickerAction.Confirm value.key) picker

                                for owner in Option.toList staleOwner do
                                    Expect.isFalse
                                        (confirmed.feedback.conditions.ContainsKey owner)
                                        "the stale refusal is cleared"

                                let binding = (ClientState.conversation confirmed).binding

                                match value, binding with
                                | SettingChoice.Permission mode, Conversation.Draft draft ->
                                    Expect.equal draft.setup.permission_mode (Some mode) "mode is applied to the draft"
                                | SettingChoice.Escalation policy, Conversation.Draft draft ->
                                    Expect.equal draft.setup.escalation (Some policy) "policy is applied to the draft"
                                | SettingChoice.Effort effort, Conversation.Draft draft ->
                                    Expect.equal
                                        draft.setup.reasoning_effort
                                        (Change.Set effort)
                                        "effort is applied to the draft"
                                | _ -> failtest "Expected a chat default choice"

                                Expect.isEmpty (requests effects) "no additional host request"
                                Expect.equal confirmed.panel.Value.scope state.panel.Value.scope "returns to Config"

                                let warning = "Applied to this chat; saving global default failed: " + reason

                                Expect.equal
                                    confirmed.feedback.conditions[FeedbackOwner.ChatDefaultSave section].text
                                    warning
                                    "warns about the global default"

                                let screen, _ = frame 110 40 ignore confirmed
                                Expect.stringContains screen warning "warning is visible in Config"

                    testCase "Hard default-save refusal keeps the ChoicePicker open with its notice"
                    <| fun () ->
                        let state =
                            { config () with
                                connection = ConnectionState.Disconnected
                            }

                        let picker =
                            state
                            |> apply (
                                ClientAction.OpenSettingChoice(FormField.SettingsRow SettingsRowId.AllowUnsandboxed)
                            )

                        let refused, effects =
                            choice (ChoicePickerAction.Confirm((SettingChoice.AllowUnsandboxed false).key)) picker

                        Expect.isEmpty effects "no save is sent"
                        Expect.equal refused.panel.Value.scope picker.panel.Value.scope "stays in the picker"

                        Expect.equal
                            refused.panel.Value.notice
                            (Some(PanelNotice.Attention "Reconnect to save configuration."))
                            "the picker shows the refusal"

                    testCase "partial default-save conditions are resolved independently"
                    <| fun () ->
                        let saveModel state = state |> openPicker |> act choose

                        let savePermissions state =
                            state
                            |> apply (
                                ClientAction.OpenSettingChoice(FormField.SettingsRow SettingsRowId.PermissionMode)
                            )
                            |> choice (
                                ChoicePickerAction.Confirm((SettingChoice.Permission PermissionMode.Default).key)
                            )

                        let failSave save state =
                            let pending, effects = save state
                            let id, _, _ = defaultSave effects
                            refuse id "disk full" pending |> fst

                        let completeSave save state =
                            let pending, effects = save state
                            let id, _, _ = defaultSave effects
                            receive (ServerFrame.Reply(id, HostReply.Settings(settings))) pending |> fst

                        for section, save, other, saveOther in
                            [
                                DefaultSaveSection.Model, saveModel, DefaultSaveSection.Permissions, savePermissions
                                DefaultSaveSection.Permissions, savePermissions, DefaultSaveSection.Model, saveModel
                            ] do
                            let owner = FeedbackOwner.ChatDefaultSave section

                            let saved =
                                config () |> failSave save |> failSave saveOther |> completeSave saveOther

                            Expect.stringContains
                                saved.feedback.conditions[owner].text
                                "disk full"
                                "other section leaves the warning"

                            Expect.isFalse
                                (saved.feedback.conditions.ContainsKey(FeedbackOwner.ChatDefaultSave other))
                                "saved section clears"

                            let resolved = completeSave save saved

                            Expect.isFalse
                                (resolved.feedback.conditions.ContainsKey owner)
                                "saving the original section resolves it"
                    testCase "Interactive still applies the chat when another default write is pending"
                    <| fun () ->
                        for active in [ false; true ] do
                            let state = if active then session () else config ()

                            let pending, _ =
                                ClientState.querySettings
                                    None
                                    RequestContext.Default
                                    (SettingsRequest.Update(
                                        settings.version,
                                        [ ConfigurationSection.Model settings.config.model ]
                                    ))
                                    state

                            let applied, effects = pending |> openPicker |> act choose

                            let finished =
                                if active then
                                    let id, _ = binding effects

                                    receive
                                        (ServerFrame.Reply(
                                            id,
                                            HostReply.Accepted(AdmissionKind.Control, "root", "control-" + id, 0L)
                                        ))
                                        applied
                                    |> fst
                                else
                                    Expect.equal
                                        (QueryResponseFixtures.model applied)
                                        (Some "next")
                                        "draft applied before busy save refusal"

                                    applied

                            Expect.stringContains
                                finished.notice.Value
                                "Applied to this chat; saving global default failed: A default settings save is already pending."
                                "busy default write produces explicit partial success"
                    for active in [ false; true ] do
                        testCase (sprintf "Model picker without defaults active=%b applies to the chat" active)
                        <| fun () ->
                            let state = if active then session () else initial ()

                            let state =
                                state
                                |> apply (ClientAction.OpenPanel PanelKind.Settings)
                                |> fun state ->
                                    { state with
                                        conversationDefaults = None
                                    }

                            let picker = openPicker state
                            let editing, _ = ClientTestFixture.Panel.routeFocused "Enter" picker

                            Expect.equal
                                editing.panel.Value.settingField
                                (Some FormField.CustomModel)
                                "custom model is editable"

                            let selected, effects =
                                editing
                                |> setField FormField.CustomModel "next"
                                |> ClientTestFixture.Panel.routeFocused "Enter"

                            if active then
                                let id, patch = binding effects
                                Expect.equal patch.model (Some "next") "session binding"
                                Expect.equal selected.pending[id].context RequestContext.Default "no default to save"
                            else
                                Expect.equal (QueryResponseFixtures.model selected) (Some "next") "draft binding"

                            Expect.isFalse
                                (requests effects
                                 |> List.exists (function
                                     | Request.Settings(_, SettingsRequest.Update _) -> true
                                     | _ -> false))
                                "no default update"

                            Expect.equal selected.panel.Value.name PanelKind.Settings "back to Config"

                            Expect.equal
                                selected.focusOrigin.key
                                (Some(selected.panel.Value.ControlKey(listKey)))
                                "list focus"

                        testCase (sprintf "Advanced model form active=%b preserves chat and limits" active)
                        <| fun () ->
                            let state =
                                if active then
                                    session ()
                                else
                                    initial ()
                                    |> apply (ClientAction.SetBinding(None, Some "explicit", Some "high"))

                            let before = ClientState.conversation state

                            let state =
                                state
                                |> apply (ClientAction.OpenPanel PanelKind.Settings)
                                |> QueryResponseFixtures.configured settings

                            let picker = openPicker state
                            let screen, _ = frame 110 40 ignore picker
                            Expect.stringContains screen "Model limits & advanced…" "advanced action exists"

                            let selected, effects =
                                picker
                                |> detail (SettingsDetail.Model false)
                                |> setField (field (ConfigFieldId.Model ModelField.Model)) "next"
                                |> act (ClientAction.Detail DetailAction.Save)

                            Expect.isFalse
                                (requests effects
                                 |> List.exists (function
                                     | Request.Control _ -> true
                                     | _ -> false))
                                "never Bind"

                            Expect.equal
                                (ClientState.conversation selected).binding
                                before.binding
                                "explicit or live binding unchanged"

                            let id, _, sections = defaultSave effects

                            match sections with
                            | [ ConfigurationSection.Model(Some model) ] ->
                                Expect.equal
                                    model.max_tokens
                                    settings.config.model.Value.max_tokens
                                    "output limit retained"

                                Expect.equal
                                    model.context_window
                                    settings.config.model.Value.context_window
                                    "context window retained"
                            | _ -> failtest "expected model section"

                            let saved, _ =
                                receive
                                    (ServerFrame.Reply(
                                        id,
                                        HostReply.Settings(
                                            { settings with
                                                version = "new"
                                                config =
                                                    { settings.config with
                                                        model =
                                                            Some
                                                                { settings.config.model.Value with
                                                                    model = "next"
                                                                }
                                                    }
                                            }
                                        )
                                    ))
                                    selected

                            Expect.equal
                                (ClientState.conversation saved).binding
                                before.binding
                                "receipt preserves explicit override"

                            Expect.equal saved.panel.Value.name PanelKind.Settings "back to Config"
                    testCase "Custom model saves the default and Escape cancels its editor"
                    <| fun () ->
                        let state =
                            config ()
                            |> openPicker
                            |> apply (ClientAction.ModelPicker(ModelPickerAction.EditCustom(Some "openai")))

                        let closed = apply ClientAction.Escape state
                        Expect.equal closed.panel.Value.name PanelKind.ModelPicker "picker stays open"
                        Expect.isNone closed.panel.Value.settingField "custom entry closed"

                        let actions = ResizeArray<ClientAction>()
                        let state = setField FormField.CustomModel "custom-s" state
                        let _, tree = frame 110 40 actions.Add state
                        press "Enter" (find (PanelKeys.entry PanelKind.ModelPicker FormField.CustomModel) tree)

                        let applied, effects =
                            actions
                            |> Seq.fold
                                (fun (state, effects) action ->
                                    let next, emitted = act action state in next, effects @ emitted)
                                (state, [])

                        defaultSave effects |> ignore

                        Expect.equal (QueryResponseFixtures.model applied) (Some "custom-s") "explicit draft model"
                    testCase "Unconfigured model picker defaults to Setup and keeps keyboard selection across redraws"
                    <| fun () ->
                        let state =
                            config ()
                            |> openPicker
                            |> QueryResponseFixtures.configured SettingsFixtures.unconfigured

                        let screen, _ = frame 110 40 ignore state
                        Expect.stringContains screen "Enter open" "the picker advertises activation"
                        Expect.stringContains screen "[Esc Back]" "the keybar returns to Config"

                        let modelList state =
                            let _, tree = frame 110 40 ignore state

                            match (find pickerKey tree).Element.Node with
                            | ListBox spec -> spec
                            | _ -> failtest "Expected the model list"

                        let initial = modelList state
                        Expect.sequenceEqual initial.Items [ "Setup…"; "Model limits & advanced…" ] "unconfigured rows"
                        Expect.equal initial.Items[initial.Selected] "Setup…" "Setup is selected initially"

                        let advanced, _ = ClientTestFixture.Panel.routeFocused "Down" state
                        let advancedList = modelList advanced

                        Expect.equal
                            advancedList.Items[advancedList.Selected]
                            "Model limits & advanced…"
                            "Down selects advanced"

                        let setup, _ = ClientTestFixture.Panel.routeFocused "Up" advanced
                        let setupList = modelList setup
                        Expect.equal setupList.Items[setupList.Selected] "Setup…" "Up returns to Setup after redraw"

                    testCase
                        "Model Picker styles the model slug and active marker and leaves the loading row unselected"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground None

                        let model = SettingsFixtures.availableModel "echo" "Echo model" None None

                        let state =
                            initial ()
                            |> ClientState.cacheModels (Some settings) "openai" [ model ]
                            |> openPicker

                        let actions = ResizeArray<ClientAction>()

                        let modelList state =
                            let _, tree = frame 110 40 actions.Add state

                            match (find pickerKey tree).Element.Node with
                            | ListBox spec -> spec
                            | _ -> failtest "Expected Model Picker rows"

                        let spec = modelList state

                        let index =
                            spec.Items
                            |> Seq.findIndex (fun row -> row.StartsWith(model.display_name, StringComparison.Ordinal))

                        let row = spec.Items[index]
                        let slug = " · " + model.slug
                        let marker = " · ✓"
                        Expect.equal row (model.display_name + slug + marker) "shows name, slug and active marker"

                        let range (text: string) tone =
                            row.IndexOf(text, StringComparison.Ordinal),
                            text.Length,
                            ListRangeStyle.Styled(Style.foreground tone)

                        Expect.equal
                            spec.StyledRanges[index]
                            [ range slug palette.Muted; range marker palette.Accent ]
                            "the name inherits foreground and the slug and active marker have independent colors"

                        let loading, _ =
                            ClientState.create "/project" "draft" |> act ClientAction.OpenModelSettings

                        Expect.isSome
                            (PanelRouter.activeRequest loading loading.panel.Value)
                            "loading state keeps pending settings request"

                        (modelList loading).OnFocus 0
                        let focused, _ = act (Seq.exactlyOne actions) loading

                        match focused.panel.Value.state with
                        | PanelPage.ModelPicker local ->
                            Expect.isNone local.selected "focus during loading does not select Custom"
                        | _ -> failtest "Expected Model Picker"

                    testCase "Advanced action replaces the model picker in the same layer"
                    <| fun () ->
                        let state = config () |> openPicker
                        let state = detail (SettingsDetail.Model false) state

                        match state.panel.Value.state with
                        | PanelPage.SettingsDetail local ->
                            Expect.equal local.detail (SettingsDetail.Model false) "advanced form opens"

                            Expect.equal
                                local.baseVersion
                                (Some settings.version)
                                "advanced form uses the original configuration"
                        | _ -> failtest "Expected the advanced form"

                        Expect.equal
                            (apply ClientAction.Escape state).panel.Value.name
                            PanelKind.Settings
                            "returns directly to Config"
                ]
        ]
