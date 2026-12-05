module Galatea.App.ClientPanelLayoutTests

open System
open System.Collections.Generic
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.TestSupport

open Galatea.App.ClientPanelTestFixture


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
                                ServerFrame.Reply(HostReply.Group("runtime", GroupReply.Subscribed(Some visible)))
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
                                { root.context with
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

                    Expect.equal (clickActions 120 "footer.keys" quiet) [ ClientAction.OpenShortcuts ] "Help target"

                    let stage =
                        quiet
                        |> apply (ClientAction.EnableCompanion Galatea.Avatar.CompanionOptions.defaults)

                    Expect.equal
                        (clickActions 120 "footer.hide" stage)
                        [ ClientAction.Avatar AvatarAction.ToggleUiOverlay ]
                        "hide stage action"

                    let shell =
                        quiet
                        |> apply (ClientAction.SetShellMode true)
                        |> apply (ClientAction.InsertComposerText "pwd")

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
                testCase "panel keybar uses scoped Escape and search hint uses the list filter action"
                <| fun () ->
                    let browser = sessions ()
                    let screen, _ = frame 110 40 ignore browser
                    Expect.stringContains screen "[Esc Close]" "top-level close"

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
                        (clickActions 110 (covered.panel.Value.keyScope.key "escape") covered)
                        [ ClientAction.Escape ]
                        "back uses Escape"
                testCase "panel mouse shortcuts dispatch the same scoped actions as their keys"
                <| fun () ->
                    let browser = sessions ()
                    let context = initial () |> openPanel PanelKind.Context
                    let rewind = rewind ()
                    let approval = question ()
                    let search = initial () |> openPanel PanelKind.Search

                    for control, action, state in
                        [
                            panelKey "compact" context,
                            panelMessage (PanelMsg.Context ContextMsg.Compact) context,
                            context
                            panelKey "browse-tools" context,
                            panelMessage (PanelMsg.Context ContextMsg.BrowseTools) context,
                            context
                            inPanel PanelKind.Hub "detail:delete",
                            ClientAction.Detail(DetailAction.ConfirmSessionDelete "root"),
                            browser
                            panelKey "older" rewind,
                            panelMessage (PanelMsg.Rewind(RewindMsg.Older "older")) rewind,
                            rewind
                            inPanel PanelKind.Question (("submit-answer:" + "root" + ":" + "approval")),
                            ClientAction.SubmitQuestionAnswer("root", "approval"),
                            approval
                            panelKey "submit" search,
                            panelMessage (PanelMsg.Search(SearchMsg.Submit None)) search,
                            search
                        ] do
                        Expect.equal (clickActions 110 control state) [ action ] "panel mouse action"

                    let fork = panelMessage (PanelMsg.Rewind(RewindMsg.Fork "prompt")) rewind

                    Expect.equal
                        (clickActions 110 (panelKey "fork" rewind) rewind)
                        [ fork ]
                        "mouse fork targets the selected prompt"

                    let forked, effects = act fork rewind
                    Expect.isNone forked.panel "mouse fork closes the panel"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.Control(_, ControlRequest.Fork(_, _, Some "prompt"))) -> true
                             | _ -> false))
                        "mouse fork uses the selected prompt boundary"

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

                        Expect.equal
                            state.focusOrigin.key
                            (Some(state.panel.Value.keyScope.key (listKey)))
                            "opens on list"

                        let _, tree = frame 110 40 ignore state
                        let top = (find listKey tree).Bounds.Y
                        let filtering, _ = routeFocused "/" state
                        let key = PanelKeys.entry kind field

                        Expect.equal
                            filtering.focusOrigin.key
                            (Some(filtering.panel.Value.keyScope.key (key)))
                            "slash focuses top rule"

                        let _, tree = frame 110 40 ignore filtering
                        Expect.equal (find key tree).Bounds.Height 1 "inline editor occupies one row"
                        Expect.equal (find listKey tree).Bounds.Y top "filter does not shift rows"
                        let filtered = filtering |> set field "r"
                        let cleared = routeFocused "Esc" filtered |> fst
                        Expect.equal (ClientState.pageText field "" cleared) "" "first Escape clears"

                        Expect.equal
                            cleared.focusOrigin.key
                            (Some(cleared.panel.Value.keyScope.key (listKey)))
                            "returns to list"

                        Expect.isNone (routeFocused "Esc" cleared |> fst).panel "second Escape closes"
                        let empty = routeFocused "/" state |> fst |> routeFocused "Esc" |> fst
                        Expect.isSome empty.panel "empty active filter also unwinds before close"

                        Expect.equal
                            empty.focusOrigin.key
                            (Some(empty.panel.Value.keyScope.key (listKey)))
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
                                next.panel.Value.keyScope.key (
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

                                        | _ -> panel.keyScope.key "scroll"

                                    Expect.isTrue (find scroll tree).Element.Focusable "scroll fallback is explicit"
            ]
    ]


module private SheetGeometry =

    open System
    open System.Collections.Generic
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
                testCase "Standard Sheets keep identical geometry across filter, loading, and covered details"
                <| fun () ->
                    for width, height in [ 40, 12; 80, 24; 126, 40; 160, 16 ] do
                        let state =
                            initial ()
                            |> apply (ClientAction.OpenPanel PanelKind.Settings)
                            |> PanelRouter.update (ClientPanel.acceptSettings SettingsFixtures.unconfigured)

                        let geometry state =
                            let _, tree = frame width height ignore state in (find "inspector.sheet" tree).Bounds

                        let baseline = geometry state
                        let _, tree = frame width height ignore state

                        Expect.equal
                            (find (PanelList.SettingsFields.terminalKey) tree).Bounds.Width
                            (min 96 (width - 4))
                            "body measure is bounded in the actual layout"

                        Expect.equal
                            (find (state.panel.Value.keyScope.key "heading") tree).Bounds.Y
                            baseline.Y
                            "one top rule"

                        Expect.equal
                            (find (state.panel.Value.keyScope.key "keybar") tree).Bounds.Y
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
                                        Some SettingsFixtures.unconfigured
                                    )
                                ))
                                state

                        Expect.equal (geometry covered) baseline "covered details share viewport height"

                        let loading =
                            PanelRouter.update (fun panel -> { panel with request = Some "pending" }) state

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


let tests = testList "panel layout" (existingTests @ [ SheetGeometry.tests ])
