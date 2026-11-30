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
    [ testList
          "unit"
          [ testCase "wide conversation uses the full pane and independently activates Session strip chips"
            <| fun () ->
                let grandchild =
                    { QueryResponseFixtures.snapshot "grandchild" with
                        state = SessionRunState.Running
                        parent = Some "child"
                        root = "root" }

                let selected =
                    initial ()
                    |> apply (ClientAction.SelectSession "child")
                    |> fun state ->
                        { state with
                            sessions = Map.ofList [ "root", root; "child", child; "grandchild", grandchild ] }

                for width in [ 80; 116; 160 ] do
                    let _, tree = frame width 40 ignore selected
                    let transcript = find "conversation" tree
                    Expect.equal transcript.Bounds.Width (width - 2) "only the standard transcript insets remain"

                    Expect.isLessThan
                        (find "subagents.strip" tree).Bounds.Y
                        transcript.Bounds.Y
                        "strip sits above the transcript"

                    for key, action in
                        [ "strip.sessions", ClientAction.OpenPanel PanelKind.Sessions
                          "strip.parent", ClientAction.SelectSession "root"
                          "strip.child:grandchild", ClientAction.SelectSession "grandchild" ] do
                        Expect.equal (clickActions width key selected) [ action ] "strip action"
            testCase "wide channel uses the transcript width and member overflow preserves channel return"
            <| fun () ->
                let visible =
                    { room with
                        coordinator = Some worker.handle
                        members =
                            [ { worker with
                                  state = Some SessionRunState.Running } ] }

                let state =
                    channelsWith [ visible ]
                    |> apply (ClientAction.Channel(ChannelAction.Open "room"))

                let screen, tree = frame 140 40 ignore state

                Expect.equal (find "conversation" tree).Bounds.Width 138 "channel timeline fills the work pane"

                Expect.stringContains screen "@worker · running · [coord]" "member activity and coordinator are visible"

                Expect.equal
                    (clickActions 140 "channel:member:worker" state)
                    [ ClientAction.OpenChannelSession "worker" ]
                    "member opens the private Session"

                for width in [ 20; 140 ] do
                    Expect.equal
                        (clickActions width "strip.members" state)
                        [ ClientAction.Channel(ChannelAction.Manage "room") ]
                        "Members works at every usable width"

                let detail =
                    state |> apply (ClientAction.Channel(ChannelAction.Manage "room")) |> ready

                let actions =
                    clickActions 110 (inPanel PanelKind.ChannelDetail (PanelButton.OpenMemberSession "worker")) detail

                Expect.equal
                    actions
                    [ ClientAction.OpenChannelSession "worker" ]
                    "overflow opens the same Session action"

                let memberSession =
                    actions |> List.fold (fun snapshot action -> apply action snapshot) detail

                Expect.equal
                    (memberSession.channelReturn |> Option.map _.channelId)
                    (Some "room")
                    "member keeps the channel bookmark"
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
                                window_tokens = 1000L } }

                let reader =
                    TranscriptState()
                        .SetEntries(
                            [ { id = "reply"
                                kind = TranscriptKind.AssistantMessage
                                summary = TranscriptSummary.plain ""
                                text = String.concat "\n" (List.replicate 50 "line")
                                readFailed = false
                                state = ItemState.Complete
                                complete = true
                                expanded = true } ]
                        )
                        .Layout(120, 25)
                        .Scroll(-1)

                let active =
                    { state with
                        sessions = state.sessions.Add("root", session) }
                    |> apply (ClientAction.SetReader(state.readerKey, reader))
                    |> apply (ClientAction.InsertComposerText "follow-up")

                for key, action in
                    [ "horizon.model", ClientAction.OpenModelSettings
                      "horizon.context", ClientAction.OpenPanel PanelKind.Context
                      "horizon.latest", ClientAction.JumpToLatest
                      "footer.permission", ClientAction.CyclePermissionMode
                      "footer.workdir", ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir)
                      "composer:send", ClientAction.ComposerEnter
                      "composer:stop", ClientAction.StopAgent ] do
                    Expect.equal (clickActions 140 key active) [ action ] "independent chrome hit"

                let _, narrow = frame 40 16 ignore active

                Expect.equal
                    (find ComposerControl.Editor.key narrow).Bounds.Width
                    28
                    "Send and Stop reserve only their labels"

                let quiet = initial ()

                Expect.equal
                    (clickActions 120 "footer.keys" quiet)
                    [ ClientAction.OpenPanel PanelKind.Help ]
                    "Help target"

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

                Expect.equal (clickActions 120 "composer:run" shell) [ ClientAction.ComposerEnter ] "Run shares Enter"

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
                Expect.equal (clickActions 110 "sessions:escape" browser) [ ClientAction.Escape ] "close action"

                Expect.equal
                    (clickActions 110 "sessions:filter-hint" browser)
                    [ ClientAction.FocusPanelFilter PanelField.SessionQuery ]
                    "filter action"

                let filtered = browser |> set PanelField.SessionQuery "root"
                let screen, _ = frame 110 40 ignore filtered
                Expect.stringContains screen "[Esc Clear filter]" "the first Escape clears the filter"

                Expect.equal (clickActions 110 "sessions:escape" filtered) [ ClientAction.Escape ] "clear uses Escape"

                let covered =
                    initial ()
                    |> openPanel PanelKind.Settings
                    |> apply ClientAction.OpenModelSettings

                let screen, _ = frame 110 40 ignore covered
                Expect.stringContains screen "[Esc Back]" "covered panel indicates back"

                Expect.equal (clickActions 110 "model-picker:escape" covered) [ ClientAction.Escape ] "back uses Escape"
            testCase "panel mouse shortcuts dispatch the same scoped actions as their keys"
            <| fun () ->
                let browser = sessions ()

                for kind, control, action, state in
                    [ PanelKind.Context,
                      PanelButton.Compact,
                      ClientAction.CompactContext None,
                      initial () |> openPanel PanelKind.Context
                      PanelKind.Context,
                      PanelButton.BrowseTools,
                      ClientAction.BrowseTools,
                      initial () |> openPanel PanelKind.Context
                      PanelKind.Sessions,
                      PanelButton.Delete,
                      ClientAction.Detail(DetailAction.ConfirmSessionDelete "root"),
                      browser
                      PanelKind.Sessions, PanelButton.MoreResults, ClientAction.SearchSessions(Some "older"), browser
                      PanelKind.Rewind, PanelButton.MoreResults, ClientAction.LoadHistory(Some "older", None), rewind ()
                      PanelKind.Question,
                      PanelButton.SubmitAnswer("root", "approval"),
                      ClientAction.SubmitQuestionAnswer("root", "approval"),
                      question ()
                      PanelKind.Rename,
                      PanelButton.Rename,
                      ClientAction.SubmitSessionTitle,
                      initial () |> openPanel PanelKind.Rename
                      PanelKind.Search,
                      PanelButton.Submit,
                      ClientAction.SearchHistory None,
                      initial () |> openPanel PanelKind.Search ] do
                    Expect.equal (clickActions 110 (inPanel kind control) state) [ action ] "panel mouse action"

                Expect.equal
                    (clickActions 110 (inPanel PanelKind.Rewind PanelButton.Fork) (rewind ()))
                    [ ClientAction.ForkBeforePrompt "prompt"; ClientAction.ClosePanel ]
                    "mouse fork keeps the same close sequence"

                let actions = ResizeArray<ClientAction>()
                let _, tree = frame 110 40 actions.Add browser
                let list = find (main PanelKind.Sessions) tree
                clickAt (list.Bounds.X + 2) list.Bounds.Y tree browser |> ignore

                Expect.contains
                    (actions |> List.ofSeq |> List.collect actionsOnly)
                    (ClientAction.UpdatePanel(PanelOwner.Active, PanelAction.ToggleExpandedSession "root"))
                    "the parent marker toggles its own tree"

                Expect.isFalse
                    (actions
                     |> Seq.collect actionsOnly
                     |> Seq.exists (function
                         | ClientAction.OpenBrowserSession _ -> true
                         | _ -> false))
                    "clicking the marker does not open the Session"
            testCase "channel and path panel buttons use list key and history actions"
            <| fun () ->
                let memberTarget = worker.actor_id, worker.handle

                let history =
                    picker ()
                    |> ClientPanels.update (fun panel ->
                        match panel.state with
                        | PanelState.PathPicker picker ->
                            let withHistory =
                                { picker with
                                    back = [ { directory = "/"; highlighted = None } ]
                                    forward =
                                        [ { directory = "/project/src"
                                            highlighted = None } ] }

                            { panel with
                                state = PanelState.PathPicker withHistory }
                        | _ -> panel)

                for kind, button, action, state in
                    [ PanelKind.Channels,
                      PanelButton.ManageChannel,
                      ClientAction.Channel(ChannelAction.Manage "room"),
                      channels ()
                      PanelKind.Channels,
                      PanelButton.MoreResults,
                      ClientAction.Channel(ChannelAction.ListMore "next"),
                      channels ()
                      PanelKind.ChannelDetail,
                      PanelButton.Coordinator,
                      ClientAction.Channel(ChannelAction.ToggleCoordinator memberTarget),
                      manage ()
                      PanelKind.ChannelDetail,
                      PanelButton.MuteMember,
                      ClientAction.Channel(ChannelAction.ToggleMuted memberTarget),
                      manage ()
                      PanelKind.ChannelDetail,
                      PanelButton.TriggerMember,
                      ClientAction.Channel(ChannelAction.TriggerMember memberTarget),
                      manage ()
                      PanelKind.ChannelDetail,
                      PanelButton.RemoveMember,
                      ClientAction.Channel(ChannelAction.RemoveMember memberTarget),
                      manage ()
                      PanelKind.PathPicker, PanelButton.PathBack, ClientAction.PathPicker PathPickerAction.Back, history
                      PanelKind.PathPicker,
                      PanelButton.PathForward,
                      ClientAction.PathPicker PathPickerAction.Forward,
                      history ] do
                    Expect.equal (clickActions 110 (inPanel kind button) state) [ action ] "panel shortcut action"
            for kind, create, slot, field in
                [ PanelKind.Sessions, sessions, PanelListSlot.Main, PanelField.SessionQuery
                  PanelKind.Tools, tools, PanelListSlot.Capabilities, PanelField.CapabilityQuery
                  PanelKind.PathPicker, picker, PanelListSlot.Main, PanelField.PathFilter
                  PanelKind.Profiles, profiles, PanelListSlot.Main, PanelField.ProfileFilter
                  PanelKind.Channels, channels, PanelListSlot.Main, PanelField.ChannelFilter ] do
                testCase (sprintf "%A opens on list and inline filter keeps rows stable through clear and close" kind)
                <| fun () ->
                    let state = create ()
                    let listKey = PanelControlKey.list kind slot
                    Expect.equal state.focusOrigin.key (Some listKey) "opens on list"
                    let _, tree = frame 110 40 ignore state
                    let top = (find listKey tree).Bounds.Y
                    let filtering, _ = routeFocused "/" state
                    let key = PanelControlKey.entry kind field
                    Expect.equal filtering.focusOrigin.key (Some key) "slash focuses top rule"
                    let _, tree = frame 110 40 ignore filtering
                    Expect.equal (find key tree).Bounds.Height 1 "inline editor occupies one row"
                    Expect.equal (find listKey tree).Bounds.Y top "filter does not shift rows"
                    let filtered = filtering |> set field "r"
                    let cleared = routeFocused "Esc" filtered |> fst
                    Expect.equal (ClientState.pageText field "" cleared) "" "first Escape clears"
                    Expect.equal cleared.focusOrigin.key (Some listKey) "returns to list"
                    Expect.isNone (routeFocused "Esc" cleared |> fst).panel "second Escape closes"
                    let empty = routeFocused "/" state |> fst |> routeFocused "Esc" |> fst
                    Expect.isSome empty.panel "empty active filter also unwinds before close"
                    Expect.equal empty.focusOrigin.key (Some listKey) "empty filter returns to list"
            testCase "inline top-rule editors stay visible at 40x12"
            <| fun () ->
                for create, field in
                    [ sessions, PanelField.SessionQuery
                      tools, PanelField.CapabilityQuery
                      picker, PanelField.PathFilter
                      profiles, PanelField.ProfileFilter
                      channels, PanelField.ChannelFilter ] do
                    let state = create () |> apply (ClientAction.FocusPanelFilter field)
                    let _, tree = frame 40 12 ignore state
                    let input = find (PanelControlKey.entry state.panel.Value.name field) tree
                    Expect.isGreaterThan input.Clip.Width 0 "filter has visible input columns"
                    Expect.equal input.Bounds.Height 1 "filter remains a single row"
            for kind, create, field, expected in
                [ PanelKind.Sessions, sessions, PanelField.SessionQuery, ClientAction.SearchSessions None
                  PanelKind.Tools, tools, PanelField.CapabilityQuery, ClientAction.SearchCapabilities ] do
                testCase (sprintf "%A Enter submits inline search and returns to list" kind)
                <| fun () ->
                    let state =
                        create () |> apply (ClientAction.FocusPanelFilter field) |> set field "read"

                    let next, _ = invoke "Enter" (PanelControlKey.entry kind field) state

                    Expect.equal
                        next.focusOrigin.key
                        (Some(
                            PanelControlKey.list
                                kind
                                (if kind = PanelKind.Tools then
                                     PanelListSlot.Capabilities
                                 else
                                     PanelListSlot.Main)
                        ))
                        "submit returns focus"

                    expectAction "Enter" (PanelControlKey.entry kind field) expected state
            testCase "every panel heading omits Back and docks trap focus at compact sizes"
            <| fun () ->
                let states =
                    [ for kind in FSharp.Reflection.FSharpType.GetUnionCases typeof<PanelKind> do
                          let value =
                              FSharp.Reflection.FSharpValue.MakeUnion(kind, [||]) |> nonNull :?> PanelKind

                          match PanelState.tryCreate value with
                          | Some state -> yield ClientPanels.openPanel state (initial ())
                          | None -> ()
                      yield manage ()
                      yield picker ()
                      yield question ()
                      yield rewind ()
                      yield ClientPanels.openPanel (PanelState.Btw("question", None)) (initial ()) ]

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

                        if TerminalLayout.isDockedGate state.panel.Value.name then
                            let kind = state.panel.Value.name
                            Expect.equal (TerminalLayout.panelSurface kind) PanelSurface.DockedGate "compact taxonomy"
                            Expect.isTrue scope.Element.FocusScope "dock traps focus"

                            let draft =
                                { ClientState.create "/project" "draft" with
                                    conversationDefaults = Some SettingsFixtures.unconfigured }
                                |> ClientPanels.openPanel state.panel.Value.state

                            for dock in [ state; draft ] do
                                let dock =
                                    dock
                                    |> apply (
                                        ClientAction.SetEditor(ClientState.composerKey dock, TextEditor "do not send")
                                    )

                                let _, effects = act ClientAction.ComposerEnter dock
                                Expect.isEmpty effects "dock guards composer Enter"
                                let _, tree = frame width height ignore dock
                                Expect.isTrue (UiFocus.scopeOf tree).Element.FocusScope "dock owns focus scope"

                                Expect.isTrue
                                    (find (PanelControlKey.scroll kind PanelScroll.Content) tree).Element.Focusable
                                    "scroll fallback is explicit" ] ]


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

    open Galatea.App.ClientQuickSetupTestFixture

    let tests =
        testList
            "sheet geometry/unit"
            [ testCase "Standard Sheets keep identical geometry across filter, loading, and covered details"
              <| fun () ->
                  for width, height in [ 40, 12; 80, 24; 126, 40; 160, 16 ] do
                      let state =
                          initial ()
                          |> apply (ClientAction.OpenPanel PanelKind.Settings)
                          |> ClientPanels.update (ClientPanel.acceptSettings SettingsFixtures.unconfigured)

                      let geometry state =
                          let _, tree = frame width height ignore state in (find "inspector.sheet" tree).Bounds

                      let baseline = geometry state
                      let _, tree = frame width height ignore state

                      Expect.equal
                          (find (PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields) tree)
                              .Bounds.Width
                          (min 96 (width - 4))
                          "body measure is bounded in the actual layout"

                      Expect.equal (find "settings:heading" tree).Bounds.Y baseline.Y "one top rule"

                      Expect.equal (find "settings:keybar" tree).Bounds.Y (baseline.Bottom - 1) "keybar is pinned"

                      Expect.equal baseline.Height (TerminalLayout.sheetHeight height) "viewport determines height"

                      let filtered =
                          apply
                              (ClientAction.UpdatePanel(
                                  PanelOwner.Active,
                                  PanelAction.SetField(PanelField.SettingsFilter, TextEditor "no matches")
                              ))
                              state

                      Expect.equal (geometry filtered) baseline "empty filter stays anchored"

                      let covered =
                          ClientPanels.openPanel
                              (PanelState.SettingsDetail(SettingsDetail.Model false, Some SettingsFixtures.unconfigured))
                              state

                      Expect.equal (geometry covered) baseline "covered details share viewport height"

                      let loading =
                          ClientPanels.update (fun panel -> { panel with request = Some "pending" }) state

                      Expect.equal (geometry loading) baseline "loading does not move chrome"
              testCase "embedded rules without right tokens reach the edge without a trailing gap"
              <| fun () ->
                  for state in [ openSetup (); initial () |> apply (ClientAction.OpenPanel PanelKind.Context) ] do
                      let screen, _ = frame 84 24 ignore state
                      let rules = screen.Split('\n') |> Array.filter (fun row -> row.StartsWith("── "))
                      Expect.isGreaterThan rules.Length 0 "embedded chrome is present"

                      Expect.isTrue (rules[0].EndsWith("────")) "the heading rule reaches the right edge"

                      Expect.isTrue
                          (rules[rules.Length - 1].EndsWith("[Esc Close]"))
                          "the keybar ends at its close target"

                      Expect.isFalse
                          ((ClientBottomPane.supporting 84 state).hints.Contains "Esc Back")
                          "sheet owns dismissal" ]


let tests = testList "panel layout" (existingTests @ [ SheetGeometry.tests ])
