module Galatea.App.ClientLayoutStateTests

open System.Text.Json
open Expecto
open Galatea.App.TestPaths
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private act action state =
    (ClientTransition.update 0L) (ClientEvent.Act action) state

let private sentId effects =
    effects
    |> List.pick (function
        | ClientEffect.Send request -> Some(Request.id request)
        | _ -> None)

let private reply kind id data state =
    let notification =
        if kind = "settings" then
            ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.snapshot data))
        else
            (if kind = "history" then
                 HistoryResponseFixtures.notification "s" (id, data)
             else
                 QueryResponseFixtures.notification (kind, id, data))

    (ClientTransition.update 0L) (ClientEvent.Received notification) state |> fst

let private json value = TestJson.element value

let private previewData path (text: string) =
    let length = int64 (System.Text.Encoding.UTF8.GetByteCount text)

    json (
        TestJson.objectValue
            [
                "path", box (absolutePath ("/project/" + path))
                "text", box (text)
                "source_version", box ("v1")
                "media_type", box ("text/plain")
                "range_start", box (0L)
                "range_end", box (length)
                "file_byte_length", box (length)
                "complete", box (true)
            ]
    )

let private withSession sessionState runningCalls blockedCalls =
    let initial = ClientState.create (absolutePath "/project") "first"

    let session =
        {
            group_id = None
            session = "session-1"
            selector = "first"
            title = None
            preview = ""
            parent = None
            state = sessionState
            stepping = sessionState = SessionRunState.Running
            binding =
                {
                    provider = None
                    model = "fixture"
                    reasoning_effort = None
                    tools = []
                    permission_mode = SessionPermissionMode.Ask
                }
            todos = None
            question = None
            root = "session-1"
            profile = None
            workspace = WorkspaceSnapshot.Dir((absolutePath "/project"), SnapshotAccess.ReadWrite)
            head = None
            budget_limit = None
            revision = 0L
            instance = "fixture"
            tokens_charged = 0L
            context =
                {
                    estimated_tokens = None
                    window_tokens = 1000L
                }
        }

    let taskWithState taskState callId =
        {
            session = session.session
            id = callId
            call_id = callId
            name = "file.read"
            arguments = "{}"
            state = taskState
            facts = None
            started_at_ms = None
            summary =
                {
                    action = "Read"
                    subject = None
                    outcome = None
                }
        }

    let records =
        List.map (taskWithState TaskRunState.Running) runningCalls
        @ List.map (taskWithState TaskRunState.Waiting) blockedCalls
        |> fun tasks -> SessionRecords.addTasks tasks SessionRecords.empty

    { initial with
        connection = ConnectionState.Connected
        sessions = QueryResponseFixtures.cached [ session.session, session ]
        records = Map.ofList [ session.session, records ]
        conversations =
            initial.conversations.Add(
                "first",
                ((initial.conversations["first"]) |> ConversationState.bind (session.session))
            )
    }

