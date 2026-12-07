module Galatea.App.PanelArchitectureTests

open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

open Galatea.App.ClientPanelTestFixture

let private palette = TerminalTheme.createForBackground None

let private keybar width state =
    let buffer, tree = ClientConfigTestFixture.drawFrame palette width 40 ignore state
    let scope = state.panel.Value.keyScope
    let bar = find (scope.key "keybar") tree
    Expect.equal bar.Bounds.Height 1 "the keybar takes one row"
    buffer, tree, bar.Bounds.Y

let private bodyTop state tree =
    (find (panelKey "scroll" state) tree).Bounds.Y

let private stableBody width pending settled =
    let buffer, tree, y = keybar width pending
    let idleBuffer, idleTree, idleY = keybar width settled
    Expect.equal (bodyTop pending tree) (bodyTop settled idleTree) "the body stays in place"
    Expect.equal y idleY "the keybar stays on the same row"
    (buffer, tree, y), (idleBuffer, idleTree, idleY)

let private receive notification state =
    ClientTransition.update 0L (ClientEvent.Received notification) state |> fst

let private statusRequest effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.HostStatus(id, None, None)) -> Some id
        | _ -> None)

let private statusWithSession =
    { QueryResponseFixtures.hostStatus with
        sessions =
            [
                {
                    session = "worker"
                    selector = "worker"
                    parent = None
                    title = Some "Worker"
                    workdir = "/project"
                    model = "test"
                    state = SessionRunState.Running
                    stepping = true
                    turn_steps = 1
                    consecutive_tool_failures = 0
                    tokens_charged = 0L
                    budget_limit = None
                    last_activity = 0L
                    tasks = []
                }
            ]
    }

let private statusState (panel: ClientPanel) =
    match panel.state with
    | PanelPage.Status local -> local
    | page -> failtestf "Expected Status, got %O" page

let private renameText (panel: ClientPanel) =
    match panel.state with
    | PanelPage.Rename local -> local.title.Text
    | page -> failtestf "Expected Rename, got %O" page

let private withScroll key position (state: ClientSnapshot) =
    let terminal = state.interaction.terminal

    let view =
        { terminal.View with
            Scrolls = terminal.View.Scrolls.Add(key, position)
            ManualScrolls = terminal.View.ManualScrolls.Add key
        }

    ClientTransition.commitTerminal { terminal with View = view } state

