module Galatea.App.ClientPanelLayoutTests

open System
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.TestSupport

open Galatea.App.ClientPanelTestFixture

let private expectHighlight width state key text focusable =
    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = 40
        }

    for background in [ None; Some(18uy, 20uy, 26uy) ] do
        let palette = TerminalTheme.createForBackground background
        let theme = TerminalTheme.theme palette
        let element = renderWithPalette palette width bounds.Height ignore state
        let tree = UiLayout.arrange UiViewState.Empty "" element bounds bounds
        let node = find key tree
        let x, y = node.Bounds.X + 1, node.Bounds.Y
        let view = UiPrepare.update UiViewState.Empty tree

        let draw focused hover =
            let buffer =
                ClientViewTestFixture.drawArranged theme view focused hover width bounds.Height tree

            Expect.stringContains (buffer.RowText y) text key
            buffer

        Expect.equal (UiLayout.isFocusable node.Element) focusable key
        Expect.isTrue (UiLayout.hoverTarget view x y node |> ValueOption.isSome) key

        let restingFrame = draw "" ValueNone
        let hoverFrame = draw "" (ValueSome(struct (x, y)))
        let resting = restingFrame[x, y].Style
        let hovered = hoverFrame[x, y].Style

        Expect.equal (hovered.Attributes &&& TextAttributes.Underline) TextAttributes.Underline key
        Expect.equal (resting.Attributes &&& TextAttributes.Underline) TextAttributes.None key

        let expectedBackground =
            if theme.Hover.Background = Default then
                resting.Background
            else
                theme.Hover.Background

        Expect.equal hovered.Background expectedBackground key

        if focusable then
            let focusFrame = draw node.Element.Key ValueNone
            let focused = focusFrame[x, y].Style
            let focusHoverFrame = draw node.Element.Key (ValueSome(struct (x, y)))
            let emphasis = TextAttributes.Bold ||| TextAttributes.Underline
            Expect.equal (focused.Attributes &&& emphasis) emphasis key
            Expect.equal focusHoverFrame[x, y].Style focused key

            if key = ComposerControl.Sharing.key then
                let leading = node.Bounds.X - 1
                let space = restingFrame[leading, y]
                Expect.equal node.Bounds.Width (TextWidth.measure text) "sharing bounds fit the label"
                Expect.equal space.Text " " "sharing has a leading space outside its bounds"
                Expect.equal hoverFrame[leading, y].Style space.Style "the leading space stays unhighlighted on hover"
                Expect.equal focusFrame[leading, y].Style space.Style "the leading space stays unhighlighted on focus"

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "wide conversation uses the full pane and independently activates Session strip chips"
                <| fun () ->
                    let sessions =
                        QueryResponseFixtures.cached
                            [
                                "root", root
                                "child",
                                { child with
                                    state = SessionRunState.Running
                                }
                            ]

                    let state = { initial () with sessions = sessions }
                    let selected = state |> apply (ClientAction.SelectSession "child")

                    expectHighlight 116 selected "strip.hub" "[Hub]" false

                    for width in [ 80; 116; 160 ] do
                        let _, tree = frame width 40 ignore selected
                        let transcript = find "conversation" tree
                        Expect.equal transcript.Bounds.Width (width - 2) "only the standard transcript insets remain"

                        Expect.isLessThan
                            (find "subagents.strip" tree).Bounds.Y
                            transcript.Bounds.Y
                            "strip sits above the transcript"

                        for key, action in
                            [
                                "strip.hub", ClientAction.OpenPanel PanelKind.Hub
                                "strip.parent", ClientAction.SelectSession "root"
                            ] do
                            Expect.equal (clickActions width key selected) [ action ] "strip action"

                        Expect.equal
                            (clickActions width "strip.child:child" state)
                            [ ClientAction.SelectSession "child" ]
                            "open private helper"
                testCase "wide group uses the transcript width and private drill preserves the group return"
                <| fun () ->
                    let visible =
                        { group with
                            members =
                                [
                                    { worker with
                                        state = Some SessionRunState.Running
                                    }
                                ]
                        }

                    let state =
                        groupsWith [ visible ]
                        |> apply (ClientAction.Group(GroupAction.Open "group"))
                        |> ClientRequests.registerSubscription (
                            Request.Group("runtime", GroupRequest.Subscribe(Some "group"))
                        )
                        |> ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply("runtime", HostReply.Group(GroupReply.Subscribed(Some visible)))
                            ))
                        |> fst

                    let screen, tree = frame 140 40 ignore state

                    Expect.equal (find "conversation" tree).Bounds.Width 138 "Group timeline fills the work pane"

                    Expect.stringContains screen "● @worker" "member activity is visible"

                    Expect.equal
                        (clickActions 140 ("group:member:" + worker.session_id) state)
                        [ ClientAction.OpenGroupSession "worker" ]
                        "member opens the private Session"

                    for width in [ 40; 140 ] do
                        Expect.equal
                            (clickActions width "strip.manage" state)
                            [ ClientAction.Group(GroupAction.Manage "group") ]
                            "Members works at every usable width"

                    let detail =
                        state
                        |> apply (ClientAction.Group(GroupAction.Manage "group"))
                        |> ready
                        |> apply (ClientAction.Group(GroupAction.SelectMember worker.session_id))

                    let actions =
                        clickActions
                            110
                            (inPanel PanelKind.GroupEditor (("detail:open-member-session:" + "worker")))
                            detail

                    Expect.equal
                        actions
                        [ ClientAction.OpenGroupSession "worker" ]
                        "the editor opens the member in the same group"

                    let memberSession =
                        actions |> List.fold (fun snapshot action -> apply action snapshot) detail

                    Expect.equal
                        (memberSession.groupReturn |> Option.map _.groupId)
                        (Some "group")
                        "member keeps the Group bookmark"
                testCase "composer chrome scopes model, context, latest, directory, help, hide, send and stop clicks"
                <| fun () ->
                    let state = initial ()

                    let session =
                        { root with
                            stepping = true
                            tokens_charged = 147L
                            context =
                                {
                                    estimated_tokens = Some 300L
                                    window_tokens = 1000L
                                }
                        }

                    let reader =
                        TranscriptState()
                            .SetEntries(
                                [
                                    {
                                        id = "reply"
                                        kind = TranscriptKind.AssistantMessage
                                        summary = TranscriptSummary.plain ""
                                        text = String.concat "\n" (List.replicate 50 "line")
                                        readFailed = false
                                        state = ItemState.Complete
                                        complete = true
                                        expanded = true
                                    }
                                ]
                            )
                            .Layout(120, 25)
                            .Scroll(-1)

                    let active =
                        { state with
                            sessions = state.sessions.observe DetailSource.Read (session)
                        }
                        |> ClientTransition.commitPreparedReaders (Map.ofList [ state.readerKey, reader ])
                        |> apply (ClientAction.InsertComposerText "follow-up")

                    expectHighlight 140 active "horizon.latest" "new lines" false
                    let screen, _ = frame 140 40 ignore active

                    Expect.isFalse
                        (screen.Contains "new lines · End")
                        "the clickable landmark does not advertise End while editing"

                    expectHighlight 140 active "footer.permission" (ClientChrome.permissionLabel active) false
                    expectHighlight 140 active "composer:send" "[Send]" false
                    expectHighlight 140 active "composer:stop" "[Stop]" false

                    for key, action in
                        [
                            "horizon.model", ClientAction.OpenModelSettings
                            "horizon.context", ClientAction.OpenPanel PanelKind.Context
                            "horizon.latest", ClientAction.JumpToLatest
                            "footer.permission", ClientAction.CyclePermissionMode
                            "footer.workdir", ClientAction.BrowseSetting(FormField.Session SettingField.Workdir)
                            "composer:send", ClientAction.ComposerEnter
                            "composer:stop", ClientAction.StopAgent
                        ] do
                        Expect.equal (clickActions 140 key active) [ action ] "independent chrome hit"

                    let _, narrow = frame 40 16 ignore active

                    Expect.equal
                        (find ComposerControl.Editor.key narrow).Bounds.Width
                        28
                        "Send and Stop reserve only their labels"

                    let quiet = initial ()

                    expectHighlight 120 quiet "footer.keys" "? keys" false
                    Expect.equal (clickActions 120 "footer.keys" quiet) [ ClientAction.OpenShortcuts ] "Help target"

                    let stage =
                        quiet
                        |> QueryResponseFixtures.withCompanion Galatea.Avatar.CompanionOptions.defaults

                    Expect.equal
                        (clickActions 120 "footer.hide" stage)
                        [ ClientAction.Avatar AvatarAction.ToggleUiOverlay ]
                        "hide stage action"

                    let shell =
                        quiet
                        |> apply (ClientAction.SetShellMode true)
                        |> apply (ClientAction.InsertComposerText "pwd")

                    let scrolledShell = active |> apply (ClientAction.SetShellMode true)
                    expectHighlight 140 scrolledShell "horizon.latest" "new lines · End" false
                    expectHighlight 120 shell "composer:run" "[Run]" false
                    expectHighlight 120 shell ComposerControl.Sharing.key "Share output: on" true

                    let sharing = ClientAction.SetShellSharing false

                    Expect.equal (clickActions 120 ComposerControl.Sharing.key shell) [ sharing ] "shell sharing click"

                    for key in [ "Enter"; "Space" ] do
                        expectAction key ComposerControl.Sharing.key sharing shell

                    let unshared = shell |> apply sharing
                    expectHighlight 120 unshared ComposerControl.Sharing.key "Share output: off" true

                    Expect.equal
                        (clickActions 120 "composer:run" shell)
                        [ ClientAction.ComposerEnter ]
                        "Run shares Enter"

                    let actions = ResizeArray<ClientAction>()
                    let warned = quiet |> apply (ClientAction.Notice "! Check connection")
                    let _, tree = frame 120 40 actions.Add warned
                    let footer = find "footer.supporting" tree
                    clickAt (footer.Bounds.X + 5) footer.Bounds.Y tree warned |> ignore
                    Expect.isEmpty actions "status text does not invoke the separate Details control"

                    Expect.equal
                        (clickActions 120 "footer.details" warned)
                        [ ClientAction.OpenPanel PanelKind.Notice ]
                        "Details target"
                testCase "Message actions dock keeps the composer and supporting footer visible"
                <| fun () ->
                    let message = HistoryResponseFixtures.user "root" "prompt" None 1L "Earlier message"

                    let state =
                        initial ()
                        |> ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Message message)))
                        |> fst
                        |> apply (ClientAction.InsertComposerText "Unsent draft")
                        |> apply (ClientAction.InspectConversationItem "input:prompt")

                    let screen, tree = frame 80 24 ignore state
                    Expect.stringContains screen "Message actions" "the compact dock is visible"
                    Expect.stringContains screen "Unsent draft" "composer text stays visible"

                    let footer = find "footer.supporting" tree
                    let bounds = footer.Bounds
                    Expect.equal (bounds.Intersect footer.Clip).Height 1 "supporting footer stays visible"
                testCase "Close dialog separates the Session label at narrow widths"
                <| fun () ->
                    let state = initial () |> openPanel PanelKind.Close

                    for width in [ 36; 63 ] do
                        let screen, _ = frame width 24 ignore state
                        Expect.stringContains screen "Session  #root" "the identifier has a two-cell gap"
                testCase "Search results use the entire sheet body with or without pagination"
                <| fun () ->
                    let entries =
                        [
                            for index in 1..40 do
                                ClientAvatarFixture.item
                                    (string<int> index)
                                    ItemKind.User
                                    ItemState.Complete
                                    "match"
                                    None
                        ]

                    for cursor in [ None; Some "older" ] do
                        let search =
                            { SearchState.init () with
                                page =
                                    Some
                                        {
                                            snapshot = None
                                            entries = entries
                                            cursor = cursor
                                        }
                            }

                        let state = initial () |> PanelRouter.openPanel (PanelPage.Search search)
                        let _, tree = frame 80 24 ignore state
                        let body = (find (panelKey "scroll" state) tree).Bounds
                        let results = (find (panelKey "results" state) tree).Bounds

                        let last =
                            if cursor.IsSome then
                                (find (panelKey "more-results" state) tree).Bounds
                            else
                                results

                        Expect.equal (results.Y - body.Y) 1 "query occupies one row"
                        Expect.equal (last.Y + last.Height) (body.Y + body.Height) "results and paging fill the body"
                testCase "panel keybar uses scoped Escape and search hint uses the list filter action"
                <| fun () ->
                    let browser = sessions ()
                    let screen, _ = frame 110 40 ignore browser
                    Expect.stringContains screen "[Esc Close]" "top-level close"
                    expectHighlight 110 browser (panelKey "escape" browser) "[Esc Close]" false

                    Expect.equal
                        (clickActions 110 (panelKey "escape" browser) browser)
                        [ ClientAction.Escape ]
                        "close action"

                    Expect.equal
                        (clickActions 110 "hub:filter-hint" browser)
                        [ ClientAction.FocusPanelFilter FormField.HubQuery ]
                        "filter action"

                    let filtered = browser |> set FormField.HubQuery "root"
                    let screen, _ = frame 110 40 ignore filtered
                    Expect.stringContains screen "[Esc Clear filter]" "the first Escape clears the filter"

                    Expect.equal
                        (clickActions 110 (panelKey "escape" filtered) filtered)
                        [ ClientAction.Escape ]
                        "clear uses Escape"

                    let covered =
                        initial ()
                        |> openPanel PanelKind.Settings
                        |> apply ClientAction.OpenModelSettings

                    let screen, _ = frame 110 40 ignore covered
                    Expect.stringContains screen "[Esc Back]" "covered panel indicates back"

                    Expect.equal
                        (clickActions 110 (covered.panel.Value.ControlKey "escape") covered)
                        [ ClientAction.Escape ]
                        "back uses Escape"
                testCase "non-compact Config choices highlight the value on focus and hover"
                <| fun () ->
                    let state =
                        Galatea.App.ClientConfigTestFixture.config ()
                        |> Galatea.App.ClientConfigTestFixture.detail (SettingsDetail.Provider None)

                    let key = PanelKeys.button PanelKind.SettingsDetail "detail:choice:provider:kind"
                    expectHighlight 110 state key "openai" true
                testCase "panel mouse shortcuts dispatch the same scoped actions as their keys"
                <| fun () ->
                    let browser = sessions ()
                    let approval = question ()
                    let search = initial () |> openPanel PanelKind.Search

                    for control, action, state in
                        [
                            inPanel PanelKind.Hub "detail:delete",
                            ClientAction.Detail(DetailAction.ConfirmSessionDelete "root"),
                            browser
                            inPanel PanelKind.Question (("submit-answer:" + "root" + ":" + "approval")),
                            ClientAction.SubmitQuestionAnswer("root", "approval"),
                            approval
                            panelKey "submit" search,
                            panelMessage (PanelMsg.Search(SearchMsg.Submit None)) search,
                            search
                        ] do
                        Expect.equal (clickActions 110 control state) [ action ] "panel mouse action"

                    let actions = ResizeArray<ClientAction>()
                    let _, tree = frame 110 40 actions.Add browser
                    let list = find (main PanelKind.Hub) tree

                    let row =
                        match list.Element.Node with
                        | ListBox spec -> spec.Items |> Seq.findIndex (fun label -> label.Contains "▸")
                        | _ -> failtest "Expected a workspace list"

                    clickAt (list.Bounds.X + 2) (list.Bounds.Y + row) tree browser |> ignore

                    Expect.contains
                        (actions |> List.ofSeq |> List.collect actionsOnly)
                        (ClientAction.UpdatePanel(PanelAction.ToggleExpandedSession "root"))
                        "the parent marker toggles its own tree"

                    Expect.isFalse
                        (actions
                         |> Seq.collect actionsOnly
                         |> Seq.exists (function
                             | ClientAction.OpenBrowserSession _ -> true
                             | _ -> false))
                        "clicking the marker does not open the Session"
                testCase "Group and path panel buttons use list key and history actions"
                <| fun () ->
                    let memberTarget = worker.session_id

                    let history =
                        picker ()
                        |> PanelRouter.update (fun panel ->
                            match panel.state with
                            | PanelPage.PathPicker picker ->
                                let withHistory =
                                    { picker with
                                        back = [ { directory = "/"; highlighted = None } ]
                                        forward =
                                            [
                                                {
                                                    directory = "/project/src"
                                                    highlighted = None
                                                }
                                            ]
                                    }

                                { panel with
                                    state = PanelPage.PathPicker withHistory
                                }
                            | _ -> panel)

                    for kind, button, action, state in
                        [
                            PanelKind.GroupEditor,
                            "member-mute",
                            ClientAction.Group(GroupAction.ToggleMuted memberTarget),
                            manage ()
                            PanelKind.GroupEditor,
                            "member-remove",
                            ClientAction.Group(GroupAction.RemoveMember memberTarget),
                            manage ()
                            PanelKind.PathPicker,
                            "path-back",
                            (panelMessage (PanelMsg.PathPicker PathPickerAction.Back) history),
                            history
                            PanelKind.PathPicker,
                            "path-forward",
                            (panelMessage (PanelMsg.PathPicker PathPickerAction.Forward) history),
                            history
                        ] do
                        Expect.equal (clickActions 110 (inPanel kind button) state) [ action ] "panel shortcut action"
                for kind, create, slot, field in
                    [
                        PanelKind.Hub, sessions, PanelList.Hub, FormField.HubQuery
                        PanelKind.Tools, tools, PanelList.Capabilities, FormField.CapabilityQuery
                        PanelKind.PathPicker, picker, PanelList.Paths, FormField.PathFilter
                        PanelKind.Profiles, profiles, PanelList.Profiles, FormField.ProfileFilter
                    ] do
                    testCase (
                        sprintf "%O opens on list and inline filter keeps rows stable through clear and close" kind
                    )
                    <| fun () ->
                        let state = create ()
                        let listKey = slot.terminalKey

                        Expect.equal state.focusOrigin.key (Some(state.panel.Value.ControlKey(listKey))) "opens on list"

                        let _, tree = frame 110 40 ignore state
                        let top = (find listKey tree).Bounds.Y
                        let filtering, _ = routeFocused "/" state
                        let key = PanelKeys.entry kind field

                        Expect.equal
                            filtering.focusOrigin.key
                            (Some(filtering.panel.Value.ControlKey(key)))
                            "slash focuses top rule"

                        let _, tree = frame 110 40 ignore filtering
                        Expect.equal (find key tree).Bounds.Height 1 "inline editor occupies one row"
                        Expect.equal (find listKey tree).Bounds.Y top "filter does not shift rows"
                        let filtered = filtering |> set field "r"
                        let cleared = routeFocused "Esc" filtered |> fst
                        Expect.equal (ClientState.pageText field "" cleared) "" "first Escape clears"

                        Expect.equal
                            cleared.focusOrigin.key
                            (Some(cleared.panel.Value.ControlKey(listKey)))
                            "returns to list"

                        Expect.isNone (routeFocused "Esc" cleared |> fst).panel "second Escape closes"
                        let empty = routeFocused "/" state |> fst |> routeFocused "Esc" |> fst
                        Expect.isSome empty.panel "empty active filter also unwinds before close"

                        Expect.equal
                            empty.focusOrigin.key
                            (Some(empty.panel.Value.ControlKey(listKey)))
                            "empty filter returns to list"
                testCase "inline top-rule editors stay visible at 40x12"
                <| fun () ->
                    for create, field in
                        [
                            sessions, FormField.HubQuery
                            tools, FormField.CapabilityQuery
                            picker, FormField.PathFilter
                            profiles, FormField.ProfileFilter
                        ] do
                        let state = create () |> apply (ClientAction.FocusPanelFilter field)
                        let _, tree = frame 40 12 ignore state
                        let input = find (PanelKeys.entry state.panel.Value.name field) tree
                        Expect.isGreaterThan input.Clip.Width 0 "filter has visible input columns"
                        Expect.equal input.Bounds.Height 1 "filter remains a single row"
                for kind, create, field, expected in
                    [
                        PanelKind.Hub, sessions, FormField.HubQuery, ClientAction.SearchSessions None
                        PanelKind.Tools, tools, FormField.CapabilityQuery, ClientAction.SearchCapabilities
                    ] do
                    testCase (sprintf "%O Enter submits inline search and returns to list" kind)
                    <| fun () ->
                        let state =
                            create () |> apply (ClientAction.FocusPanelFilter field) |> set field "read"

                        let next, _ = invoke "Enter" (PanelKeys.entry kind field) state

                        Expect.equal
                            next.focusOrigin.key
                            (Some(
                                next.panel.Value.ControlKey(
                                    (if kind = PanelKind.Tools then
                                         PanelList.Capabilities
                                     else
                                         PanelList.Hub)
                                        .terminalKey
                                )
                            ))
                            "submit returns focus"

                        expectAction "Enter" (PanelKeys.entry kind field) expected state
                testCase "every panel heading omits Back and docks trap focus at compact sizes"
                <| fun () ->
                    let states =
                        [
                            for value in
                                [
                                    PanelKind.Settings
                                    PanelKind.SettingsDetail
                                    PanelKind.Profiles
                                    PanelKind.GroupEditor
                                    PanelKind.ProfileDetail
                                    PanelKind.ModelPicker
                                    PanelKind.ChoicePicker
                                    PanelKind.BackdropDim
                                    PanelKind.PathPicker
                                    PanelKind.Hub
                                    PanelKind.Search
                                    PanelKind.Status
                                    PanelKind.Context
                                    PanelKind.Question
                                    PanelKind.Tools
                                    PanelKind.Call
                                    PanelKind.Item
                                    PanelKind.Diagnostics
                                    PanelKind.Btw
                                    PanelKind.Notice
                                    PanelKind.Rename
                                    PanelKind.Close
                                    PanelKind.Leave
                                    PanelKind.Rewind
                                ] do
                                match PanelRouter.tryCreate value "" with
                                | Some state -> yield PanelRouter.openPanel state (initial ())
                                | None -> ()
                            yield manage ()
                            yield picker ()
                            yield question ()
                            yield rewind ()
                            yield PanelRouter.openPanel (PanelPage.Btw(Dialogs.Btw.init "question")) (initial ())
                        ]

                    for state in states do
                        for width, height in [ 80, 24; 40, 12 ] do
                            let _, tree = frame width height ignore state

                            Expect.isFalse
                                (nodes tree
                                 |> Seq.exists (fun node ->
                                     match node.Element.Node with
                                     | Button spec -> spec.Label = "Back"
                                     | _ -> false))
                                "no Back buttons"

                            let scope = UiFocus.scopeOf tree

                            if TerminalLayout.isDockedGate state.panel.Value.state then
                                Expect.isTrue scope.Element.FocusScope "dock traps focus"

                                let draft =
                                    { ClientState.create "/project" "draft" with
                                        conversationDefaults = Some SettingsFixtures.unconfigured
                                    }
                                    |> PanelRouter.openPanel state.panel.Value.state

                                for dock in [ state; draft ] do
                                    let dock =
                                        dock
                                        |> apply (
                                            ClientAction.SetEditor(
                                                ClientState.composerKey dock,
                                                TextEditor "do not send"
                                            )
                                        )

                                    let _, effects = act ClientAction.ComposerEnter dock
                                    Expect.isEmpty effects "dock guards composer Enter"
                                    let _, tree = frame width height ignore dock
                                    Expect.isTrue (UiFocus.scopeOf tree).Element.FocusScope "dock owns focus scope"

                                    let panel = dock.panel.Value

                                    let scroll =
                                        match panel.state with

                                        | _ -> panel.ControlKey "scroll"

                                    Expect.isTrue (find scroll tree).Element.Focusable "scroll fallback is explicit"
            ]
    ]