let tests =
    testList
        "client layout state"
        [
            testList
                "unit"
                [
                    testCase "Standard Sheets keep fixed heights and Compact Docks leave the composer visible"
                    <| fun () ->
                        let initial = ClientState.create (absolutePath "/project") "first"

                        let catalog =
                            { SettingsFixtures.defaults with
                                provider_models = Map.ofList [ "openai", [ for i in 1..30 -> sprintf "model-%d" i ] ]
                            }

                        let picker =
                            initial
                            |> act ClientAction.OpenModelSettings
                            |> fst
                            |> QueryResponseFixtures.configured catalog

                        let frame width height (state: ClientSnapshot) =
                            let inputs: TerminalClientView.FrameInputs =
                                {
                                    columns = width
                                    lines = height
                                    palette = TerminalTheme.createForBackground (Some(10uy, 15uy, 21uy))
                                    pulse = 0
                                    dispatch = ignore


                                    terminalLink = None
                                    nextCompanionDisplay = fun display -> display.Next
                                    nextCompanionCharacter = None
                                    renderAvatar =
                                        Some(fun columns rows _ ->
                                            Some(
                                                Ui.text "stage"
                                                |> Ui.key "test.stage"
                                                |> Ui.fixedWidth columns
                                                |> Ui.fixedHeight rows,
                                                None
                                            ))
                                }

                            let bounds =
                                {
                                    X = 0
                                    Y = 0
                                    Width = width
                                    Height = height
                                }

                            UiLayout.arrange UiViewState.Empty "" (TerminalClientView.render inputs state) bounds bounds

                        let find key frame =
                            UiLayout.tryFind (fun node -> node.Element.Key = key) frame

                        let bounds key frame =
                            find key frame
                            |> Option.map _.Bounds
                            |> Option.defaultWith (fun () -> failtestf "Missing %s" key)

                        for width, height in [ 80, 24; 126, 50 ] do
                            let compact = frame width height picker
                            let drawer = bounds "compact.dock" compact
                            let rule = bounds (picker.panel.Value.ControlKey "heading") compact
                            let transcript = bounds "conversation" compact

                            Expect.equal
                                (drawer.X, drawer.Width, drawer.Y + drawer.Height)
                                (0, width, (bounds ComposerControl.Editor.key compact).Y - 1)
                                "the dock fills the pane width and ends on the last row"

                            if height = 24 then
                                Expect.isTrue
                                    (drawer.Height > 0 && drawer.Height <= 12)
                                    "the short picker stays compact"
                            else
                                Expect.isGreaterThan drawer.Height 12 "the taller picker grows with its catalog"

                                let models =
                                    bounds (picker.panel.Value.ControlKey(PanelList.Models.terminalKey)) compact

                                Expect.isGreaterThan models.Height 7 "more model rows become visible"

                            Expect.equal
                                (rule.X, rule.Width, rule.Height, rule.Y)
                                (0, width, 1, drawer.Y)
                                "one full-width divider is immediately above the drawer"

                            Expect.isTrue
                                (transcript.Height > 0 && transcript.Y + transcript.Height <= drawer.Y)
                                "the transcript still has reading rows above the divider"

                            Expect.equal
                                (bounds (picker.panel.Value.ControlKey(PanelList.Models.terminalKey)) compact).X
                                2
                                "the drawer has two horizontal padding cells"

                            Expect.isSome
                                (find ComposerControl.Editor.key compact)
                                "the composer remains visible behind the focus trap"

                        let config =
                            initial
                            |> QueryResponseFixtures.withPmx (
                                AvatarSettingFields.defaultsForModel (absolutePath "/model.pmx")
                            )
                            |> act (ClientAction.OpenPanel PanelKind.Settings)
                            |> fst
                            |> QueryResponseFixtures.configured catalog

                        let wide = frame 126 40 config
                        let stage = bounds "test.stage" wide
                        let drawer = bounds "inspector.sheet" wide

                        Expect.equal
                            (stage.X, stage.Y, stage.Width, stage.Height)
                            (0, 0, 126, 40)
                            "the backdrop spans the terminal"

                        Expect.equal
                            (drawer.X, drawer.Width, drawer.Y + drawer.Height)
                            (0, 126, 40)
                            "Config spans the backdrop"

                        Expect.isTrue
                            (drawer.Height > (bounds "compact.dock" (frame 126 40 picker)).Height)
                            "Config grows beyond the compact model drawer"

                        let narrow = frame 90 40 config

                        Expect.equal
                            (bounds "test.stage" narrow).Width
                            90
                            "the backdrop stays active under compact Config"

                        let short = frame 80 12 config |> bounds "inspector.sheet"
                        Expect.equal (short.Y, short.Height) (0, 12) "a tall drawer stops below the separator"

                    testCase "the full backdrop is bright in the empty center and frosted only where covered"
                    <| fun () ->
                        let palette = TerminalTheme.createForBackground (Some(10uy, 15uy, 21uy))
                        let bright = Rgb(250uy, 240uy, 230uy)

                        let renderAt width (state: ClientSnapshot) =
                            let viewport =
                                {
                                    X = 0
                                    Y = 0
                                    Width = width
                                    Height = 25
                                }

                            let inputs: TerminalClientView.FrameInputs =
                                {
                                    columns = viewport.Width
                                    lines = viewport.Height
                                    palette = palette
                                    pulse = 0
                                    dispatch = ignore


                                    terminalLink = None
                                    nextCompanionDisplay = fun display -> display.Next
                                    nextCompanionCharacter = None
                                    renderAvatar =
                                        Some(fun _ _ _ ->
                                            Some(
                                                Ui.canvas
                                                    {
                                                        Measure = fun _ -> viewport.Height
                                                        Focusable = false
                                                        Draw =
                                                            fun painter ->
                                                                painter.FillAll(
                                                                    Style.withBackground bright Style.Default
                                                                )
                                                    }
                                                |> Ui.fill,
                                                None
                                            ))
                                }

                            let root =
                                UiLayout.arrange
                                    UiViewState.Empty
                                    ""
                                    (TerminalClientView.render inputs state)
                                    viewport
                                    viewport

                            let cells = CellBuffer(viewport.Width, viewport.Height)
                            let theme = TerminalTheme.theme palette
                            let path = System.Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)

                            UiDraw.draw theme UiViewState.Empty "" path ValueNone theme.Text cells root
                            |> ignore

                            cells

                        let render = renderAt 82

                        let enableAvatar =
                            QueryResponseFixtures.withPmx (
                                AvatarSettingFields.defaultsForModel (absolutePath "/model.pmx")
                            )

                        let enabled = ClientState.create (absolutePath "/project") "first" |> enableAvatar

                        let empty = render enabled
                        Expect.equal empty[81, 10].Style.Background bright "landing center is unfiltered"
                        Expect.equal empty[81, 0].Style.Background bright "the backdrop stays bright at the top edge"

                        Expect.equal
                            empty[81, 23].Style.Background
                            (Rgb(106uy, 105uy, 105uy))
                            "footer is subtly frosted"

                        let childSession = withSession SessionRunState.Idle [] []

                        let child =
                            { (childSession.sessions.detail "session-1").Value with
                                parent = Some "parent"
                            }

                        let childLanding =
                            { childSession with
                                sessions = childSession.sessions.observe DetailSource.Read child
                            }
                            |> enableAvatar
                            |> render

                        Expect.equal
                            childLanding[81, 10].Style.Background
                            bright
                            "subagent indicators leave the empty backdrop bright"

                        let reader =
                            TranscriptState()
                                .SetEntries(
                                    [
                                        {
                                            id = "reply"
                                            kind = TranscriptKind.AssistantMessage
                                            summary = TranscriptSummary.plain ""
                                            text = "Conversation"
                                            readFailed = false
                                            state = ItemState.Complete
                                            complete = true
                                            expanded = true
                                        }
                                    ]
                                )
                                .Layout(80, 16)

                        let occupied =
                            ClientTransition.commitReaders
                                (Map.ofList [ ReaderKey.Conversation "first", reader ])
                                enabled

                        let undimmed =
                            render
                                { occupied with
                                    preferences =
                                        { occupied.preferences with
                                            backdropDim = 0
                                        }
                                }

                        Expect.equal undimmed[81, 10].Style.Background bright "0% leaves the transcript backdrop bright"
                        Expect.isEmpty undimmed.GraphicsScrims "0% emits no scrim geometry"

                        let shaded = render occupied
                        let frost = Rgb(106uy, 105uy, 105uy)

                        Expect.equal
                            shaded[81, 10].Style.Background
                            frost
                            "occupied conversation dims the backdrop uniformly"

                        Expect.equal shaded[81, 0].Style.Background frost "the transcript begins at the top edge"

                        Expect.isTrue
                            ([ 0..24 ]
                             |> List.exists (fun row -> (shaded.RowText row).Contains "Conversation"))
                            "transcript text is visible through the same frame"

                        let config, _ = act (ClientAction.OpenPanel PanelKind.Settings) enabled
                        let drawer = render config
                        Expect.equal drawer[81, 24].Style.Background frost "Config frosts the backdrop to the edge"

                        let hidden, _ = act (ClientAction.Avatar AvatarAction.ToggleUiOverlay) occupied
                        let unobstructed = render hidden
                        Expect.equal unobstructed[81, 0].Style.Background bright "hiding clears the top row scrim"

                        Expect.equal
                            unobstructed[81, 10].Style.Background
                            bright
                            "hiding removes the conversation scrim"

                        let hint = unobstructed.RowText 24
                        Expect.stringContains hint "Esc show UI" "restore hint remains visible"
                        Expect.stringContains hint "m display" "the hint names the exact key to press"
                        Expect.stringContains hint "c color" "PMX offers the shared color shortcut"

                        let companion =
                            ClientState.create (absolutePath "/project") "first"
                            |> QueryResponseFixtures.withCompanion CompanionOptions.defaults
                            |> (act (ClientAction.Avatar(AvatarAction.SetUiHidden true)) >> fst)

                        for width, expected in
                            [
                                20, "[Esc show UI]"
                                24, "[Esc show UI]"
                                25, "[Esc show UI] [m display]"
                                30, "[Esc show UI] [m display]"
                                34, "[Esc show UI] [m display]"
                                35, "[Esc show UI] [m display] [c color]"
                                47, "[Esc show UI] [m display] [c color]"
                                82, "[Esc show UI] [m display] [c color]"
                            ] do
                            let bottom = (renderAt width companion).RowText(24).Trim()
                            Expect.equal bottom expected "controls fit exactly in the available width"

                        let failed =
                            match act (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor) companion with
                            | pending, [ ClientEffect.SavePreferences(id, _) ] ->
                                ClientTransition.update 0L (ClientEvent.PreferencesSaved(id, Error "disk full")) pending
                                |> fst
                            | _, effects -> failtestf "Expected a preference save, got %O" effects

                        let narrow = (renderAt 30 failed).RowText 24
                        Expect.stringContains narrow "Esc show UI" "restore stays visible alongside the error"
                        Expect.stringContains narrow "disk full" "the save error takes priority over shortcut hints"


                        let restored, _ = act ClientAction.Escape hidden
                        Expect.equal ((render restored)[81, 10]) shaded[81, 10] "Escape restores the conversation layer"

                    testCase "settings survives a picker and does not steal the view on response"
                    <| fun _ ->
                        let initial = ClientState.create (absolutePath "/project") "first"
                        let settings, effects = act (ClientAction.OpenPanel PanelKind.Settings) initial
                        let requestId = sentId effects

                        Expect.equal
                            (settings.panel |> Option.map _.name)
                            (Some PanelKind.Settings)
                            "settings opens as a panel"

                        let settingsId = settings.panel.Value.scope

                        let picker, _ = act (ClientAction.OpenPanel PanelKind.Hub) settings
                        Expect.equal (picker.panel |> Option.map _.name) (Some PanelKind.Hub) "picker covers settings"

                        let receivedWhileCovered =
                            reply "settings" requestId (json (TestJson.objectValue [ "version", box ("1") ])) picker

                        Expect.equal
                            (receivedWhileCovered.panel |> Option.map _.name)
                            (Some PanelKind.Hub)
                            "late response does not steal active panel"

                        let restored, _ = act ClientAction.ClosePanel receivedWhileCovered

                        Expect.equal
                            (restored.panel |> Option.map _.scope)
                            (Some settingsId)
                            "closing picker restores settings"

                        Expect.equal
                            (restored.conversationDefaults |> Option.map _.version)
                            (Some "1")
                            "settings retained across picker"

                        let dismissed, _ = act ClientAction.JumpToLatest restored

                        let receivedDismissed =
                            reply "settings" requestId (json (TestJson.objectValue [ "version", box ("2") ])) dismissed

                        Expect.isNone receivedDismissed.panel "late response does not reopen dismissed settings"
                    testCase "settings apply keeps its receipt and failure on the settings panel"
                    <| fun _ ->
                        let initial = ClientState.create (absolutePath "/project") "first"
                        let opened, getEffects = act (ClientAction.OpenPanel PanelKind.Settings) initial

                        let loaded =
                            reply
                                "settings"
                                (sentId getEffects)
                                (json (TestJson.objectValue [ "version", box ("old") ]))
                                opened

                        let apply state =
                            ClientState.querySettings
                                None
                                RequestContext.Default
                                (SettingsFixtures.update
                                    { SettingsFixtures.defaults with
                                        version = "old"
                                    }
                                    [
                                        ConfigurationSection.Model(
                                            Some
                                                { SettingsFixtures.defaults.config.model.Value with
                                                    model = "new"
                                                }
                                        )
                                    ])
                                state

                        let applying, applyEffects = apply loaded
                        let applyId = sentId applyEffects
                        Expect.isTrue (applying.pending.ContainsKey applyId) "the pending operation owns the save"

                        Expect.isNone
                            (PanelRouter.activeRequest applying applying.panel.Value)
                            "saving does not replace the settings read"

                        let saved =
                            reply "settings" applyId (json (TestJson.objectValue [ "version", box ("new") ])) applying

                        Expect.equal
                            (saved.conversationDefaults |> Option.map _.version)
                            (Some "new")
                            "version advances"

                        Expect.isSome saved.panel.Value.notice "save is confirmed"

                        let retrying, retryEffects = apply saved
                        Expect.isNone retrying.panel.Value.notice "another save clears the previous confirmation"

                        let failed, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request(sentId retryEffects)
                                            code = ProblemCode.Refused
                                            text = "conflict"
                                        }
                                ))
                                retrying

                        Expect.isNone
                            (PanelRouter.activeRequest failed failed.panel.Value)
                            "failure clears pending marker"

                        Expect.isFalse (failed.pending.ContainsKey(sentId retryEffects)) "failure finishes the write"
                        Expect.equal failed.notice (Some "conflict") "the write failure stays visible"

                        Expect.equal
                            (failed.conversationDefaults |> Option.map _.version)
                            (Some "new")
                            "saved data survives failure"
                    testCase "composer keeps work area readable as rows disappear"
                    <| fun _ ->
                        let ordinary = TerminalLayout.calculate 30 6
                        let contextual = TerminalLayout.calculate 30 6
                        let shortIdle = TerminalLayout.calculate 12 1
                        let short = TerminalLayout.calculate 12 6
                        let compact = TerminalLayout.calculate 7 6

                        Expect.equal ordinary.composerRows 6 "ordinary editor stops at six rows"
                        Expect.equal ordinary.composerGapRows 1 "ordinary input retains the horizon"
                        Expect.equal short.composerGapRows 1 "12-row layout retains the horizon"
                        Expect.equal compact.composerGapRows 1 "tiny windows retain the horizon"
                        Expect.equal ordinary.supportingRows 1 "ordinary height reserves the stable footer row"
                        Expect.equal contextual.supportingRows 1 "a contextual footer reuses the reserved row"
                        Expect.equal shortIdle.supportingRows 1 "the 12-row idle footer keeps its geometry"
                        Expect.equal short.supportingRows 1 "12-row context keeps the footer row"
                        Expect.isTrue (short.workRows >= 4) "shell mode and notice leave four work rows"
                        Expect.equal compact.supportingRows 1 "compact layout omits routine hints"
                        Expect.isTrue (compact.workRows >= 4) "compact editor leaves four work rows"
                    testCase "omni-palette registry entries have unique names and match via CommandCompletion"
                    <| fun _ ->
                        let choices =
                            CommandRegistry.registry
                            |> List.map (fun entry ->
                                {
                                    name = entry.name
                                    description = entry.purpose
                                    disabledReason = None
                                    action = entry.action
                                })

                        let names = CommandRegistry.registry |> List.map _.name
                        Expect.equal (List.distinct names).Length names.Length "command names are unique"

                        for entry in CommandRegistry.registry do
                            let updated =
                                CommandCompletion.empty |> CommandCompletion.updateQuery entry.name choices

                            Expect.equal
                                (CommandCompletion.selected updated |> Option.map _.name)
                                (Some entry.name)
                                entry.name
                    testCase "legacy slash names resolve to canonical command actions"
                    <| fun _ ->
                        let initial = ClientState.create "/project" "main"

                        for legacy, canonical in
                            [
                                "new", "clear"
                                "sessions", "resume"
                                "settings", "config"
                                "permissions", "tools"
                                "quit", "exit"
                            ] do
                            let typed, _ =
                                ClientTransition.update
                                    0L
                                    (ClientEvent.Act(ClientAction.TypeComposerText("/" + legacy)))
                                    initial

                            let selected = CommandRegistry.slash typed |> Option.bind CommandCompletion.selected

                            Expect.equal (selected |> Option.map _.name) (Some canonical) legacy

                    testCase "stop stays available for idle, running, and waiting sessions"
                    <| fun _ ->
                        for sessionState, runningCalls, blockedCalls in
                            [
                                SessionRunState.Idle, [], []
                                SessionRunState.Running, [ "call-1" ], []
                                SessionRunState.Waiting, [], [ "call-2" ]
                            ] do
                            let state = withSession sessionState runningCalls blockedCalls
                            let session = (state.sessions.detail "session-1").Value

                            Expect.equal
                                (ClientState.runningCalls session state)
                                runningCalls.Length
                                "running task count"

                            Expect.equal
                                (ClientState.blockedCalls session.session state).Length
                                blockedCalls.Length
                                "blocked task count"

                            Expect.isNone
                                (CommandRegistry.reason state ClientAction.StopAgent)
                                $"Stop remains available for {sessionState}"
                ]
        ]