let tests =
    testList
        "panel architecture/unit"
        [
            testCase "Config keeps loading, saving and feedback in the keybar without moving its body"
            <| fun () ->
                let loading =
                    initial ()
                    |> openPanel PanelKind.Settings
                    |> apply (ClientAction.FocusPanelFilter FormField.SettingsFilter)

                let confirmed =
                    { loading with
                        feedback = ClientFeedback.confirm "Copied." loading.feedback
                    }

                let settled =
                    loading
                    |> receive (
                        ServerFrame.Reply(
                            (PanelRouter.activeRequest loading loading.panel.Value).Value,
                            HostReply.Settings(SettingsFixtures.defaults)
                        )
                    )

                for width in [ 48; 80; 120 ] do
                    let (buffer, _, y), _ = stableBody width confirmed settled
                    let row = buffer.RowText y
                    Expect.stringContains row "Loading… · ✓ Copied." "both statuses fit before the controls"

                    Expect.isTrue
                        (row.EndsWith("[Esc Clear filter]", System.StringComparison.Ordinal))
                        "Escape is right aligned"

                    for text, color in [ "Loading…", palette.Muted; "✓ Copied.", palette.Accent ] do
                        let x = row.IndexOf(text, System.StringComparison.Ordinal)
                        Expect.equal buffer[x, y].Style.Foreground color text

                let before = frame 120 64 ignore confirmed |> fst

                for row in
                    [
                        "Providers"
                        "Classifier model"
                        "Permission rules"
                        "Shell pass_env"
                        "MCP mounts"
                        "Lifecycle hooks"
                    ] do
                    let line =
                        before.Split('\n')
                        |> Array.find (fun line -> line.Contains(row + "  ", System.StringComparison.Ordinal))

                    Expect.stringContains line "Loading…" row

                let pending, effects =
                    settled |> act (ClientAction.StepSetting(FormField.Notifications, 1))

                Expect.isSome pending.preferencesPending "preference write started"

                let blocked =
                    pending
                    |> apply (ClientAction.BrowseSetting(FormField.Avatar AvatarSettingField.Model))

                let operation =
                    effects
                    |> List.pick (function
                        | ClientEffect.SavePreferences(id, _) -> Some id
                        | _ -> None)

                let saved, _ =
                    ClientTransition.update
                        0L
                        (ClientEvent.PreferencesSaved(operation, Ok pending.preferencesPending.Value.preferences))
                        pending

                let (buffer, _, y), _ = stableBody 80 blocked saved

                Expect.stringContains
                    (buffer.RowText y)
                    "Saving… · Saving preferences…"
                    "pending local save uses the keybar"


            testCase "Keybar prioritizes status over range, preserves tones on overflow, and keeps clean joins"
            <| fun () ->
                let scope: PanelKeyScope = { id = PanelId 1L }
                let terminal = (initial ()).interaction.terminal

                let status =
                    [
                        TerminalTheme.secondary palette "Loading… · "
                        Ui.span "✓ Copied." (TerminalTheme.foreground palette.Accent)
                    ]

                let presentation =
                    {
                        surface = PanelSurface.Sheet
                        header = PanelHeader.Title("Settings", "")
                        body = List.replicate 12 (Ui.text "Setting")
                        pinnedActions = []
                        hint = "Enter apply"
                        readers = Map.empty
                        bindShortcuts = ignore
                    }

                let draw extra =
                    let width = UiLayout.lineWidth status + TextWidth.measure "[Esc Close]" + extra

                    let bounds =
                        { Rect.Empty with
                            Width = width
                            Height = 6
                        }

                    let element =
                        PanelChrome.render
                            scope
                            palette
                            width
                            bounds.Height
                            terminal
                            "Esc Close"
                            ignore
                            ignore
                            ignore
                            None
                            []
                            status
                            presentation

                    let tree = UiLayout.arrange terminal.View "" element bounds bounds

                    let buffer =
                        ClientViewTestFixture.drawArranged
                            (TerminalTheme.theme palette)
                            terminal.View
                            ""
                            ValueNone
                            width
                            bounds.Height
                            tree

                    let bar = find (scope.key "keybar") tree
                    Expect.equal (bar.Bounds.Width, bar.Bounds.Height) (width, 1) "the keybar fills exactly one row"
                    let y = bar.Bounds.Y
                    let row = buffer.RowText y
                    Expect.equal (TextWidth.measure row) width "the rendered line uses the exact display width"

                    Expect.isTrue
                        (row.EndsWith("[Esc Close]", System.StringComparison.Ordinal))
                        "Escape stays right aligned"

                    row, buffer, y

                let clipped, buffer, y = draw -3
                Expect.stringContains clipped "Loading… · ✓ Cop…[Esc Close]" "only the status tail is ellipsized"
                Expect.equal buffer[0, y].Style.Foreground palette.Muted "loading tone"
                Expect.equal buffer[clipped.IndexOf('✓'), y].Style.Foreground palette.Accent "confirmation tone"
                Expect.equal buffer[clipped.LastIndexOf('…'), y].Style.Foreground palette.Accent "ellipsis tone"

                let narrow, _, _ = draw 4

                Expect.isTrue
                    (narrow.EndsWith(" Loading… · ✓ Copied. [Esc Close]", System.StringComparison.Ordinal))
                    "full status takes priority over the range"

                for extra in [ 13; 16 ] do
                    let row, _, _ = draw extra

                    Expect.isTrue
                        (row.EndsWith(" Loading… · ✓ Copied. 1–4/12 [Esc Close]", System.StringComparison.Ordinal))
                        "status, range and Escape appear in order with single spaces"

                    Expect.isFalse (row.Contains "Enter") "a hint that does not fit leaves no stub"

            testCase "Backdrop dim renders its pending save in the keybar without adding rows"
            <| fun () ->
                let editing =
                    ClientConfigTestFixture.config ()
                    |> apply (ClientAction.OpenSettingChoice FormField.BackdropDim)
                    |> ClientConfigTestFixture.set FormField.BackdropDim "75"

                let pending, effects =
                    act (panelMessage (PanelMsg.BackdropDim BackdropDimMsg.Save) editing) editing

                Expect.isNonEmpty effects "the preference save is in flight"
                Expect.equal pending.panel.Value.name PanelKind.BackdropDim "the editor stays open"
                let (buffer, _, y), (idleBuffer, _, idleY) = stableBody 80 pending editing
                Expect.stringContains (buffer.RowText y) "Saving…" "saving status appears in the bottom keybar"
                Expect.isFalse ((idleBuffer.RowText idleY).Contains "Saving…") "idle editor has no save status"

            testCase "History search keeps activity and a copy confirmation in the keybar"
            <| fun () ->
                let search = initial () |> openPanel PanelKind.Search

                let edited =
                    search
                    |> apply (panelMessage (PanelMsg.Search(SearchMsg.Edit(TextEditor "needle"))) search)

                let pending = edited |> apply (ClientAction.SearchHistory None)

                let confirmed =
                    { pending with
                        feedback = ClientFeedback.confirm "Copied." pending.feedback
                    }

                let settled =
                    pending
                    |> receive (
                        ServerFrame.Reply(
                            (PanelRouter.activeRequest pending pending.panel.Value).Value,
                            HostReply.History("root", HistoryResponseFixtures.page [] [] None)
                        )
                    )

                let (buffer, tree, y), (_, settledTree, _) = stableBody 48 confirmed settled

                Expect.stringContains
                    (buffer.RowText y)
                    "Searching… · ✓ Copied."
                    "search and copy feedback share the keybar"


                Expect.equal
                    (find (panelKey "query" confirmed) tree).Bounds.Y
                    (find (panelKey "query" settled) settledTree).Bounds.Y
                    "the search entry stays anchored"

            testCase "Active conditions and attention notices wrap above the body in bold attention style"
            <| fun () ->
                let state = initial () |> openPanel PanelKind.Settings
                let condition = "A connection problem needs attention before the next request."
                let attention = "Check the active connection and retry when the host is reachable."

                let state =
                    { state with
                        feedback =
                            state.feedback
                            |> ClientFeedback.report FeedbackOwner.Connection "test" None condition
                            |> ClientFeedback.select state.active.target
                            |> ClientFeedback.attention attention
                    }

                let buffer, tree, y = keybar 44 state
                let heading = (find (panelKey "heading" state) tree).Bounds
                let top = bodyTop state tree

                let status =
                    [ for row in heading.Bottom .. top - 1 -> (buffer.RowText row).Trim() ]
                    |> String.concat " "

                for message in [ condition; attention ] do
                    Expect.stringContains status ("! " + message) "the full alert is readable across rows"

                let markers =
                    [
                        for row in heading.Bottom .. top - 1 do
                            let x = (buffer.RowText row).IndexOf('!')

                            if x >= 0 then
                                yield buffer[x, row].Style
                    ]

                Expect.hasLength markers 2 "both alerts have a marker"

                for style in markers do
                    Expect.equal style.Foreground palette.Attention "attention foreground"
                    Expect.equal (style.Attributes &&& TextAttributes.Bold) TextAttributes.Bold "bold attention"

                Expect.stringContains (buffer.RowText y) "Loading…" "the keybar still shows activity"

            testCase "Profiles show loading, offline refusals and attention styling"
            <| fun () ->
                let source = initial ()

                let offline =
                    { source with
                        connection = ConnectionState.Disconnected
                    }
                    |> openPanel PanelKind.Profiles

                let screen, tree = frame 100 32 ignore offline
                Expect.stringContains screen "Reconnect to load profiles." "offline notice"
                Expect.isFalse (screen.Contains "No profiles saved yet.") "unknown list is not empty"
                let palette = TerminalTheme.createForBackground None

                Expect.isTrue
                    (nodes tree
                     |> Seq.exists (fun node ->
                         match node.Element.Node with
                         | Label(lines, Wrap) ->
                             lines
                             |> List.concat
                             |> List.exists (fun span ->
                                 span.Text.Contains("Reconnect to load profiles.")
                                 && span.Style.Foreground = palette.Attention)
                         | _ -> false))
                    "wrapped attention style"

                let opening =
                    profiles () |> apply (ClientAction.Detail(DetailAction.OpenProfile "reviewer"))

                Expect.stringContains
                    (frame 100 32 ignore opening |> fst)
                    "Loading profile…"
                    "detail has an explicit loading state"

            testCase "Path picker resumes a covered initial read and wraps the new read's error"
            <| fun () ->
                let picker =
                    ClientState.create "/project" "draft"
                    |> apply (ClientAction.BrowseSetting(FormField.Session SettingField.Workdir))

                let screen state = frame 48 40 ignore state |> fst
                Expect.stringContains (screen picker) "Reading local filesystem…" "initial request is active"
                Expect.isFalse ((screen picker).Contains "No matching items.") "no false empty list"
                let covered = picker |> openPanel PanelKind.Notice
                let resumed, effects = act ClientAction.Escape covered

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.ReadPathPicker(id, _) -> Some id
                        | _ -> None)

                let reason =
                    "The remote filesystem could not complete the request because the mount is unavailable."

                let failed, _ =
                    ClientTransition.update 0L (ClientEvent.PathPickerRead(id, Error reason)) resumed

                let view = screen failed
                Expect.stringContains view "The remote filesystem" "beginning of filesystem error"
                Expect.stringContains view "unavailable." "wrapped ending of filesystem error"

            testCase "Hub deletion shows activity beside feedback and removes confirmation buttons"
            <| fun () ->
                let pending =
                    sessions ()
                    |> apply (ClientAction.Detail(DetailAction.ConfirmSessionDelete "root"))
                    |> apply (ClientAction.Detail DetailAction.AcceptHubConfirmation)

                let during =
                    { pending with
                        feedback = ClientFeedback.confirm "Copied." pending.feedback
                    }

                let screen, _ = frame 110 40 ignore during

                for word in [ "Deleting…"; "Deleting session…"; "✓ Copied." ] do
                    Expect.stringContains screen word "in-flight delete"

                for word in [ "[Force delete]"; "[Cancel]"; "Enter confirm focused" ] do
                    Expect.isFalse (screen.Contains word) "no inactive controls"

                let offline =
                    { ClientState.create "/project" "draft" with
                        connection = ConnectionState.Disconnected
                    }
                    |> openPanel PanelKind.Hub

                Expect.stringContains (frame 110 40 ignore offline |> fst) "Reconnect to load sessions." "offline Hub"

            testCase "Offline Tools explains read-only rows and refresh refusal"
            <| fun () ->
                let catalog = tools ()

                let offline =
                    { catalog with
                        connection = ConnectionState.Disconnected
                    }

                let refreshed = offline |> apply ClientAction.SearchCapabilities
                let screen, _ = frame 110 40 ignore refreshed

                for word in [ "Read only · offline"; "Reconnect to refresh tools." ] do
                    Expect.stringContains screen word "offline tools"

                Expect.isFalse (screen.Contains "Space/Enter toggle") "footer does not advertise edits"

            testCase "A failed tool catalog keeps its full error visible in the attention color"
            <| fun () ->
                let message =
                    "The catalog could not load selection data because the configured service refused the request."

                let catalog =
                    tools ()
                    |> ClientConversations.change "root" (fun view ->
                        { view with
                            capabilities =
                                view.capabilities
                                |> Option.map (fun page ->
                                    { page with
                                        status = CapabilityStatus.Failed
                                        notice = Some message
                                    })
                        })

                let screen, tree = frame 60 40 ignore catalog
                Expect.stringContains screen "refused the request." "wrapped ending of the error"
                Expect.isFalse (screen.Contains "Space/Enter toggle") "failed catalog is read-only"
                let palette = TerminalTheme.createForBackground None

                Expect.isTrue
                    (nodes tree
                     |> Seq.exists (fun node ->
                         match node.Element.Node with
                         | Label(lines, Wrap) ->
                             lines
                             |> List.concat
                             |> List.exists (fun span ->
                                 span.Text = message && span.Style.Foreground = palette.Attention)
                         | _ -> false))
                    "tool failure style"

            testCase "Ctrl+G recovers a form edit in the conversation that opened the editor"
            <| fun () ->
                let profiles =
                    initial ()
                    |> PanelRouter.openPanel (PanelPage.Profiles(ProfilesModel.Create []))
                    |> apply (ClientAction.Detail DetailAction.NewProfile)

                let field = FormField.Detail(ConfigFieldId.Profile ProfileField.SystemPrompt)

                let fieldKey =
                    profiles.panel.Value.ControlKey(PanelKeys.entry PanelKind.ProfileDetail field)

                let action = ResizeArray<ClientAction>()
                let _, tree = frame 110 40 action.Add profiles
                press "Ctrl+G" (find fieldKey tree)

                let started, effects = profiles |> act (Seq.exactlyOne action)

                let target, version =
                    effects
                    |> List.pick (function
                        | ClientEffect.OpenExternalEditor(target, version, _, _) -> Some(target, version)
                        | _ -> None)

                let other = started |> apply (ClientAction.NewSession "elsewhere")

                let returned, effects =
                    ClientTransition.update
                        0L
                        (ClientEvent.ExternalEditFinished(target, version, Ok "edited role"))
                        other

                Expect.isEmpty effects "recovery sends no host effects"
                Expect.equal returned.active other.active "the new conversation stays active"

                Expect.isFalse
                    (returned.recoveredDrafts
                     |> List.exists (fun (_, draft) -> ClientDrafts.visibleRecovery draft returned))
                    "the new conversation cannot see the recovered text"

                let original = returned |> apply (ClientAction.SelectSession "root")

                let drafts =
                    original.recoveredDrafts
                    |> List.filter (fun (_, draft) -> ClientDrafts.visibleRecovery draft original)

                Expect.hasLength drafts 1 "the original conversation owns the recovered draft"
                let _, draft = List.exactlyOne drafts
                Expect.equal draft.surface profiles.active "the draft retains its original surface"
                Expect.equal draft.editor.Text "edited role" "Alerts retain the external editor text"

            testCase "path and choice models complete without a caller"
            <| fun () ->
                let options =
                    {
                        label = "Output location"
                        kind = PathPickerKind.Folder
                        clearable = true
                    }

                let picker = PathPicker.init PathPickerDestination.FooterWorkdir options "" "/work"
                let _, clear = PathPicker.update PathPickerAction.Clear picker
                Expect.equal clear (PathPickerCommand.Complete PathPickerOutcome.Cleared) "the picker reports clear"
                let _, cancel = PathPicker.update PathPickerAction.Cancel picker

                Expect.equal
                    cancel
                    (PathPickerCommand.Complete PathPickerOutcome.Cancelled)
                    "the picker reports cancellation"

                let path = "/project/output"
                let picker = PathPicker.beginRead "active" PathTravel.Submit picker

                let pending, ignored =
                    PathPicker.received "obsolete" (Ok(PathPickerReadResult.Selected path)) picker

                Expect.equal pending.reading picker.reading "a stale reply cannot consume the current read"
                Expect.equal ignored PathPickerCommand.Stay "a stale reply cannot select a path"

                let ready, selected =
                    PathPicker.received "active" (Ok(PathPickerReadResult.Selected path)) picker

                Expect.isNone ready.reading "accepting a read retires it"

                Expect.equal
                    selected
                    (PathPickerCommand.Complete(PathPickerOutcome.Selected path))
                    "returns only the path"

                let value =
                    {
                        key = "wide"
                        label = "Wide"
                        description = "Use wider columns"
                    }

                let picker =
                    ChoicePicker.init ChoiceDestination.ThemeShortcut "Width" [ value ] None

                let _, selected = ChoicePicker.update (ChoicePickerAction.Confirm value.key) picker
                Expect.equal selected (Some(ChoiceOutcome.Confirmed value)) "returns the selected value"

            testCase "a busy preference write keeps the rejected choice in its Dock"
            <| fun () ->
                let config = initial () |> openPanel PanelKind.Settings

                let pending, effects =
                    config |> act (ClientAction.StepSetting(FormField.BackdropDim, 1))

                let operation =
                    effects
                    |> List.pick (function
                        | ClientEffect.SavePreferences(id, _) -> Some id
                        | _ -> None)

                let dock = pending |> apply (ClientAction.OpenSettingChoice FormField.Notifications)

                let confirm =
                    panelMessage (PanelMsg.ChoicePicker(ChoicePickerAction.Confirm "bell")) dock

                let rejected, effects = dock |> act confirm
                Expect.equal rejected.panel.Value.scope dock.panel.Value.scope "the same Dock stays open"
                Expect.isSome rejected.panel.Value.notice "the refusal is visible"
                Expect.isEmpty effects "a busy writer emits no additional save"

                let settled, _ =
                    ClientTransition.update
                        0L
                        (ClientEvent.PreferencesSaved(operation, Ok rejected.preferencesPending.Value.preferences))
                        rejected

                let accepted, effects = settled |> act confirm
                Expect.equal accepted.panel.Value.scope config.panel.Value.scope "retry returns to the same Config"

                Expect.isTrue
                    (effects
                     |> List.exists (function
                         | ClientEffect.SavePreferences(_, value) -> value.notifications = NotificationMode.Bell
                         | _ -> false))
                    "the retry submits the selected preference"

            testCase "a busy preference write keeps a theme choice in its Dock"
            <| fun () ->
                let config = initial () |> openPanel PanelKind.Settings

                let pending, effects =
                    config |> act (ClientAction.StepSetting(FormField.BackdropDim, 1))

                let operation =
                    effects
                    |> List.pick (function
                        | ClientEffect.SavePreferences(id, _) -> Some id
                        | _ -> None)

                let dock = pending |> apply (ClientAction.OpenSettingChoice FormField.Theme)

                let confirm =
                    panelMessage (PanelMsg.ChoicePicker(ChoicePickerAction.Confirm "light")) dock

                let rejected, effects = dock |> act confirm
                Expect.equal rejected.panel.Value.scope dock.panel.Value.scope "the same Dock stays open"
                Expect.isSome rejected.panel.Value.notice "the refusal is visible"
                Expect.isEmpty effects "a busy writer emits no additional save"

                let settled, _ =
                    ClientTransition.update
                        0L
                        (ClientEvent.PreferencesSaved(operation, Ok rejected.preferencesPending.Value.preferences))
                        rejected

                let accepted, effects = settled |> act confirm
                Expect.equal accepted.panel.Value.scope config.panel.Value.scope "retry returns to the same Config"

                Expect.isTrue
                    (effects
                     |> List.exists (function
                         | ClientEffect.SavePreferences(_, value) -> value.theme = ClientTheme.Light
                         | _ -> false))
                    "the retry submits the selected preference"

            testCase "a deleted profile leaves its path picker open with a refusal"
            <| fun () ->
                let profiles =
                    initial ()
                    |> PanelRouter.openPanel (PanelPage.Profiles(ProfilesModel.Create [ "review" ]))

                let picker, effects =
                    profiles
                    |> act (ClientAction.Detail(DetailAction.StartProfileNamed("review", true)))

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.ReadPathPicker(id, _) -> Some id
                        | _ -> None)

                let picker =
                    PanelRouter.map
                        (fun panel ->
                            match panel.state with
                            | PanelPage.Profiles local ->
                                { panel with
                                    state = PanelPage.Profiles { local with names = [] }
                                }
                            | _ -> panel)
                        picker

                let rejected, effects =
                    ClientTransition.update
                        0L
                        (ClientEvent.PathPickerRead(id, Ok(PathPickerReadResult.Selected "/project")))
                        picker

                Expect.equal rejected.active picker.active "the deleted profile cannot start a draft"
                Expect.equal rejected.panel.Value.scope picker.panel.Value.scope "the picker remains open"

                match rejected.panel.Value.state with
                | PanelPage.PathPicker local ->
                    Expect.isNone local.reading "the rejected result retires the read"
                    Expect.isSome local.notice "the reason is shown in the picker"
                | _ -> failtest "Expected the path picker"

                Expect.isEmpty effects "no mutation or load is sent"

            testCase "configured users can launch guided Setup from Config"
            <| fun () ->
                let loading = initial () |> openPanel PanelKind.Settings

                let config =
                    receive
                        (ServerFrame.Reply(
                            (PanelRouter.activeRequest loading loading.panel.Value).Value,
                            HostReply.Settings(SettingsFixtures.defaults)
                        ))
                        loading

                let filtered = config |> set FormField.SettingsFilter "Configure provider"

                Expect.stringContains
                    (frame 110 40 ignore filtered |> fst)
                    "Configure provider & model"
                    "available with a default"

                let opened, _ =
                    invoke "Enter" (panelKey (PanelList.SettingsFields.terminalKey) filtered) filtered

                Expect.equal opened.setup.Value.mode SetupWizard.Onboarding "full wizard"
                Expect.equal opened.panel.Value.state.surface PanelSurface.Fullscreen "Setup owns the visible panel"

                Expect.equal
                    (opened.coveredPanels |> List.map (fst >> _.scope))
                    [ config.panel.Value.scope ]
                    "Config stays underneath"

                let returned = opened |> apply ClientAction.Escape
                Expect.equal returned.panel.Value.scope config.panel.Value.scope "Escape restores Config"

            testCase "Setup covers Config directly when opened from its model picker"
            <| fun () ->
                let config =
                    initial ()
                    |> openPanel PanelKind.Settings
                    |> set FormField.SettingsFilter "model"

                let configScroll = config.panel.Value.ControlKey "scroll"
                let config = config |> withScroll configScroll 3
                let model = config |> apply ClientAction.OpenModelSettings

                let setup =
                    model |> apply (panelMessage (PanelMsg.ModelPicker ModelPickerMsg.Setup) model)

                Expect.isSome setup.setup "Setup opens"
                Expect.equal setup.panel.Value.name PanelKind.Setup "Setup replaces the picker"

                Expect.equal
                    (setup.coveredPanels |> List.map (fst >> _.scope))
                    [ config.panel.Value.scope ]
                    "Config remains underneath the wizard"

                Expect.equal setup.focusOrigin.region FocusRegion.Panel "Setup uses the panel focus region"

                Expect.equal
                    (setup.focusOrigin.key |> Option.bind PanelKeyScope.tryOwner)
                    (Some setup.panel.Value.scope)
                    "focus belongs to Setup"

                let returned = setup |> apply ClientAction.Escape
                Expect.equal returned.panel.Value.scope config.panel.Value.scope "Escape restores the original Config"
                Expect.equal returned.interaction.terminal.View.Scrolls[configScroll] 3 "Config scroll survives"

                Expect.equal
                    (ClientState.pageText FormField.SettingsFilter "" returned)
                    "model"
                    "the Config filter survives"

            testCase "a profile save updates the covered list and editor"
            <| fun () ->
                let profiles =
                    initial ()
                    |> PanelRouter.openPanel (PanelPage.Profiles(ProfilesModel.Create [ "first" ]))
                    |> set FormField.ProfileFilter "fir"

                let editor =
                    profiles
                    |> apply (ClientAction.Detail DetailAction.NewProfile)
                    |> set (FormField.Detail(ConfigFieldId.Profile ProfileField.Name)) "second"

                let pending, effects =
                    editor
                    |> act (panelMessage (PanelMsg.Profiles(ListInput.Invoke DetailAction.Save)) editor)

                let id, profile =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.Profile(id, ProfileRequest.Save profile)) -> Some(id, profile)
                        | _ -> None)

                let writing, _ = frame 100 32 ignore pending
                Expect.stringContains writing "Saving…" "write is in progress"
                Expect.isFalse (writing.Contains "[Save]") "no duplicate submission"
                let cover = pending |> openPanel PanelKind.Notice

                let saved =
                    cover
                    |> receive (ServerFrame.Reply(id, HostReply.Profile(ProfileReply.Saved profile)))

                Expect.equal saved.panel.Value.scope cover.panel.Value.scope "the foreground panel stays open"

                let editor, _ = saved.coveredPanels.Head

                match editor.state with
                | PanelPage.ProfileDetail {
                                              mode = ProfileDetail.Edit("second", _)
                                          } ->
                    Expect.isNone (PanelRouter.activeRequest saved editor) "the saved editor settles while covered"

                    Expect.equal
                        editor.notice
                        (Some(PanelNotice.Info "Profile saved."))
                        "confirmation belongs to the originating profile"
                | _ -> failtest "Expected the saved editor"

                let list, _ = saved.coveredPanels[1]

                match list.state with
                | PanelPage.Profiles local ->
                    Expect.equal local.names [ "first"; "second" ] "the covered list includes the saved profile"
                    Expect.equal local.filter.Text "fir" "the covered filter retains its text"
                | _ -> failtest "Expected the covered Profiles list"

            testCase "Tools starts one read on activation and loads for the next conversation"
            <| fun () ->
                let capabilities effects =
                    effects
                    |> List.choose (function
                        | ClientEffect.Send(Request.Settings(_, SettingsRequest.Capabilities query)) -> Some query
                        | _ -> None)

                let opened, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Tools)
                Expect.hasLength (capabilities effects) 1 "activation loads one tool page"

                let _, effects = opened |> act (ClientAction.FocusPanelList PanelList.Capabilities)

                Expect.isEmpty (capabilities effects) "unrelated transitions do not initiate another read"

                let other =
                    opened
                    |> apply (ClientAction.NewSession "another")
                    |> act (ClientAction.OpenPanel PanelKind.Tools)

                let queries = capabilities (snd other)
                Expect.hasLength queries 1 "a new conversation gets its own first read"
                Expect.isNone queries.Head.session_id "the new conversation is a draft"

            testCase "keys, scroll state and readers belong to the instance across cover, close and replace"
            <| fun () ->
                let first = initial () |> openPanel PanelKind.Status
                let parent = first.panel.Value
                let parentKey = parent.ControlKey "scroll"

                let first = first |> withScroll "conversation" 3 |> withScroll parentKey 7
                let second = PanelRouter.openPanel (PanelPage.Status StatusPanelState.init) first
                let child = second.panel.Value
                let childKey = child.ControlKey "scroll"

                Expect.equal (PanelKeyScope.tryOwner parentKey) (Some parent.scope) "parent key has its owner"
                Expect.equal (PanelKeyScope.tryOwner childKey) (Some child.scope) "child key has its owner"
                Expect.notEqual childKey parentKey "same local key in distinct instances"
                Expect.isFalse (second.interaction.terminal.View.Scrolls.ContainsKey childKey) "new panel has no offset"

                let parentReader = ReaderKey.Panel(parent.scope, parent.owner, parent.name, None)
                let childReader = ReaderKey.Panel(child.scope, child.owner, child.name, None)

                let orphanScope: PanelKeyScope = { id = PanelId 999L }
                let orphan = orphanScope.key "scroll"
                let second = second |> withScroll childKey 11 |> withScroll orphan 17

                let second =
                    { second with
                        interaction =
                            { second.interaction with
                                readers = Map.ofList [ parentReader, TranscriptState(); childReader, TranscriptState() ]
                            }
                    }

                let restored = second |> apply ClientAction.ClosePanel
                let view = restored.interaction.terminal.View
                Expect.equal restored.panel.Value.scope parent.scope "the original instance returns"
                Expect.equal view.Scrolls[parentKey] 7 "the lower offset survives"
                Expect.isTrue (view.ManualScrolls.Contains parentKey) "the lower manual scroll survives"
                Expect.isFalse (view.Scrolls.ContainsKey childKey) "closed instance scroll is evicted"
                Expect.isFalse (view.Scrolls.ContainsKey orphan) "the live stack prunes orphaned view keys"
                Expect.sequenceEqual (Map.keys restored.interaction.readers) [ parentReader ] "closed reader is evicted"

                let replacement =
                    PanelRouter.replaceTop (PanelPage.Status StatusPanelState.init) restored

                Expect.notEqual replacement.panel.Value.scope parent.scope "replacement gets its own ID"

                Expect.equal
                    replacement.interaction.terminal.View.Scrolls
                    (Map.ofList [ "conversation", 3 ])
                    "only the conversation remains"

                Expect.isFalse
                    (replacement.interaction.terminal.View.ManualScrolls.Contains parentKey)
                    "replaced manual scroll is evicted"

                Expect.isEmpty replacement.interaction.readers "replaced reader is evicted"

            testCase "Status keeps focus on the scroll area as host lists arrive"
            <| fun () ->
                let opened, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Status)
                let scope = opened.panel.Value.keyScope
                let scroll = scope.key "scroll"
                Expect.equal opened.focusOrigin.key (Some scroll) "initial focus is on scroll while loading"

                let empty =
                    { QueryResponseFixtures.hostStatus with
                        sessions = []
                    }

                let received =
                    opened
                    |> receive (ServerFrame.Reply(statusRequest effects, HostReply.HostStatus(empty)))

                Expect.equal received.focusOrigin.key (Some scroll) "empty reply keeps focus on scroll"
                Expect.equal (statusState received.panel.Value).snapshot (Some empty) "empty reply is retained"

                let refreshed, effects = received |> act (ClientAction.OpenPanel PanelKind.Status)

                let received =
                    refreshed
                    |> receive (ServerFrame.Reply(statusRequest effects, HostReply.HostStatus(statusWithSession)))

                Expect.isNone
                    (PanelRouter.activeRequest received received.panel.Value)
                    "the matching reply retires the request"

                Expect.equal received.focusOrigin.key (Some scroll) "the reply preserves focus"

                let _, tree = frame 80 24 ignore received
                let targets = UiLayout.focusables (UiFocus.scopeOf tree) ""

                Expect.isTrue
                    (targets |> List.exists (fun target -> target.Key = scope.key "sessions"))
                    "list is reachable"

            testCase "Status accepts its pending reply while covered and restores scroll focus"
            <| fun () ->
                let opened, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Status)
                let scope = opened.panel.Value.keyScope
                let covered = opened |> openPanel PanelKind.Rename

                let accepted =
                    covered
                    |> receive (ServerFrame.Reply(statusRequest effects, HostReply.HostStatus(statusWithSession)))

                let parent, _ = accepted.coveredPanels.Head

                Expect.equal accepted.panel.Value.scope covered.panel.Value.scope "reply does not switch pages"
                Expect.equal accepted.focusOrigin covered.focusOrigin "reply does not steal active focus"
                Expect.equal (statusState parent).snapshot (Some statusWithSession) "covered instance accepted reply"

                let restored = accepted |> apply ClientAction.ClosePanel
                Expect.equal restored.focusOrigin.key (Some(scope.key "scroll")) "covered scroll focus is restored"

            testCase "a covered Status preserves its top viewport when the Session list arrives"
            <| fun () ->
                let opened, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Status)
                let scope = opened.panel.Value.keyScope

                let covered =
                    opened |> withScroll (scope.key "scroll") 0 |> openPanel PanelKind.Rename

                let restored =
                    covered
                    |> receive (ServerFrame.Reply(statusRequest effects, HostReply.HostStatus(statusWithSession)))
                    |> apply ClientAction.ClosePanel

                Expect.equal restored.focusOrigin.key (Some(scope.key "scroll")) "focus returns to the scroll area"
                let screen, _ = frame 40 10 ignore restored
                Expect.stringContains screen "Session" "the top section is visible"
                Expect.isFalse (screen.Contains "Active sessions") "the viewport stays at the top"

            testCase "Status reconnect discards covered host data and fetches a fresh snapshot on return"
            <| fun () ->
                let opened, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Status)
                let oldId = statusRequest effects

                let covered =
                    opened
                    |> receive (ServerFrame.Reply(oldId, HostReply.HostStatus(statusWithSession)))
                    |> openPanel PanelKind.Rename

                let disconnected, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "offline") covered

                let reconnected, effects =
                    ClientTransition.update 0L ClientEvent.Reconnected disconnected

                Expect.isNone (statusState (fst reconnected.coveredPanels.Head)).snapshot "covered host data expires"

                Expect.isFalse
                    (effects
                     |> List.exists (function
                         | ClientEffect.Send(Request.HostStatus _) -> true
                         | _ -> false))
                    "covered Status does not fetch until it returns"

                let restored, effects = reconnected |> act ClientAction.ClosePanel
                let freshId = statusRequest effects
                Expect.notEqual freshId oldId "return starts a fresh query"
                Expect.isNone (statusState restored.panel.Value).snapshot "obsolete host rows are absent"

                let accepted =
                    restored
                    |> receive (ServerFrame.Reply(freshId, HostReply.HostStatus(statusWithSession)))

                Expect.equal
                    (statusState accepted.panel.Value).snapshot
                    (Some statusWithSession)
                    "fresh host data arrives"

                let disconnected, _ =
                    ClientTransition.update 0L (ClientEvent.Disconnected "offline again") accepted

                let active, effects =
                    ClientTransition.update 0L ClientEvent.Reconnected disconnected

                Expect.isNone (statusState active.panel.Value).snapshot "active host data also expires"
                Expect.notEqual (statusRequest effects) freshId "active Status fetches as soon as it reconnects"

            testCase "Status merges task pages by ID and drops a superseded continuation"
            <| fun () ->
                let opened, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Status)

                let page tasks cursor =
                    let row =
                        { statusWithSession.sessions.Head with
                            tasks =
                                tasks
                                |> List.map (fun task ->
                                    {
                                        task_id = task
                                        name = task
                                        state = HostTaskState.Running
                                        elapsed_ms = None
                                    })
                        }

                    { statusWithSession with
                        sessions = [ row ]
                        cursor = cursor
                    }

                let deliver id page =
                    ClientTransition.update 0L (ClientEvent.Received(ServerFrame.Reply(id, HostReply.HostStatus(page))))

                let partial, effects =
                    opened |> deliver (statusRequest effects) (page [ "a" ] (Some "next"))

                let nextId =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.HostStatus(id, Some "next", _)) -> Some id
                        | _ -> None)

                let select =
                    panelMessage (PanelMsg.Status(StatusMsg.Select(StatusList.Sessions, "worker:a"))) partial

                let selected = apply select partial
                let scroll = selected.panel.Value.ControlKey "scroll"

                let scrolling =
                    selected
                    |> ClientTransition.commitTerminal
                        { selected.interaction.terminal with
                            FocusedKey = scroll
                        }

                let accepted, effects = scrolling |> deliver nextId (page [ "a"; "b" ] None)
                Expect.equal accepted.focusOrigin.key (Some scroll) "continuation preserves scroll focus"
                Expect.isEmpty effects "final page completes"
                let local = statusState accepted.panel.Value

                Expect.equal
                    (local.snapshot.Value.sessions.Head.tasks |> List.map _.task_id)
                    [ "a"; "b" ]
                    "overlapping task IDs are shown once"

                Expect.equal local.selected[StatusList.Sessions] "worker:a" "selection retained"
                let refreshed, effects = ClientState.initializePanel selected.panel.Value selected
                let fresh = statusRequest effects
                let stale, effects = refreshed |> deliver nextId (page [ "stale" ] (Some "bad"))
                Expect.isEmpty effects "obsolete page cannot schedule another request"
                Expect.equal (PanelRouter.activeRequest stale stale.panel.Value) (Some fresh) "refresh owns panel"
                let final, _ = stale |> deliver fresh (page [ "fresh" ] None)

                Expect.equal
                    ((statusState final.panel.Value).snapshot.Value.sessions.Head.tasks
                     |> List.map _.task_id)
                    [ "fresh" ]
                    "refresh replaces old pages"

                let newestFirst, _ = refreshed |> deliver fresh (page [ "fresh" ] None)
                let late, effects = newestFirst |> deliver nextId (page [ "stale" ] (Some "bad"))
                Expect.isEmpty effects "old pages cannot resume after refresh completes"

                Expect.equal
                    (statusState late.panel.Value)
                    (statusState newestFirst.panel.Value)
                    "refresh stays visible"

            testCase "a Session command leaves a Status read with its panel"
            <| fun () ->
                let opened, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Status)
                let statusId = statusRequest effects
                let waiting, effects = opened |> act ClientAction.StopAgent

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.Control(id, ControlRequest.Cancel _)) -> Some id
                        | _ -> None)

                Expect.equal
                    (PanelRouter.activeRequest waiting waiting.panel.Value)
                    (Some statusId)
                    "the Session command does not own the panel"

                let refused =
                    waiting
                    |> receive (
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.Refused
                                text = "Refused"
                            }
                    )

                Expect.isFalse (refused.pending.ContainsKey id) "the Session command settles"
                Expect.isNone refused.panel.Value.notice "the Session command does not leave a panel notice"

                let settled =
                    refused
                    |> receive (ServerFrame.Reply(statusId, HostReply.HostStatus(statusWithSession)))

                Expect.isNone (PanelRouter.activeRequest settled settled.panel.Value) "the read settles"

                Expect.equal
                    (statusState settled.panel.Value).snapshot
                    (Some statusWithSession)
                    "Status accepts its reply"

            testCase "reopened Status refuses the first instance's actual in-flight reply"
            <| fun () ->
                let first, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Status)
                let firstId = statusRequest effects
                let closed = first |> apply ClientAction.ClosePanel
                let second, effects = closed |> act (ClientAction.OpenPanel PanelKind.Status)
                let secondId = statusRequest effects
                Expect.notEqual secondId firstId "each instance sent its own request"
                Expect.isTrue (second.pending.ContainsKey firstId) "the first request is still awaiting its real reply"

                let stale =
                    second
                    |> receive (ServerFrame.Reply(firstId, HostReply.HostStatus(statusWithSession)))

                Expect.isNone (statusState stale.panel.Value).snapshot "the obsolete reply leaves the new panel empty"

                Expect.equal
                    (PanelRouter.activeRequest stale stale.panel.Value)
                    (Some secondId)
                    "the current request remains in flight"

                let accepted =
                    stale
                    |> receive (ServerFrame.Reply(secondId, HostReply.HostStatus(statusWithSession)))

                Expect.equal
                    (statusState accepted.panel.Value).snapshot
                    (Some statusWithSession)
                    "the current reply lands"

            testCase "Rename tracks late Session titles until the user changes the text"
            <| fun () ->
                let notify title =
                    receive (ServerFrame.Event(HostEvent.Session { root with title = Some title }))

                let opened = initial () |> openPanel PanelKind.Rename
                let moved, cursorEffects = routeFocused "Left" opened
                Expect.isEmpty cursorEffects "moving the cursor sends no request"
                let renamed = moved |> notify "New host title"

                Expect.equal
                    (renameText renamed.panel.Value)
                    "New host title"
                    "cursor movement keeps title synchronization"

                let edited, _ = typeFocused "!" renamed
                let covered = edited |> openPanel PanelKind.Status |> notify "Another host title"
                let returned = covered |> apply ClientAction.ClosePanel
                Expect.equal (renameText returned.panel.Value) "New host title!" "an edited draft survives a late title"

            testCase "an untouched Rename input clears when the host removes the title"
            <| fun () ->
                let opened =
                    initial ()
                    |> receive (ServerFrame.Event(HostEvent.Session { root with title = Some "Host title" }))
                    |> openPanel PanelKind.Rename

                Expect.equal (renameText opened.panel.Value) "Host title" "the previous title was loaded"
                let covered = opened |> openPanel PanelKind.Status

                let refreshed =
                    covered
                    |> receive (ServerFrame.Event(HostEvent.Session { root with title = None }))

                let returned = refreshed |> apply ClientAction.ClosePanel
                Expect.equal (renameText returned.panel.Value) "" "the untouched editor follows the cleared title"

            testCase "switching the Rewind preview retires preparation for the previous prompt"
            <| fun () ->
                let a = HistoryResponseFixtures.user "root" "A" None 1L "First"
                let b = HistoryResponseFixtures.user "root" "B" (Some "A") 2L "Second"

                let opened =
                    initial ()
                    |> receive (ServerFrame.Event(HostEvent.Message a))
                    |> receive (ServerFrame.Event(HostEvent.Message b))
                    |> openPanel PanelKind.Rewind

                let prepare input (effects: ClientEffect list) =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.ReadHistory(id,
                                                                {
                                                                    view = HistoryReadView.InputDraft record
                                                                })) when record.value = input -> Some id
                        | _ -> None)

                let preparing, effects = routeFocused "Enter" opened
                let readB = prepare "B" effects
                let selecting, effects = routeFocused "Up" preparing
                Expect.isEmpty effects "moving the preview sends no request"
                Expect.equal (ClientState.rewindTarget selecting) (Some "input:A") "the preview moves to A"
                Expect.isFalse selecting.pending[readB].current "B is retired before the reply"
                Expect.isFalse (ClientState.rewindBusy selecting) "A can be submitted immediately"

                let preparing, effects = routeFocused "Enter" selecting
                let readA = prepare "A" effects

                let reply id input text =
                    ClientEvent.Received(
                        ServerFrame.Reply(
                            id,
                            HostReply.History("root", HistoryReply.InputDraft { input = input; text = text })
                        )
                    )

                let stale, effects = ClientTransition.update 0L (reply readB "B" "Second") preparing
                Expect.isEmpty effects "the late draft cannot commit B"

                Expect.equal
                    (PanelRouter.activeRequest stale stale.panel.Value)
                    (Some readA)
                    "the current preparation stays active"

                let _, effects = ClientTransition.update 0L (reply readA "A" "First") stale

                Expect.isTrue
                    (effects
                     |> List.exists (function
                         | ClientEffect.Send(Request.Control(_, ControlRequest.Rewind("root", "A"))) -> true
                         | _ -> false))
                    "only the currently previewed input is committed"

            testCase "Rename owns the editor and submits through Enter and Ctrl+S"
            <| fun () ->
                let opened = initial () |> openPanel PanelKind.Rename
                let scope = opened.panel.Value.keyScope
                Expect.equal opened.focusOrigin.key (Some(scope.key "title")) "initial focus comes from the slice"

                let typed, _ = typeFocused "edited" opened
                let expected = renameText typed.panel.Value
                Expect.equal expected (renameText opened.panel.Value + "edited") "text reaches the local editor"
                Expect.equal typed.interaction.editors opened.interaction.editors "conversation editors are independent"

                for key in [ "Enter"; "Ctrl+S" ] do
                    let _, effects = routeFocused key typed

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Rename(_, body)) ->
                                 body.session_id = "root" && body.title = expected
                             | _ -> false))
                        (key + " submits the edited title")

                let buttonActions = clickActions 110 (scope.key "rename") typed

                Expect.equal
                    buttonActions
                    [ ClientAction.PanelMessage(scope.id, PanelMsg.Rename RenameMsg.Submit) ]
                    "the button emits the same local submit"

                let closed, _ = routeFocused "Esc" typed
                let reopened = closed |> openPanel PanelKind.Rename
                Expect.notEqual reopened.panel.Value.scope scope.id "reopened editor has a fresh ID"

                Expect.equal
                    (renameText reopened.panel.Value)
                    (renameText opened.panel.Value)
                    "unsubmitted draft was local"

                let stale, effects =
                    act (ClientAction.PanelMessage(scope.id, PanelMsg.Rename RenameMsg.Submit)) reopened

                Expect.equal stale reopened "a queued gesture cannot reach the successor"
                Expect.isEmpty effects "a stale submission cannot reach the host"

            testCase "Close and Leave declare destructive metadata and route their focused action"
            <| fun () ->
                for kind in [ PanelKind.Close; PanelKind.Leave ] do
                    let opened = initial () |> openPanel kind
                    Expect.isTrue opened.panel.Value.state.meta.destructive "feature metadata marks confirmation"

                    let input =
                        AvatarDirectorBridge.observe 0L 0. 0 0. 120. (DirectorInput.project opened)

                    Expect.isTrue input.HasDestructiveConfirm "avatar sees declared metadata"

                    let performance, _ =
                        Galatea.Avatar.AvatarDirector.step input Galatea.Avatar.AvatarDirector.initial

                    Expect.equal performance.Pose Galatea.Avatar.PoseSlot.Fluster "the declared state drives the pose"

                    let _, effects = routeFocused "Enter" opened

                    match kind with
                    | PanelKind.Close ->
                        Expect.isTrue
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Control(_, ControlRequest.Close "root")) -> true
                                 | _ -> false))
                            "Close submits the scoped session control"
                    | _ -> Expect.contains effects ClientEffect.Quit "Leave defaults to keeping work"

            testCase "Context and Call keep their focus and readers with their own instances"
            <| fun () ->
                let context, effects = initial () |> act (ClientAction.OpenPanel PanelKind.Context)

                Expect.equal
                    context.focusOrigin.key
                    (Some(panelKey "scroll" context))
                    "Context opens on its scroll area"

                let request =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.Context })) -> Some id
                        | _ -> None)

                let call =
                    context
                    |> apply (ClientAction.VisitSession("root", SessionDestination.Call(CallRef.Call "call-1")))

                let screen, tree = frame 80 24 ignore call
                Expect.stringContains screen "Waiting for task details." "pending call explains the wait"
                Expect.isFalse (screen.Contains "Result: Unavailable") "pending call omits the empty result"
                let targets = UiLayout.focusables (UiFocus.scopeOf tree) ""

                let fallback =
                    targets |> List.filter (fun target -> target.Key <> panelKey "reader-call" call)

                Expect.equal
                    (FocusResolver.resolve (PanelRouter.focusCandidates call.panel.Value) fallback
                     |> Option.map _.Key)
                    (Some(panelKey "scroll" call))
                    "Call falls back to its own scroll area"

                let received =
                    call
                    |> receive (
                        ServerFrame.Reply(
                            request,
                            HostReply.History("root", HistoryReply.Context QueryResponseFixtures.context)
                        )
                    )

                match received.panel.Value.state with
                | PanelPage.Call local -> Expect.equal local.callId "call-1" "the Context reply leaves the call intact"
                | page -> failtestf "Expected Call, got %O" page

                let restored = received |> apply ClientAction.ClosePanel

                match restored.panel.Value.state with
                | PanelPage.Context breakdown ->
                    Expect.equal breakdown (Some QueryResponseFixtures.context) "Context retains its own reply"
                | page -> failtestf "Expected Context, got %O" page

            testCase "Alerts commits its readers and Chrome copies the selected reader range"
            <| fun () ->
                let alerts =
                    initial ()
                    |> apply (ClientAction.Notice "First line of the alert")
                    |> openPanel PanelKind.Notice

                Expect.equal
                    alerts.focusOrigin.key
                    (Some(panelKey "reader-summary" alerts))
                    "Alerts opens on its summary"

                let afterEnter, _ = routeFocused "Enter" alerts
                Expect.equal afterEnter.feedback.notice alerts.feedback.notice "Enter leaves the notice visible"

                let empty, _ = frame 80 24 ignore (initial () |> openPanel PanelKind.Notice)
                Expect.isFalse (empty.Contains "[Hide notice]") "the empty panel has no dismiss action"

                let panel = alerts.panel.Value

                let key =
                    ReaderKey.Panel(panel.scope, panel.owner, panel.name, Some ReaderSlot.Summary)

                let palette = TerminalTheme.createForBackground None
                let prepared = PanelView.prepare ignore palette None alerts panel 80 24
                let committed = ClientTransition.commitPreparedReaders prepared.readers alerts
                let reader = committed.interaction.readers[key]
                let entry = reader.Entries.Head

                let selected =
                    reader
                        .BeginSelection({ entryId = entry.id; offset = 0 })
                        .ExtendSelection({ entryId = entry.id; offset = 5 })

                let selecting =
                    ClientTransition.commitReaders (committed.interaction.readers.Add(key, selected)) committed

                let copy =
                    clickActions 80 (panelKey "copy-selection" selecting) selecting
                    |> List.exactlyOne

                let _, effects = act copy selecting

                match effects with
                | [ ClientEffect.CopySelection(actual, snapshot) ] ->
                    Expect.equal actual key "the keybar copies the correct scoped reader"
                    Expect.equal snapshot.SelectedText "First" "the clipboard receives only the reader selection"
                | other -> failtestf "Expected a reader selection copy, got %O" other

            testCase "Item action focus and Diagnostics part selection survive independent stack transitions"
            <| fun () ->
                let input = HistoryResponseFixtures.user "root" "item" None 1L "Part text"

                let original =
                    initial ()
                    |> receive (ServerFrame.Event(HostEvent.Message input))
                    |> apply (ClientAction.InspectConversationItem "input:item")

                let action = panelMessage (PanelMsg.Item(ItemMsg.Select "details")) original
                let actions = apply action original

                Expect.equal
                    actions.focusOrigin.key
                    (Some(panelKey "actions" actions))
                    "Item focuses its scoped actions"

                let details, _ = routeFocused "Enter" actions

                Expect.equal
                    details.focusOrigin.key
                    (Some(panelKey "reader-diagnostics" details))
                    "Diagnostics focuses its reader"

                let selected, _ = invoke "Enter" (panelKey "parts" details) details

                match selected.panel.Value.state, (fst selected.coveredPanels.Head).state with
                | PanelPage.Item child, PanelPage.Item parent ->
                    Expect.equal child.mode ItemMode.Diagnostics "Details opens the Diagnostics mode"
                    Expect.equal child.inspection.selectedPartIndex (Some 0) "the part belongs to Diagnostics"
                    Expect.isNone parent.inspection.selectedPartIndex "the covered item retains its own state"
                    Expect.equal parent.selected (Some "details") "the covered action remains selected"
                | pages -> failtestf "Expected Item states, got %O" pages

                let restored = selected |> apply ClientAction.ClosePanel

                Expect.equal
                    restored.panel.Value.scope
                    actions.panel.Value.scope
                    "closing Details returns to the original Item"

                Expect.equal restored.focusOrigin.key (Some(panelKey "actions" actions)) "the Item action focus returns"

            testCase
                "Search submits and pages locally then restores its list and the conversation bookmark after a result"
            <| fun () ->
                let firstHit = HistoryResponseFixtures.user "root" "match" None 1L "find this"

                let secondHit =
                    HistoryResponseFixtures.user "root" "another" (Some "match") 2L "find another"

                let initial =
                    initial ()
                    |> receive (ServerFrame.Event(HostEvent.Message firstHit))
                    |> receive (ServerFrame.Event(HostEvent.Message secondHit))

                let initial =
                    match ClientRequests.historyRead initial.selected initial with
                    | Some(id, _) ->
                        initial
                        |> receive (
                            ServerFrame.Reply(
                                id,
                                HostReply.History("root", HistoryResponseFixtures.page [ firstHit; secondHit ] [] None)
                            )
                        )
                    | None -> initial

                let bookmark = (initial.interaction.reader initial.readerKey).Bookmark()
                let opened = initial |> openPanel PanelKind.Search
                let typed, _ = typeFocused "find" opened
                let searching, effects = routeFocused "Enter" typed

                let requested effects =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.ReadHistory(id,
                                                                {
                                                                    view = HistoryReadView.Conversation query
                                                                })) -> Some(id, query)
                        | _ -> None)

                let firstId, first = requested effects
                Expect.equal first.query (Some "find") "the local query is sent"

                let reply cursor =
                    ServerFrame.Reply(
                        firstId,
                        HostReply.History("root", HistoryResponseFixtures.page [ firstHit; secondHit ] [] cursor)
                    )

                let loaded = searching |> receive (reply (Some "older"))
                let paging, nextEffects = invoke "Enter" (panelKey "more-results" loaded) loaded
                let pageId, next = requested nextEffects
                Expect.equal next.cursor (Some "older") "More results sends the accepted cursor"
                let focused, _ = routeFocused "Down" paging

                Expect.equal
                    focused.focusOrigin.key
                    (Some(panelKey "results" focused))
                    "Down opens the local result list"

                let selected, _ = routeFocused "Down" focused
                let revealed, positioning = routeFocused "Enter" selected
                let aroundId, around = requested positioning
                Expect.isSome around.around "the result sends a positioning read"
                Expect.isSome (ClientState.conversation revealed).reveal "the positioning read owns the reveal"
                Expect.isNone revealed.panel "opening a result suspends Search"

                Expect.equal
                    (fst revealed.coveredPanels.Head).scope
                    opened.panel.Value.scope
                    "Search retains its instance"

                let returning = (FocusReturns.search revealed.interaction.focusReturns).Value
                Expect.equal returning.bookmark bookmark "the original conversation bookmark is retained"

                Expect.equal
                    returning.expanded
                    (ClientState.conversation initial).expanded
                    "the original fold set is retained"

                let returned = revealed |> apply ClientAction.ReturnToSearch

                Expect.equal
                    returned.panel.Value.state
                    selected.panel.Value.state
                    "query, results and selection are restored together"

                Expect.equal returned.focusOrigin.key (Some(panelKey "results" returned)) "the result list keeps focus"

                Expect.equal
                    ((returned.interaction.reader returned.readerKey).Bookmark())
                    bookmark
                    "the conversation bookmark is restored"

                let latePosition =
                    returned
                    |> receive (
                        ServerFrame.Reply(
                            aroundId,
                            HostReply.History("root", HistoryResponseFixtures.page [ firstHit; secondHit ] [] None)
                        )
                    )

                Expect.equal
                    ((latePosition.interaction.reader latePosition.readerKey).Bookmark())
                    bookmark
                    "the late positioning reply cannot move the restored bookmark"

                let thirdHit = HistoryResponseFixtures.user "root" "older-hit" None 0L "find older"

                let secondPage =
                    latePosition
                    |> receive (
                        ServerFrame.Reply(
                            pageId,
                            HostReply.History("root", HistoryResponseFixtures.page [ thirdHit ] [] None)
                        )
                    )

                match secondPage.panel.Value.state with
                | PanelPage.Search local ->
                    Expect.equal local.query.Text "find" "the second page keeps the restored query"

                    Expect.equal
                        (local.page.Value.entries |> List.map _.id)
                        [ "input:older-hit" ]
                        "the second page lands"

                    Expect.isNone
                        (PanelRouter.activeRequest secondPage secondPage.panel.Value)
                        "the search request settles"
                | page -> failtestf "Expected Search, got %O" page

            testCase "composer trays handle input without allocating panel instances"
            <| fun () ->
                let draft = ClientState.create "/project" "draft"
                let opened = draft |> apply ClientAction.OpenShortcuts
                let focused = resolveFocused opened
                Expect.equal focused.interaction.terminal.FocusedKey ComposerTray.shortcutsKey "the grid owns focus"

                let typed, effects = typeFocused "hello" opened
                Expect.isEmpty effects "typing does not send a message"
                Expect.equal (ClientState.composerEditor typed).Text "hello" "the first key is forwarded"
                Expect.equal typed.interaction.composerTray ComposerTray.None "typing dismisses Shortcuts"

                let pasted = opened |> apply (ClientAction.PasteComposerText "@literal")
                Expect.equal (ClientState.composerEditor pasted).Text "@literal" "paste forwards literal text"
                Expect.equal pasted.interaction.composerTray ComposerTray.None "paste dismisses Shortcuts"

                let edited =
                    draft
                    |> apply (ClientAction.SetEditor(EditorKey.Message "draft", TextEditor "ab"))
                    |> apply ClientAction.OpenShortcuts

                let edited, _ = routeFocused "Backspace" edited
                Expect.equal (ClientState.composerEditor edited).Text "a" "an editing key reaches the draft"
                Expect.equal edited.interaction.composerTray ComposerTray.None "the editing key closes Shortcuts"

                let slash = draft |> apply (ClientAction.TypeComposerText "/")

                match slash.interaction.composerTray with
                | ComposerTray.Slash 0 -> ()
                | other -> failtestf "Expected Slash, got %O" other

                for state in [ focused; typed; pasted; edited; slash ] do
                    Expect.isNone state.panel "the active panel slot stays empty"
                    Expect.isEmpty state.coveredPanels "no tray creates a covered panel"

            testCase "surface predicates reserve work rows and protect focus across terminal sizes"
            <| fun () ->
                let draft = ClientState.create "/project" "draft"
                let shortcuts = draft |> apply ClientAction.OpenShortcuts
                let reference = draft |> apply (ClientAction.TypeComposerText "@")

                Expect.isTrue (TranscriptPane.showsLanding draft) "an empty draft shows Landing"
                Expect.isTrue (TranscriptPane.showsLanding shortcuts) "Landing stays above Shortcuts"
                Expect.isFalse (TranscriptPane.showsLanding reference) "a reference popup uses the work area"
                Expect.isTrue (TranscriptPane.canEmptyBack draft) "Left on an empty composer opens Hub"
                Expect.isFalse (TranscriptPane.canEmptyBack shortcuts) "Left in Shortcuts reaches the composer editor"
                Expect.isFalse (ClientState.composerClear reference) "spatial keys stay out of a live reference"

                let blocked = reference |> apply (ClientAction.Navigate SpatialNavigation.Back)

                Expect.equal
                    blocked.interaction.composerTray
                    reference.interaction.composerTray
                    "navigation preserves the reference"

                Expect.isNone blocked.panel "navigation does not open Hub over the popup"

                let question =
                    {
                        id = "q"
                        kind = QuestionKind.Prompt
                        text = "Choose one"
                        options = [ "A"; "B" ]
                    }

                let offered =
                    ServerFrame.Event(HostEvent.Session { root with question = Some question })

                let idle = initial ()
                let opened = idle |> receive offered

                Expect.equal
                    (opened.panel |> Option.map _.name)
                    (Some PanelKind.Question)
                    "an idle composer auto-opens the gate"

                for action in [ ClientAction.OpenShortcuts; ClientAction.TypeComposerText "@" ] do
                    let state = idle |> apply action |> receive offered
                    Expect.isNone state.panel "a live tray keeps its focus when a question arrives"
                    Expect.isTrue (ClientState.hasQuestions state) "the question is still available"

                for width, height in [ 120, 40; 80, 24; 60, 40; 160, 16; 40, 12 ] do
                    let layout = Composer.layout width height shortcuts
                    let _, tree = frame width height ignore shortcuts
                    let editor = find ComposerControl.Editor.key tree
                    let list = find ComposerTray.shortcutsKey tree
                    Expect.isGreaterThanOrEqual layout.workRows 4 "the work area retains at least four rows"
                    Expect.equal editor.Bounds.Height layout.composerRows "the actual editor uses the estimated rows"

                    Expect.equal
                        (list.Bounds.Y + list.Bounds.Height + 1)
                        height
                        "the close row fits below the shortcut list"

            testCase "closing the slash tray dismisses the unchanged draft"
            <| fun () ->
                let opened = initial () |> apply (ClientAction.TypeComposerText "/")
                Expect.equal opened.interaction.composerTray (ComposerTray.Slash 0) "bare slash opens the tray"
                let closed = opened |> apply ClientAction.CloseComposerTray
                Expect.equal closed.interaction.composerTray ComposerTray.None "finalization keeps the tray closed"

            testCase "catalog removal keeps the hidden stage dismissible and restores the covered panel"
            <| fun () ->
                let panel = initial () |> openPanel PanelKind.Rename

                let hidden =
                    panel
                    |> QueryResponseFixtures.withCompanion Galatea.Avatar.CompanionOptions.defaults
                    |> apply (ClientAction.Avatar AvatarAction.ToggleUiOverlay)

                Expect.equal hidden.focusOrigin.region FocusRegion.Avatar "the stage owns focus while hidden"

                let removed, _ =
                    ClientTransition.update 0L (ClientEvent.CompanionPacksDiscovered []) hidden

                let cleared = removed |> apply ClientAction.Escape
                Expect.isFalse (Stage.hidden cleared) "clearing the stage reveals the UI"
                Expect.equal cleared.focusOrigin panel.focusOrigin "the covered panel regains its focus"

            testCase "the stage captures keys with a missing backdrop and restores a covered panel at small sizes"
            <| fun () ->
                let panel = initial () |> openPanel PanelKind.Rename
                let origin = panel.focusOrigin

                let hidden =
                    panel
                    |> QueryResponseFixtures.withCompanion Galatea.Avatar.CompanionOptions.defaults
                    |> apply (ClientAction.Avatar AvatarAction.ToggleUiOverlay)

                let blocked, effects = hidden |> act (ClientAction.TypeComposerText "x")
                Expect.isEmpty effects "covered input does not emit composer effects"
                Expect.equal blocked.panel panel.panel "the panel retains its instance"
                Expect.equal blocked.interaction.editors panel.interaction.editors "the draft stays covered"

                let inputs: TerminalClientView.FrameInputs =
                    {
                        columns = 19
                        lines = 5
                        palette = TerminalTheme.createForBackground None
                        terminalLink = None
                        pulse = 0
                        dispatch = ignore
                        nextCompanionDisplay = _.Next
                        nextCompanionCharacter = None
                        renderAvatar = None
                    }

                let element = TerminalClientView.render inputs blocked

                let bounds =
                    { Rect.Empty with
                        Width = 19
                        Height = 5
                    }

                let tree = UiLayout.arrange UiViewState.Empty "" element bounds bounds

                Expect.isSome
                    (UiLayout.tryFind (fun node -> node.Element.Key = "stage.restore") tree)
                    "fallback retains restore"

                Expect.isNone
                    (UiLayout.tryFind (fun node -> node.Element.Key = ComposerControl.Editor.key) tree)
                    "covered composer stays hidden"

                let restored, _ = blocked |> act ClientAction.Escape
                Expect.isFalse (Stage.hidden restored) "Escape restores logical UI visibility"
                Expect.equal restored.focusOrigin origin "the original panel focus returns"

            testCase "Btw updates the dock on reply, fits compact layouts and dismisses on Escape"
            <| fun () ->
                let opened, effects =
                    initial () |> act (ClientAction.AskSideQuestion "Side question text")

                let id, target =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.Btw(id, session, _)) -> Some(id, session)
                        | _ -> None)

                let answer = "Long side answer. " |> String.replicate 18

                let answered =
                    opened |> receive (ServerFrame.Reply(id, HostReply.Btw(target, answer)))

                match answered.panel.Value.state with
                | PanelPage.Btw local -> Expect.equal local.answer (Some answer) "side answer is local to the dock"
                | page -> failtestf "Expected Btw, got %O" page

                for width, height in [ 80, 24; 40, 12; 160, 16 ] do
                    let screen, tree = frame width height ignore answered
                    let dock = find "compact.dock" tree
                    Expect.isGreaterThan dock.Bounds.Height 2 "there is space for the body"
                    Expect.isLessThan dock.Bounds.Height height "dock fits the viewport"
                    Expect.stringContains screen "Side question" "dock heading stays visible"

                let closed, effects = routeFocused "Esc" answered
                Expect.isNone closed.panel "Escape closes the dock"
                Expect.isEmpty effects "Escape sends no host work"
        ]