module private SheetGeometry =

    open System
    open System.IO
    open System.Text.Json.Nodes
    open Expecto
    open Galatea.App.Common
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui

    open Galatea.App.ClientPanelScreenTestFixture

    let tests =
        testList
            "sheet geometry/unit"
            [
                testCase "key-value grids and grouped Config menus keep short labels close to their values"
                <| fun () ->
                    let grid =
                        PanelWidgets.kvGrid
                            palette
                            140
                            [ "ID", PanelWidgets.plain "value"; "Name", PanelWidgets.plain "label" ]

                    let area =
                        { Rect.Empty with
                            Width = 140
                            Height = 2
                        }

                    let tree = UiLayout.arrange UiViewState.Empty "" grid area area

                    for row in tree.Children do
                        Expect.equal row.Children[1].Bounds.X 8 "values align after the longest label and its padding"

                    let state =
                        initial ()
                        |> apply (ClientAction.OpenPanel PanelKind.Settings)
                        |> apply (
                            ClientAction.UpdatePanel(
                                PanelAction.SetField(FormField.SettingsFilter, TextEditor "notifications")
                            )
                        )

                    let _, tree = frame 140 40 ignore state

                    match (find PanelList.SettingsFields.terminalKey tree).Element.Node with
                    | ListBox spec ->
                        Expect.contains
                            (List.ofSeq spec.Items)
                            $"Notifications  ‹ {state.preferences.notifications.key} ›"
                            "the filtered choice stays close to its label"
                    | _ -> failtest "Expected grouped Settings rows"

                testCase "Standard Sheets keep identical geometry across filter, loading, and covered details"
                <| fun () ->
                    for width, height in [ 40, 12; 80, 24; 140, 40; 160, 16 ] do
                        let state =
                            initial ()
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> QueryResponseFixtures.configured SettingsFixtures.unconfigured

                        let geometry state =
                            let _, tree = frame width height ignore state in (find "inspector.sheet" tree).Bounds

                        let baseline = geometry state
                        let _, tree = frame width height ignore state

                        Expect.equal
                            (find (PanelList.SettingsFields.terminalKey) tree).Bounds.Width
                            (width - 4)
                            "the body spans the sheet inside its insets"

                        Expect.equal
                            (find (state.panel.Value.ControlKey "heading") tree).Bounds.Y
                            baseline.Y
                            "one top rule"

                        Expect.equal
                            (find (state.panel.Value.ControlKey "keybar") tree).Bounds.Y
                            (baseline.Bottom - 1)
                            "keybar is pinned"

                        Expect.equal baseline.Height (TerminalLayout.sheetHeight height) "viewport determines height"

                        let filtered =
                            apply
                                (ClientAction.UpdatePanel(
                                    PanelAction.SetField(FormField.SettingsFilter, TextEditor "no matches")
                                ))
                                state

                        Expect.equal (geometry filtered) baseline "empty filter stays anchored"

                        let covered =
                            PanelRouter.openPanel
                                (PanelPage.SettingsDetail(
                                    ConfigDetailModel.Create(
                                        SettingsDetail.Model false,
                                        Some SettingsFixtures.unconfigured.version
                                    )
                                ))
                                state

                        Expect.equal (geometry covered) baseline "covered details share viewport height"

                        let loading =
                            ClientState.sendPanelRequest
                                RequestContext.Default
                                (Request.HostStatus("pending", None, None))
                                state
                            |> fst

                        Expect.equal (geometry loading) baseline "loading does not move chrome"
                testCase "embedded rules without right tokens reach the edge without a trailing gap"
                <| fun () ->
                    let state = initial () |> apply (ClientAction.OpenPanel PanelKind.Context)
                    let screen, _ = frame 84 24 ignore state
                    let rules = screen.Split('\n') |> Array.filter (fun row -> row.StartsWith("── "))
                    Expect.isGreaterThan rules.Length 0 "embedded chrome is present"

                    Expect.isTrue (rules[0].EndsWith("────")) "the heading rule reaches the right edge"

                    Expect.isTrue
                        (rules[rules.Length - 1].EndsWith("[Esc Close]"))
                        "the keybar ends at its close target"

                    Expect.isFalse ((BottomChrome.supporting 84 state).hints.Contains "Esc Back") "sheet owns dismissal"
            ]


