module Galatea.App.ClientConfigNavigationTests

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

open Galatea.App.ClientConfigTestFixture


let private choice action (state: ClientSnapshot) =
    act (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.ChoicePicker action)) state

let tests =
    testList
        "config navigation/unit"
        [
            testList
                "config"
                [
                    testCase "Config groups the settings in order"
                    <| fun () ->
                        let state =
                            config ()
                            |> ClientConversations.change
                                "draft"
                                (ConversationState.modelChoice (BindingChoice.Explicit "gpt-6.2-astra"))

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
                                ListValueTone.Styled(TerminalTheme.reasoningEffortStyle palette "low")
                                "Permission mode", ListValueTone.SecondaryAccent
                                "Theme", ListValueTone.SecondaryAccent
                                "Notifications", ListValueTone.SecondaryAccent
                            ] do
                            let index = List.findIndex ((=) label) labels
                            let column, tone = spec.ValueColumns[index] |> Option.get
                            let value = spec.Items[index][column..]
                            Expect.stringStarts value "‹ " "choice opens with a left marker"
                            Expect.isTrue (value.EndsWith " ›") "choice closes with a right marker"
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
                        let filtered = set FormField.SettingsFilter "model" active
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
                            |> set FormField.SettingsFilter "backdrop"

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
                        let state = config () |> set FormField.SettingsFilter "no rows match"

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
                            "Left", SessionPermissionMode.Bypass
                            "Right", SessionPermissionMode.Ask
                            "Space", SessionPermissionMode.Ask
                        ] do
                        testCase ("permission step " + key)
                        <| fun () ->
                            let state =
                                config ()
                                |> select (FormField.SettingsRow SettingsRowId.SessionPermissionMode).key

                            let actions = ResizeArray<ClientAction>()
                            let _, tree = frame 110 40 actions.Add state
                            press key (find listKey tree)

                            let next, effects =
                                actions
                                |> Seq.fold
                                    (fun (state, effects) action ->
                                        let next, emitted = act action state in next, effects @ emitted)
                                    (state, [])

                            Expect.isEmpty effects "draft step sends no global write"

                            Expect.equal
                                (ClientState.conversation next).setup.permissionMode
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
                                         rawPrompt = None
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
                                (ClientState.conversation changed).setup.rawPrompt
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
                        let state = config () |> set FormField.SettingsFilter "model" |> select selected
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
                            (ClientConfigTestFixture.settingsSelection returned.panel.Value)
                            (ClientConfigTestFixture.settingsSelection state.panel.Value)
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
                                |> set FormField.SettingsFilter "Token budget"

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
                                    (spec.ValueColumns[index] |> Option.map snd)
                                    (Some ListValueTone.Muted)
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
                            |> set FormField.SettingsFilter "Token budget"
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
                                |> set (field ConfigFieldId.TokenBudget) value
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
                                |> set (field ConfigFieldId.TokenBudget) value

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
                            ((ClientState.conversation reconnected).Model(reconnected.sessions))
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
                                (ServerFrame.Reply(HostReply.Settings(retryId, { settings with version = "saved" })))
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
                                    HostReply.Accepted(AdmissionKind.Control, bindId, "root", "control-" + bindId, 0L)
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
                        testCase (
                            sprintf "Model picker shows provider, model and checked save-default active=%b" active
                        )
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
                                        (ConversationState.modelChoice (BindingChoice.Explicit "chat-override"))

                            let picker = openPicker state

                            let screen, _ = frame 84 24 ignore picker

                            Expect.stringContains
                                screen
                                "Select model · openai / chat-override"
                                "current provider and model"

                            Expect.stringContains screen "[x] Also save as default for new chats" "default enabled"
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

                        let config =
                            { settings with
                                config =
                                    { settings.config with
                                        providers = Some(Map.ofList [ "openai", original; "router", gateway ])
                                    }
                            }

                        let initial =
                            { initial () with
                                conversationDefaults = Some config
                            }

                        let picker, requests = act ClientAction.OpenModelSettings initial

                        let listed name slug : AvailableModel =
                            {
                                slug = slug
                                display_name = name
                                reasoning_levels = Some [ "low"; "high" ]
                                context_window = None
                                default_reasoning_level = None
                            }

                        let complete provider models effects state =
                            let id =
                                effects
                                |> List.pick (function
                                    | ClientEffect.Send(Request.Settings(id, SettingsRequest.AvailableModels target)) when
                                        Option.map (fun (name: ProviderName) -> name.value) target = Some provider
                                        ->
                                        Some id
                                    | _ -> None)

                            receive
                                (ServerFrame.Reply(
                                    HostReply.AvailableModels(
                                        id,
                                        {
                                            provider = Some provider
                                            models = models
                                        }
                                    )
                                ))
                                state
                            |> fst

                        let select key (state: ClientSnapshot) =
                            act (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.SelectModel key)) state

                        let otherPending, routerRequests =
                            select (ModelSelection.Custom(Some "router")) picker

                        let back, duplicate = select (ModelSelection.Custom(Some "openai")) otherPending

                        Expect.isEmpty duplicate "switching back shares the original discovery"
                        let background = complete "router" [ listed "Remote" "remote" ] routerRequests back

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
                            (AvailableModelState.Ready [ listed "Remote" "remote" ])
                            "off-screen catalog cached"

                        let first = complete "openai" [ listed "Alpha" "a" ] requests background
                        let _, cached = select (ModelSelection.Custom(Some "router")) first
                        Expect.isEmpty cached "returning uses off-screen reply"

                        let singleProvider, originalRequests = act ClientAction.OpenModelSettings initial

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

                        let refreshing, _ = act ClientAction.RefreshAvailableModels ready
                        let _, busyTree = frame 110 40 ignore refreshing

                        Expect.equal
                            (find pickerKey tree).Bounds.Height
                            ((find pickerKey busyTree).Bounds.Height + 1)
                            "ready catalog gains one visible list row"

                        let first = complete "openai" [ listed "Alpha" "a" ] requests picker
                        let other, requests = select (ModelSelection.Custom(Some "router")) first

                        let second =
                            complete
                                "router"
                                [
                                    for i in 1..405 -> listed ("Local " + string<int> i) ("vendor/" + string<int> i)
                                ]
                                requests
                                other

                        let advanced, requests = select ModelSelection.Advanced second
                        Expect.isEmpty requests "advanced does not query"

                        let again, requests = select (ModelSelection.Model(Some "openai", "a")) advanced

                        Expect.equal again.availableModels.Count 2 "both catalogs retained"
                        Expect.isEmpty requests "revisiting a loaded provider is local"
                        let filtered = set FormField.ModelFilter "LOCAL 405" again
                        let screen, _ = frame 110 40 ignore filtered
                        Expect.stringContains screen "vendor/405" "filter matches display name"
                        Expect.isFalse (screen.Contains "vendor/404") "other models are hidden"

                        Expect.equal
                            (ClientState.availableModelsTarget filtered.panel.Value filtered)
                            (Some(Some "router"))
                            "actions follow visible row"

                        let cleared = apply ClientAction.Escape filtered
                        Expect.equal cleared.panel.Value.name PanelKind.ModelPicker "first Escape clears filter"

                        let chosen, _ = select (ModelSelection.Model(Some "router", "vendor/405")) cleared

                        for suffix in [ "save-as-default"; "reasoning" ] do
                            let actions = ResizeArray<ClientAction>()
                            let _, tree = frame 110 40 actions.Add chosen

                            let key =
                                (nodes tree
                                 |> Seq.find (fun node ->
                                     node.Element.Key.EndsWith(":" + suffix, StringComparison.Ordinal)))
                                    .Element.Key

                            Expect.isTrue (tryPressFocused "R" key tree) "refresh from non-text control"

                            Expect.equal
                                (actions |> Seq.toList |> List.collect actionsOnly)
                                [ ClientAction.RefreshAvailableModels ]
                                suffix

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
                        let buffer, _ = drawFrame palette 110 40 ignore failed

                        let x, y =
                            [ 0..39 ]
                            |> List.pick (fun y ->
                                let x = (buffer.RowText y).IndexOf("router: offline", StringComparison.Ordinal) in
                                if x < 0 then None else Some(x, y))

                        Expect.equal
                            buffer[x, y].Style.Foreground
                            palette.Attention
                            "failed provider uses attention color"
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
                            receive (ServerFrame.Reply(HostReply.Settings(id, SettingsFixtures.unconfigured))) waiting

                        Expect.stringContains (screen unconfigured) "No providers configured." "no configuration"
                        Expect.isFalse ((screen unconfigured).Contains "Also save as default") "no dead toggle"

                        let unknown =
                            initial ()
                            |> ClientConversations.change "draft" (fun view ->
                                view
                                |> ConversationState.modelChoice (BindingChoice.Explicit "private")
                                |> ConversationState.effortChoice (BindingChoice.Explicit "bespoke"))
                            |> openPicker

                        Expect.stringContains
                            (screen unknown)
                            "bespoke  (custom · edit in /config)"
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
                                (ServerFrame.Reply(HostReply.Settings(id, SettingsFixtures.unconfigured)))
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
                        let saved, _ = receive (ServerFrame.Reply(HostReply.Settings(id, settings))) draft
                        Expect.equal saved.notice (Some ClientFeedback.defaultsSavedNotice) "default write confirmed"
                        Expect.isSome (ClientFeedback.confirmationId saved.feedback) "confirmation severity"
                        let original = QueryResponseFixtures.snapshot "root"

                        let bound =
                            withSession original
                            |> openPicker
                            |> (QueryResponseFixtures.configured
                                    { settings with
                                        config =
                                            { settings.config with
                                                providers =
                                                    Some(
                                                        settings.config.providers.Value.Add(
                                                            "other",
                                                            settings.config.providers.Value["openai"]
                                                        )
                                                    )
                                            }
                                    })
                            |> apply (ClientAction.ModelPicker ModelPickerAction.ToggleDefault)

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
                            withSession original
                            |> openPicker
                            |> apply (ClientAction.ModelPicker ModelPickerAction.ToggleDefault)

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
                                    HostReply.Accepted(AdmissionKind.Control, id, "root", "control-" + id, 0L)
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
                                    HostReply.Accepted(AdmissionKind.Control, id, "root", "control-" + id, 0L)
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

                        Expect.equal
                            ((ClientState.conversation failed).Model(failed.sessions))
                            (Some "next")
                            "chat binding retained"
                    testCase "Permission mode writes the default only after Bind and preserves rules"
                    <| fun () ->
                        let field = FormField.SettingsRow SettingsRowId.SessionPermissionMode

                        let permissions =
                            { ConfigForms.emptyPermissions with
                                mode = Some SessionPermissionMode.Bypass
                                allow_unsandboxed = Some false
                                deny = Some [ "file.write" ]
                            }

                        let config =
                            { settings with
                                config =
                                    { settings.config with
                                        permissions = Some permissions
                                    }
                            }

                        let openMode source =
                            source
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured config
                            |> apply (ClientAction.OpenSettingChoice field)

                        let choose mode =
                            choice (ChoicePickerAction.Confirm((SettingChoice.Permission mode).key))

                        let toggle = choice ChoicePickerAction.ToggleDefault >> fst
                        let picker = session () |> openMode
                        let unchecked, effects = choose SessionPermissionMode.Auto picker
                        let id, request = binding effects
                        Expect.equal request.permission_mode (Some SessionPermissionMode.Auto) "only this chat"

                        let _, effects =
                            receive
                                (ServerFrame.Reply(
                                    HostReply.Accepted(AdmissionKind.Control, id, "root", "control-" + id, 0L)
                                ))
                                unchecked

                        Expect.isEmpty effects "unchecked Bind has no default write"

                        let requested, effects = picker |> toggle |> choose SessionPermissionMode.Auto

                        let id, _ = binding effects
                        let _, refused = refuse id "permission refused" requested
                        Expect.isEmpty refused "refused Bind stops the workflow"

                        let accepted, effects =
                            receive
                                (ServerFrame.Reply(
                                    HostReply.Accepted(AdmissionKind.Control, id, "root", "control-" + id, 0L)
                                ))
                                requested

                        let save, version, sections = defaultSave effects
                        Expect.equal version config.version "version from the picker"

                        Expect.equal
                            sections
                            [
                                ConfigurationSection.Permissions(
                                    Some
                                        { permissions with
                                            mode = Some SessionPermissionMode.Auto
                                        }
                                )
                            ]
                            "all other policy fields survive"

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
                                |> openMode
                                |> toggle

                            let _, effects = choose SessionPermissionMode.Plan blocked
                            Expect.isEmpty effects "no Bind or default write while Plan is unavailable"

                        let draft, effects =
                            initial () |> openMode |> toggle |> choose SessionPermissionMode.Bypass

                        defaultSave effects |> ignore

                        Expect.equal
                            (ClientState.conversation draft).setup.permissionMode
                            (Some SessionPermissionMode.Bypass)
                            "draft stores an explicit mode"
                    testCase "draft default failure preserves explicit binding"
                    <| fun () ->
                        let state = config () |> openPicker
                        let pending, effects = act choose state

                        Expect.equal
                            ((ClientState.conversation pending).Model(pending.sessions))
                            (Some "next")
                            "draft updates immediately"

                        let id, _, _ = defaultSave effects
                        let failed, _ = refuse id "disk full" pending

                        Expect.equal
                            ((ClientState.conversation failed).Model(failed.sessions))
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
                    testCase "confirming the displayed draft Permission mode pins it on the first message"
                    <| fun () ->
                        let profiles =
                            initial ()
                            |> PanelRouter.openPanel (PanelPage.Profiles(ProfilesModel.Create [ "bypass-profile" ]))

                        let draft =
                            profiles
                            |> apply (ClientAction.Detail(DetailAction.StartProfileNamed("bypass-profile", false)))

                        let view = ClientState.conversation draft
                        Expect.equal view.setup.profile (Some "bypass-profile") "Session will inherit the profile"
                        Expect.isNone view.setup.permissionMode "no explicit draft choice yet"

                        let field = FormField.SettingsRow SettingsRowId.SessionPermissionMode

                        let picker =
                            draft
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured settings
                            |> apply (ClientAction.OpenSettingChoice field)

                        match picker.panel.Value.state with
                        | PanelPage.ChoicePicker { saveDefault = Some false } -> ()
                        | actual -> failtestf "Expected unchecked save-default, got %O" actual

                        Expect.equal
                            (ClientConfigTestFixture.choiceSelection picker.panel.Value)
                            (Some "auto")
                            "global Auto is the displayed choice"

                        let confirmed, effects =
                            choice
                                (ChoicePickerAction.Confirm((SettingChoice.Permission SessionPermissionMode.Auto).key))
                                picker

                        Expect.isEmpty effects "confirming for a draft is local"

                        Expect.equal
                            (ClientState.conversation confirmed).setup.permissionMode
                            (Some SessionPermissionMode.Auto)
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
                            Expect.equal setup.profile (Some "bypass-profile") "creation still selects the profile"

                            Expect.equal
                                setup.permission_mode
                                (Some SessionPermissionMode.Auto)
                                "creation sends the explicit override"
                        | actual -> failtestf "Expected a draft message, got %O" actual
                    testCase "partial default-save conditions are resolved independently"
                    <| fun () ->
                        let saveModel state = state |> openPicker |> act choose

                        let savePermissions state =
                            state
                            |> apply (
                                ClientAction.OpenSettingChoice(
                                    FormField.SettingsRow SettingsRowId.SessionPermissionMode
                                )
                            )
                            |> choice ChoicePickerAction.ToggleDefault
                            |> fst
                            |> choice (
                                ChoicePickerAction.Confirm((SettingChoice.Permission SessionPermissionMode.Ask).key)
                            )

                        let failSave save state =
                            let pending, effects = save state
                            let id, _, _ = defaultSave effects
                            refuse id "disk full" pending |> fst

                        let completeSave save state =
                            let pending, effects = save state
                            let id, _, _ = defaultSave effects
                            receive (ServerFrame.Reply(HostReply.Settings(id, settings))) pending |> fst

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
                                            HostReply.Accepted(AdmissionKind.Control, id, "root", "control-" + id, 0L)
                                        ))
                                        applied
                                    |> fst
                                else
                                    Expect.equal
                                        ((ClientState.conversation applied).Model(applied.sessions))
                                        (Some "next")
                                        "draft applied before busy save refusal"

                                    applied

                            Expect.stringContains
                                finished.notice.Value
                                "Applied to this chat; saving global default failed: A default settings save is already pending."
                                "busy default write produces explicit partial success"
                    for active in [ false; true ] do
                        testCase (sprintf "Unchecked model picker active=%b applies only the chat" active)
                        <| fun () ->
                            let state = if active then session () else initial ()

                            let state =
                                state
                                |> apply (ClientAction.OpenPanel PanelKind.Settings)
                                |> QueryResponseFixtures.configured settings

                            let selected, effects =
                                state
                                |> openPicker
                                |> apply (ClientAction.ModelPicker ModelPickerAction.ToggleDefault)
                                |> act choose

                            if active then
                                binding effects |> ignore
                            else
                                Expect.equal
                                    ((ClientState.conversation selected).Model(selected.sessions))
                                    (Some "next")
                                    "draft binding"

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
                                |> set (field (ConfigFieldId.Model ModelField.Model)) "next"
                                |> act (ClientAction.Detail DetailAction.Save)

                            Expect.isFalse
                                (requests effects
                                 |> List.exists (function
                                     | Request.Control _ -> true
                                     | _ -> false))
                                "never Bind"

                            Expect.equal
                                (ClientState.conversation selected).modelChoice
                                before.modelChoice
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
                                        HostReply.Settings(
                                            id,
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
                                (ClientState.conversation saved).modelChoice
                                before.modelChoice
                                "receipt preserves explicit override"

                            Expect.equal saved.panel.Value.name PanelKind.Settings "back to Config"
                    for saveDefault in [ false; true ] do
                        testCase (
                            sprintf "Custom model honors save-default=%b and Escape cancels its editor" saveDefault
                        )
                        <| fun () ->
                            let state =
                                config ()
                                |> openPicker
                                |> (if saveDefault then
                                        id
                                    else
                                        apply (ClientAction.ModelPicker ModelPickerAction.ToggleDefault))
                                |> apply (ClientAction.ModelPicker(ModelPickerAction.EditCustom(Some "openai")))

                            let closed = apply ClientAction.Escape state
                            Expect.equal closed.panel.Value.name PanelKind.ModelPicker "picker stays open"
                            Expect.isNone closed.panel.Value.settingField "custom entry closed"

                            let actions = ResizeArray<ClientAction>()
                            let state = set FormField.CustomModel "custom-s" state
                            let _, tree = frame 110 40 actions.Add state
                            press "Enter" (find (PanelKeys.entry PanelKind.ModelPicker FormField.CustomModel) tree)

                            let applied, effects =
                                actions
                                |> Seq.fold
                                    (fun (state, effects) action ->
                                        let next, emitted = act action state in next, effects @ emitted)
                                    (state, [])

                            if saveDefault then
                                defaultSave effects |> ignore
                            else
                                Expect.isEmpty effects "unchecked custom model applies locally"

                            Expect.equal
                                ((ClientState.conversation applied).Model(applied.sessions))
                                (Some "custom-s")
                                "explicit draft model"
                    testCase "Model picker keeps advanced limits available without configured providers"
                    <| fun () ->
                        let state =
                            config ()
                            |> openPicker
                            |> QueryResponseFixtures.configured SettingsFixtures.unconfigured

                        let screen, _ = frame 110 40 ignore state
                        Expect.stringContains screen "Setup…" "setup remains available"
                        Expect.stringContains screen "Model limits & advanced…" "advanced form remains reachable"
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