module private ListScaling =
    let private check key oldCap state =
        let _, short = frame 120 24 ignore state
        let screen, tall = frame 120 80 ignore state

        let visibleRows tree =
            let node = find key tree
            let bounds = node.Bounds
            let visible = bounds.Intersect node.Clip
            visible.Height

        Expect.isGreaterThan (visibleRows tall) oldCap "the tall viewport exceeds the old list cap"
        Expect.isGreaterThan (visibleRows tall) (visibleRows short) "more rows fit in the taller viewport"
        screen

    let tests =
        testList
            "panel list scaling/unit"
            [
                testCase "profile list uses the available sheet height"
                <| fun () ->
                    let state =
                        profiles ()
                        |> panelState (
                            PanelPage.Profiles(ProfilesModel.Create [ for index in 1..32 -> $"profile {index}" ])
                        )

                    check PanelList.Profiles.terminalKey 10 state |> ignore

                    let _, tree = frame 140 40 ignore state
                    let list = find PanelList.Profiles.terminalKey tree
                    Expect.isGreaterThan list.Clip.Height 10 "more than ten rows are visible, including after clipping"
                    let keybar = find (state.panel.Value.ControlKey "keybar") tree
                    let clip = list.Clip
                    Expect.isLessThanOrEqual clip.Bottom keybar.Bounds.Y "the list leaves the footer reachable"

                testCase "Status shows more host session and task rows in a tall sheet"
                <| fun () ->
                    let status =
                        { QueryResponseFixtures.hostStatus with
                            leaf_tasks_running = 20
                            leaf_tasks_limit = 20
                            sessions =
                                [
                                    {
                                        session = "root"
                                        selector = "root"
                                        title = None
                                        parent = None
                                        workdir = "/project"
                                        model = "fixture"
                                        state = SessionRunState.Running
                                        stepping = true
                                        turn_steps = 1
                                        consecutive_tool_failures = 0
                                        tokens_charged = 0L
                                        budget_limit = None
                                        last_activity = 0L
                                        tasks =
                                            [
                                                for index in 1..20 ->
                                                    {
                                                        task_id = $"task-{index}"
                                                        name = $"Task {index}"
                                                        state = HostTaskState.Running
                                                        elapsed_ms = None
                                                    }
                                            ]
                                    }
                                ]
                        }

                    let state =
                        initial ()
                        |> PanelRouter.openPanel (
                            PanelPage.Status
                                { StatusPanelState.init with
                                    snapshot = Some status
                                }
                        )

                    check (panelKey (StatusPanelState.listKey StatusList.Sessions) state) 10 state
                    |> ignore

                testCase "Rewind gives a tall dock to prompt rows and puts the impact in the top rule"
                <| fun () ->
                    let state =
                        rewind ()
                        |> ClientConversations.change "root" (fun view ->
                            let prompts =
                                [
                                    for index in 1..20 do
                                        let id = $"prompt-{index}"

                                        yield
                                            { ClientConversations.item
                                                  ("input:" + id)
                                                  ItemKind.User
                                                  "You"
                                                  $"Prompt {index}"
                                                  (ClientItemSource.Record(int64 (index + 1)))
                                                  ItemState.Included with
                                                record = Some(RecordId.create id)
                                                body = ClientItemBody.User(Some true)
                                            }
                                ]

                            { view with
                                timeline = ConversationTimeline.appendLive prompts view.timeline
                            })

                    let screen = check (panelKey "prompts" state) 15 state

                    let palette = TerminalTheme.createForBackground None
                    let dock = PanelView.render ignore palette None state state.panel.Value 110 10
                    Expect.equal (UiMeasure.height dock 110) 10 "prompt rows use the dock's full height budget"

                    let _, tree = frame 110 40 ignore state
                    let heading = find (panelKey "heading" state) tree
                    let prompts = find (panelKey "prompts" state) tree
                    let bounds = heading.Bounds
                    Expect.equal prompts.Bounds.Y bounds.Bottom "prompt rows start immediately below the rule"
                    Expect.stringContains screen "0 subsequent turns" "the latest prompt's impact is visible"

                testCase "ChoicePicker grows while keeping its description visible"
                <| fun () ->
                    let options =
                        [
                            for index in 1..36 ->
                                {
                                    key = $"option-{index}"
                                    label = $"Option {index}"
                                    description = String.replicate 15 "Choice detail. " + "Description-end"
                                }
                        ]

                    let picker = ChoicePicker.init ChoiceDestination.ThemeShortcut "Choose" options None
                    let state = initial () |> PanelRouter.openPanel (PanelPage.ChoicePicker picker)
                    let screen = check PanelList.Choices.terminalKey 8 state
                    Expect.stringContains screen "Description-end" "the whole wrapped description fits"
                    Expect.stringContains screen "[Esc Close]" "the keybar stays visible"

                testCase "Question shows more answer options in a tall dock"
                <| fun () ->
                    let question =
                        {
                            id = "prompt"
                            kind = QuestionKind.Prompt
                            text = "Choose an option"
                            options = [ for index in 1..24 -> $"Option {index}" ]
                        }

                    let state =
                        initial ()
                        |> ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { root with
                                            question = Some question
                                            state = SessionRunState.Waiting
                                        }
                                )
                            ))
                        |> fst

                    check PanelList.QuestionOptions.terminalKey 10 state |> ignore
            ]

let tests =
    testList "panel layout" (existingTests @ [ SheetGeometry.tests; ListScaling.tests ])
