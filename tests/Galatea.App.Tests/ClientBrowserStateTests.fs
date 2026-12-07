module Galatea.App.ClientBrowserStateTests

open System
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests
open Galatea.App.ClientPresentationFixture
open Galatea.TestSupport

let private json value = TestJson.element value

let private transition event state = ClientTransition.update 0L event state

let private act action state =
    transition (ClientEvent.Act action) state

let private updatePage action (state: ClientSnapshot) =
    act (ClientAction.UpdatePanel(action)) state

let private sentId effects =
    effects
    |> List.pick (function
        | ClientEffect.Send request -> Some(Request.id request)
        | _ -> None)

let rec private findList key (element: Element) =
    if matchesMetric key element.Key then
        match element.Node with
        | ListBox spec -> Some spec
        | _ -> None
    else
        match element.Node with
        | Stack(_, children)
        | Flow children -> children |> List.tryPick (findList key)
        | Layers layers -> layers |> List.tryPick (fun layer -> findList key layer.Content)
        | Padded(_, _, _, _, child)
        | Bordered(_, child)
        | Painted(_, child)
        | Scroll child
        | Placed(_, _, child) -> findList key child
        | _ -> None

let rec private visibleText (element: Element) =
    match element.Node with
    | Label(lines, _) -> lines |> List.collect id |> List.map _.Text |> String.concat " "
    | Button spec -> spec.Label
    | Stack(_, children)
    | Flow children -> children |> List.map visibleText |> String.concat " "
    | Layers layers -> layers |> List.map (fun layer -> visibleText layer.Content) |> String.concat " "
    | Padded(_, _, _, _, child)
    | Bordered(_, child)
    | Painted(_, child)
    | Scroll child
    | Placed(_, _, child) -> visibleText child
    | _ -> ""

/// Types `@` into the composer and answers the local path search with two candidates.
let private referencePicker state =
    let opened, effects = state |> act (ClientAction.InsertComposerText "@")

    let id =
        effects
        |> List.pick (function
            | ClientEffect.SearchPaths(id, _, "", 0) -> Some id
            | _ -> None)

    opened
    |> transition (ClientEvent.PathsFound(id, [ "first.fs"; "second.fs" ]))
    |> fst

let private composerText (state: ClientSnapshot) = (ClientState.composerEditor state).Text

let private referenceList state dispatch =
    let actions =
        {
            dispatch = dispatch
            palette = TerminalTheme.createForBackground None
        }

    TerminalClientView.render
        {
            columns = 68
            lines = 18
            palette = actions.palette
            terminalLink = None
            pulse = 0
            dispatch = actions.dispatch
            nextCompanionDisplay = _.Next
            nextCompanionCharacter = None
            renderAvatar = None
        }
        state
    |> findList "reference:completion"
    |> Option.get

let tests =
    testList
        "client browser state"
        [
            testList
                "unit"
                [
                    testCase "Attention responses cannot replace the covered Sessions result or cursor"
                    <| fun () ->
                        let page names cursor : SessionPage =
                            SessionPage.create
                                (names
                                 |> List.map (fun name ->
                                     {
                                         snapshot =
                                             { SessionSummary.ofDetail (QueryResponseFixtures.snapshot name) with
                                                 title = Some name
                                                 state = SessionRunState.Waiting
                                             }
                                         activity = "Waiting for you"
                                         priority = 0L
                                         last_activity = 0L
                                     }))
                                cursor

                        let receive id data state =
                            transition (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Sessions(data)))) state
                            |> fst

                        for attentionFirst in [ false; true ] do
                            let initial = ClientState.create (absolutePath "/project") "draft"

                            let filtered =
                                initial
                                |> act (ClientAction.OpenPanel PanelKind.Hub)
                                |> fst
                                |> updatePage (PanelAction.SetFieldText(FormField.HubQuery, "original"))
                                |> fst

                            let sessions, effects = act (ClientAction.OpenPanel PanelKind.Hub) filtered
                            let originalId = sessions.panel.Value.scope
                            let request = sentId effects
                            let attention, effects = act ClientAction.OpenAttention sessions
                            let attentionRequest = sentId effects

                            Expect.isTrue
                                attention.pending[request].current
                                "covering the page does not supersede its read"

                            let responses =
                                [
                                    request, page [ "original" ] (Some "original-next")
                                    attentionRequest, page [ "other" ] (Some "attention-next")
                                ]

                            let responses = if attentionFirst then List.rev responses else responses

                            let loaded =
                                (attention, responses)
                                ||> List.fold (fun state (id, data) -> receive id data state)

                            let returned, _ = act ClientAction.ClosePanel loaded

                            Expect.equal
                                (returned.panel |> Option.map _.scope)
                                (Some originalId)
                                "return to original page identity"

                            Expect.equal
                                (ClientState.pageText FormField.HubQuery "" returned)
                                "original"
                                "restore original query"

                            Expect.equal
                                returned.panel.Value.sessionPage
                                (Some(HubPage.create ([ "original" ]) (Some "original-next")))
                                "result and cursor stay with their page"

                            let actions =
                                {
                                    dispatch = ignore
                                    palette = TerminalTheme.createForBackground None
                                }

                            let list =
                                ClientPresentationFixture.renderPanels actions returned 68 18
                                |> findList "hub:list"
                                |> Option.get

                            Expect.isTrue
                                (list.Items |> Seq.exists (fun row -> row.Contains "original"))
                                "render the original Session"

                            Expect.isFalse
                                (list.Items |> Seq.exists (fun row -> row.Contains "attention-session"))
                                "covered browser excludes the attention query"

                    testCase "search results without provenance remain visible without inventing a jump target"
                    <| fun () ->
                        let result =
                            ClientConversations.item
                                "stream:display"
                                ItemKind.Assistant
                                "Found text"
                                "preview"
                                ClientItemSource.Local
                                ItemState.Complete

                        let initial = ClientState.create (absolutePath "/project") "main"

                        let opened = PanelRouter.openPanel (PanelPage.Search(SearchState.init ())) initial

                        let page =
                            {
                                snapshot = Some 1L
                                entries = [ result ]
                                cursor = None
                            }

                        let mutable state =
                            { opened with
                                panelStack =
                                    PanelStack.show (
                                        { opened.panel.Value with
                                            state =
                                                PanelPage.Search
                                                    { SearchState.init () with
                                                        page = Some page
                                                    }
                                        },
                                        opened.coveredPanels
                                    )
                            }

                        let actions =
                            {
                                dispatch = (fun action -> state <- act action state |> fst)
                                palette = TerminalTheme.createForBackground None
                            }

                        let list =
                            ClientPresentationFixture.renderPanels actions state 68 18
                            |> findList (state.panel.Value.ControlKey "results")
                            |> Option.defaultWith (fun () -> failtest "missing results")

                        Expect.equal list.Items.Length 1 "legacy result remains visible"
                        list.OnActivate 0
                        Expect.isSome state.panel "no record is inferred from the display key"
                        Expect.isSome state.notice "missing provenance is explained"
                        Expect.isEmpty state.pending "no read is sent"

                    testCase "reference pointer activation inserts its row while keyboard follows the current selection"
                    <| fun () ->
                        let opened = ClientState.create (absolutePath "/project") "draft" |> referencePicker
                        let queued = ResizeArray<ClientAction>()
                        let list = referenceList opened queued.Add
                        list.OnFocus 1
                        let selected = opened |> act queued[0] |> fst

                        let keyboard = ComposerTray.acceptReference selected |> Option.get

                        let keyboardCompleted = act keyboard selected |> fst

                        Expect.equal
                            (composerText keyboardCompleted)
                            "@second.fs "
                            "keyboard uses the current selection on its page"

                        list.OnActivate 0
                        let pointerCompleted = act queued[1] selected |> fst

                        Expect.equal
                            (composerText pointerCompleted)
                            "@first.fs "
                            "pointer uses the displayed row rather than another selected row"

                    testCase
                        "reference callbacks cannot insert after covering dismissal reopening or a conversation switch"
                    <| fun () ->
                        let opened = ClientState.create (absolutePath "/project") "draft" |> referencePicker
                        let queued = ResizeArray<ClientAction>()
                        let list = referenceList opened queued.Add
                        list.OnActivate 0
                        let pointer = queued[0]
                        let keyboard = ComposerTray.acceptReference opened |> Option.get
                        let closed = opened |> act ClientAction.ClosePanel |> fst

                        let reopened =
                            closed |> act (ClientAction.InsertComposerText " ") |> fst |> referencePicker

                        let other =
                            opened |> act (ClientAction.NewSession "other") |> fst |> referencePicker

                        let covered = opened |> act (ClientAction.OpenPanel PanelKind.Hub) |> fst

                        for current in [ covered; closed; reopened; other ] do
                            queued.Clear()
                            list.OnFocus 1
                            list.OnActivate 1

                            for action in [ pointer; keyboard ] @ List.ofSeq queued do
                                let unchanged, effects = act action current

                                Expect.equal
                                    unchanged
                                    current
                                    "old callbacks preserve the current page and conversation"

                                Expect.isEmpty effects "old callbacks issue no effects"

                    testCase
                        "list shortcuts retain their owner through covering dismissal reopening and queued dispatch"
                    <| fun () ->
                        let mutable state =
                            ClientState.create (absolutePath "/project") "draft"
                            |> act (ClientAction.OpenPanel PanelKind.Hub)
                            |> fst
                            |> updatePage (PanelAction.SetFieldText(FormField.HubQuery, "original"))
                            |> fst
                            |> fun state ->
                                { state with
                                    pending =
                                        state.pending
                                        |> Map.filter (fun _ request ->
                                            request.panelScope <> Some state.panel.Value.scope)
                                }
                            |> PanelRouter.update (fun panel ->
                                ClientPanel.updateSessions
                                    (HubModel.accept
                                        { SessionsQuery.empty with
                                            query = Some "original"
                                        }
                                        (SessionPage.create [] (Some "next"))
                                        SessionIndex.Empty)
                                    panel)

                        let originalId = state.panel.Value.scope
                        let queued = ResizeArray<ClientAction>()

                        let actions =
                            {
                                dispatch = queued.Add
                                palette = TerminalTheme.createForBackground None
                            }

                        let loadMore =
                            PanelView.render
                                actions.dispatch
                                actions.palette
                                None
                                state
                                { state.panel.Value with
                                    notice = Some(PanelNotice.Info "Snapshot copy")
                                }
                                68
                                18
                            |> fun element ->
                                let bounds =
                                    {
                                        X = 0
                                        Y = 0
                                        Width = 68
                                        Height = 18
                                    }

                                let tree =
                                    UiLayout.arrange
                                        state.interaction.terminal.View
                                        state.interaction.terminal.FocusedKey
                                        element
                                        bounds
                                        bounds

                                let node =
                                    UiLayout.tryFind (fun node -> matchesMetric "hub:list" node.Element.Key) tree
                                    |> Option.get

                                match node.Element.Node with
                                | ListBox spec ->
                                    let index = spec.Items |> Seq.findIndex ((=) "More sessions…")
                                    fun () -> spec.OnActivate index
                                | _ -> failtest "Expected the workspace list"

                        loadMore ()
                        let queuedActions = List.ofSeq queued

                        let accepted, effects =
                            ((state, []), queuedActions)
                            ||> List.fold (fun (curr, acc) action ->
                                let next, nextEffects = act action curr
                                next, acc @ nextEffects)

                        Expect.isNonEmpty effects "the active page can query"

                        Expect.isSome
                            (PanelRouter.activeRequest accepted accepted.panel.Value)
                            "query belongs to the active page"

                        state <- state |> act ClientAction.OpenAttention |> fst

                        let reject expected =
                            for action in queuedActions do
                                let actual, effects = act action expected
                                Expect.equal actual expected "stale callbacks leave the entire snapshot unchanged"
                                Expect.isEmpty effects "stale callbacks cannot issue requests"

                        reject state
                        queued.Clear()
                        loadMore ()

                        Expect.equal
                            (List.ofSeq queued)
                            queuedActions
                            "the displayed control dispatches its original page action"

                        reject state

                        state <-
                            state
                            |> act ClientAction.ClosePanel
                            |> fst
                            |> act ClientAction.ClosePanel
                            |> fst

                        reject state
                        state <- state |> act (ClientAction.OpenPanel PanelKind.Hub) |> fst

                        Expect.notEqual
                            (state.panel |> Option.map _.scope)
                            (Some originalId)
                            "reopening gets a new action owner"

                        reject state

                    testCase "a nested browser starts fresh and preserves its covered filter"
                    <| fun () ->
                        let edit query (state: ClientSnapshot) =
                            act
                                (ClientAction.PanelMessage(
                                    state.panel.Value.scope,
                                    PanelMsg.Search(SearchMsg.Edit(TextEditor query))
                                ))
                                state

                        let query (panel: ClientPanel) =
                            match panel.state with
                            | PanelPage.Search local -> local.query.Text
                            | page -> failtestf "Expected Search, got %O" page

                        let original =
                            ClientState.create (absolutePath "/project") "draft"
                            |> act (ClientAction.OpenPanel PanelKind.Search)
                            |> fst
                            |> edit "original"
                            |> fst

                        let originalId = original.panel.Value.scope

                        let reopened =
                            original
                            |> act (ClientAction.OpenPanel PanelKind.Close)
                            |> fst
                            |> act (ClientAction.OpenPanel PanelKind.Search)
                            |> fst

                        Expect.notEqual
                            reopened.panel.Value.scope
                            original.panel.Value.scope
                            "nested browsers own distinct views"

                        Expect.equal (query reopened.panel.Value) "" "the nested browser starts with an empty filter"

                        let edited, _ = edit "nested" reopened

                        Expect.equal
                            (query (fst edited.coveredPanels[1]))
                            "original"
                            "the covered editor keeps its own text"

                        let returned =
                            edited
                            |> act ClientAction.ClosePanel
                            |> fst
                            |> act ClientAction.ClosePanel
                            |> fst

                        Expect.equal
                            (returned.panel |> Option.map _.scope)
                            (Some originalId)
                            "Back restores the original browser instance"

                        Expect.equal (query returned.panel.Value) "original" "Back restores the original query"

                    testCaseTask "returning to a covered panel retains its wheel position in the next frame"
                    <| fun () ->
                        task {
                            let terminal = TestPresentation(24, 6)

                            let mutable state =
                                ClientState.create (absolutePath "/project") "draft"
                                |> act (ClientAction.OpenPanel PanelKind.Settings)
                                |> fst

                            let scope = state.panel.Value.keyScope
                            let scrollKey = scope.key "scroll"
                            let backKey = scope.key "cancel"
                            let dispatch action () = state <- act action state |> fst

                            let view () =
                                if state.panel.Value.name = PanelKind.Settings then
                                    Ui.vertical
                                        [
                                            Ui.button "Back" ignore |> Ui.key backKey
                                            for row in 1..6 do
                                                Ui.text (sprintf "row %d" row)
                                            Ui.button "Bottom" ignore |> Ui.key (scope.key "bottom")
                                        ]
                                    |> Ui.scroll
                                    |> Ui.key scrollKey
                                    |> Ui.fixedHeight 4
                                    |> Ui.region FocusRegion.Panel.key
                                    |> Ui.bind (fun bindings ->
                                        bindings.Bind("x", dispatch (ClientAction.OpenPanel PanelKind.Close)))
                                else
                                    Ui.button "Cover" (dispatch ClientAction.ClosePanel)
                                    |> Ui.key (state.panel.Value.ControlKey "cover")
                                    |> Ui.region FocusRegion.Panel.key

                            let app =
                                UiApp(
                                    terminal.Device,
                                    (fun () -> UiFrame.Plain(view ())),
                                    interaction = (fun () -> state.interaction.terminal),
                                    onInteractionChange =
                                        (fun terminal -> state <- ClientTransition.commitTerminal terminal state),
                                    frameCommitted = terminal.CommitFrame
                                )

                            terminal.Attach app
                            app.Focus backKey
                            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = app.RunAsync lifetime.Token

                            let waitFor text =
                                terminal.WaitForFrame(
                                    $"visible text {text}",
                                    (fun frame -> if frame.ScreenContains text then Some frame else None),
                                    lifetime.Token,
                                    timeout = TimeSpan.FromSeconds 2.
                                )

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitFor "[Back]"
                                            terminal.Push "\u001b[<65;2;2M\u001b[<65;2;2M"
                                            let! scrolled = waitFor "[Bottom]"

                                            Expect.isFalse
                                                (scrolled.ScreenContains "[Back]")
                                                "the wheel scrolls away from focus"

                                            terminal.Push "x"
                                            let! _ = waitFor "[Cover]"
                                            terminal.Push "\r"
                                            let! returned = waitFor "[Bottom]"

                                            Expect.equal
                                                (returned.FocusedNode |> Option.map _.MetricName)
                                                (Some backKey)
                                                "the covered focus also returns"

                                            Expect.isFalse
                                                (returned.ScreenContains "[Back]")
                                                "the return frame keeps manual scroll"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                        })
                        }

                    testCase "menu values retain explicit tones when labels and values contain status-like text"
                    <| fun () ->
                        let state = ClientState.create (absolutePath "/project") "draft"

                        let opened =
                            PanelRouter.openPanel ((PanelRouter.tryCreate PanelKind.Settings "" |> Option.get)) state

                        let frame =
                            {
                                state = opened
                                panel = opened.panel.Value
                                request = None
                                terminalLink = None
                                width = 76
                                height = 24


                                palette = TerminalTheme.createForBackground None
                                dispatch = ignore
                            }

                        let label = "Workspace   directory"

                        let items =
                            [
                                "path", (label, PanelWidgets.emphasized "blocked"), ignore
                                "missing", ("Provider", PanelWidgets.subdued "custom fallback"), ignore
                            ]

                        let list =
                            items
                            |> List.map PanelListRow.Item
                            |> PanelWidgets.renderGroupedMenuList
                                frame
                                PanelList.SettingsFields
                                None
                                ignore
                                frame.height
                                id
                            |> findList (PanelList.SettingsFields.terminalKey)
                            |> Option.defaultWith (fun () -> failtest "missing settings list")

                        let firstSplit, firstTone = list.ValueColumns[0].Value

                        Expect.equal firstSplit (label.Length + 2) "the value follows the full label and two spaces"

                        Expect.equal
                            (list.ValueColumns[1] |> Option.map fst)
                            (Some firstSplit)
                            "shorter labels share the same compact value column"

                        Expect.equal
                            (list.Items[0].Substring firstSplit)
                            "blocked"
                            "the displayed value starts at its own column"

                        Expect.equal firstTone ListValueTone.Accent "value text cannot set its tone"

                        Expect.equal
                            (list.ValueColumns[1] |> Option.map snd)
                            (Some ListValueTone.Muted)
                            "the supplied muted tone is kept"

                    testCase "covered Settings reject queued edits and accept them after return"
                    <| fun () ->
                        let settings =
                            ClientState.create (absolutePath "/project") "draft"
                            |> act (ClientAction.OpenPanel PanelKind.Settings)
                            |> fst

                        let edit =
                            ClientAction.PanelGesture(
                                settings.panel.Value.scope,
                                [
                                    ClientAction.UpdatePanel(
                                        PanelAction.SetFieldText((FormField.Session SettingField.Model), "candidate")
                                    )
                                ]
                            )

                        let accepted = settings |> act edit |> fst

                        Expect.equal
                            (ClientState.pageText (FormField.Session SettingField.Model) "" accepted)
                            "candidate"
                            "active Settings accept edits"

                        let covered = settings |> act (ClientAction.OpenPanel PanelKind.Close) |> fst
                        let unchanged, effects = act edit covered
                        Expect.equal unchanged covered "covered Settings cannot change the shared configuration draft"
                        Expect.isEmpty effects "the rejected edit has no effects"
                        let returned = covered |> act ClientAction.ClosePanel |> fst |> act edit |> fst

                        Expect.equal
                            (ClientState.pageText (FormField.Session SettingField.Model) "" returned)
                            "candidate"
                            "return restores the Settings action owner"

                    testCase "page action sequence can close before copying but cannot run after dismissal"
                    <| fun () ->
                        let opened =
                            ClientState.create (absolutePath "/project") "draft"
                            |> act (ClientAction.OpenPanel PanelKind.Item)
                            |> fst

                        let action =
                            ClientAction.PanelGesture(
                                opened.panel.Value.scope,
                                [ ClientAction.ClosePanel; ClientAction.Copy "chosen" ]
                            )

                        let closed, effects = act action opened
                        Expect.isNone closed.panel "the sequence closes its originating page"

                        Expect.contains
                            effects
                            (ClientEffect.Copy("draft", "chosen"))
                            "copy still runs after that page closes"

                        let unchanged, staleEffects = act action closed
                        Expect.equal unchanged closed "the dismissed page cannot start another sequence"
                        Expect.isEmpty staleEffects "stale copy is refused"

                    testCase "opening the visible Question refreshes its data without another return frame"
                    <| fun () ->
                        let question id =
                            {
                                id = id
                                text = id
                                kind = QuestionKind.Prompt
                                options = [ "Yes"; "No" ]
                            }

                        let session =
                            { QueryResponseFixtures.snapshot "session" with
                                selector = "draft"
                                question = Some(question "first")
                            }

                        let initial = ClientState.create (absolutePath "/project") "draft"

                        let initial =
                            { initial with
                                sessions = QueryResponseFixtures.cached [ session.session, session ]
                                conversations =
                                    initial.conversations.Add(
                                        "draft",
                                        ((initial.conversations["draft"]) |> ConversationState.bind (session.session))
                                    )
                            }

                        let browser = initial |> act (ClientAction.OpenPanel PanelKind.Hub) |> fst
                        let opened = browser |> act (ClientAction.OpenPanel PanelKind.Question) |> fst

                        let row = session.session + ":first:1"

                        let selected =
                            opened
                            |> act (
                                ClientAction.PanelMessage(opened.panel.Value.scope, PanelMsg.SelectQuestionOption row)
                            )
                            |> fst

                        let reopened = selected |> act (ClientAction.OpenPanel PanelKind.Question) |> fst

                        Expect.equal
                            reopened.panel.Value.state
                            (PanelPage.Question(QuestionModel.Private(Some(question "first"), Some row)))
                            "refresh retains the same question's option"

                        let changed =
                            { reopened with
                                sessions =
                                    opened.sessions.observe
                                        DetailSource.Read
                                        ({ session with
                                            question = Some(question "next")
                                        })
                            }

                        let refreshed = changed |> act (ClientAction.OpenPanel PanelKind.Question) |> fst

                        Expect.equal
                            refreshed.panel.Value.scope
                            opened.panel.Value.scope
                            "refresh retains the page identity"

                        Expect.equal refreshed.coveredPanels opened.coveredPanels "refresh adds no return frame"

                        Expect.equal
                            refreshed.panel.Value.state
                            (PanelPage.Question(QuestionModel.Private(Some(question "next"), None)))
                            "refresh shows the current question"

                        let returned = refreshed |> act ClientAction.ClosePanel |> fst

                        Expect.equal
                            returned.panel.Value.scope
                            browser.panel.Value.scope
                            "one close returns to the preceding browser"

                        let reopened = returned |> act (ClientAction.OpenPanel PanelKind.Question) |> fst

                        Expect.notEqual
                            reopened.panel.Value.scope
                            opened.panel.Value.scope
                            "opening after dismissal allocates a new identity"

                    testCase "page edits cannot escape a covered dismissed or reopened page"
                    <| fun () ->
                        let original =
                            ClientState.create (absolutePath "/project") "draft"
                            |> act (ClientAction.OpenPanel PanelKind.Hub)
                            |> fst

                        let original =
                            original
                            |> updatePage (PanelAction.SetFieldText(FormField.HubQuery, "keep"))
                            |> fst

                        let originalId = original.panel.Value.scope
                        let attention = original |> act ClientAction.OpenAttention |> fst
                        let attentionId = attention.panel.Value.scope

                        let stale id state =
                            state
                            |> act (
                                ClientAction.PanelGesture(
                                    id,
                                    [
                                        ClientAction.UpdatePanel(PanelAction.SetFieldText(FormField.HubQuery, "stale"))
                                    ]
                                )
                            )
                            |> fst

                        let covered = stale originalId attention

                        Expect.equal
                            (ClientEditors.pageText (fst covered.coveredPanels.Head) FormField.HubQuery "")
                            "keep"
                            "covered filter is unchanged"

                        Expect.equal
                            (ClientState.pageText FormField.HubQuery "" covered)
                            ""
                            "attention has independent fields"

                        let returned = covered |> act ClientAction.ClosePanel |> fst |> stale attentionId

                        Expect.equal
                            (ClientState.pageText FormField.HubQuery "" returned)
                            "keep"
                            "dismissed callback cannot modify the returning page"

                        let reopened =
                            returned
                            |> act ClientAction.ClosePanel
                            |> fst
                            |> act (ClientAction.OpenPanel PanelKind.Hub)
                            |> fst
                            |> stale originalId

                        Expect.notEqual
                            (reopened.panel |> Option.map _.scope)
                            (Some originalId)
                            "reopening allocates a new event owner"

                        Expect.equal
                            (ClientState.pageText FormField.HubQuery "" reopened)
                            ""
                            "a fresh browser never accepts a dismissed control's edit"

                    testCase "attention opened inside Sessions returns to its prior results and filters"
                    <| fun _ ->
                        let original =
                            ClientState.create (absolutePath "/project") "draft"
                            |> act (ClientAction.OpenPanel PanelKind.Hub)
                            |> fst

                        let original =
                            original
                            |> updatePage (PanelAction.SetFieldText(FormField.HubQuery, "original"))
                            |> fst

                        let previousModel =
                            { original.panel.Value.sessions.Value with
                                focusedRow = Some(HubRowId.Session "session-a")
                            }

                        let original =
                            { original with
                                panelStack =
                                    PanelStack.show (
                                        { original.panel.Value with
                                            state = PanelPage.Hub previousModel
                                        },
                                        original.coveredPanels
                                    )
                                interaction =
                                    { original.interaction with
                                        terminal =
                                            { original.interaction.terminal with
                                                View =
                                                    original.interaction.terminal.View.WithScroll(
                                                        original.panel.Value.listViewKey PanelList.Hub,
                                                        7
                                                    )
                                            }
                                    }
                            }

                        let attention = original |> act ClientAction.OpenAttention |> fst
                        Expect.isTrue attention.panel.Value.sessions.Value.attentionOnly "attention filter active"

                        let attention =
                            { attention with
                                interaction =
                                    { attention.interaction with
                                        terminal =
                                            { attention.interaction.terminal with
                                                View =
                                                    attention.interaction.terminal.View.WithScroll(
                                                        attention.panel.Value.listViewKey PanelList.Hub,
                                                        2
                                                    )
                                            }
                                    }
                            }

                        let restored = attention |> act ClientAction.ClosePanel |> fst

                        Expect.equal
                            (restored.panel |> Option.map _.name)
                            (Some PanelKind.Hub)
                            "original browser remains open"

                        Expect.equal
                            (ClientState.pageText FormField.HubQuery "" restored)
                            "original"
                            "original query returns"

                        Expect.isFalse restored.panel.Value.sessions.Value.attentionOnly "original filter returns"

                        Expect.equal
                            restored.panel.Value.sessions.Value.focusedRow
                            (Some(HubRowId.Session "session-a"))
                            "selected Session returns"

                        Expect.equal
                            restored.interaction.terminal.View.Scrolls[restored.panel.Value.listViewKey PanelList.Hub]
                            7
                            "browser scroll returns"

                    testCase "nested source pages return one level at a time across Settings"
                    <| fun _ ->
                        let initial = ClientState.create (absolutePath "/project") "draft"
                        let status = initial |> act (ClientAction.OpenPanel PanelKind.Status) |> fst
                        let tools = status |> act (ClientAction.OpenPanel PanelKind.Tools) |> fst
                        let call = tools |> ClientActions.actOpenCall (CallRef.Call "call-id") |> fst
                        let settings = call |> act (ClientAction.OpenPanel PanelKind.Settings) |> fst
                        let backCall = settings |> act ClientAction.ClosePanel |> fst

                        Expect.equal
                            (backCall.panel |> Option.map _.name)
                            (Some PanelKind.Call)
                            "settings returns to source"

                        let backTools = backCall |> act ClientAction.ClosePanel |> fst

                        Expect.equal
                            (backTools.panel |> Option.map _.name)
                            (Some PanelKind.Tools)
                            "Call returns to Tools"

                        let backStatus = backTools |> act ClientAction.ClosePanel |> fst

                        Expect.equal
                            (backStatus.panel |> Option.map _.name)
                            (Some PanelKind.Status)
                            "Tools returns to Status"

                        let composer = backStatus |> act ClientAction.ClosePanel |> fst
                        Expect.isNone composer.panel "final Back reaches conversation"
                    testCase "search navigation retains a source bookmark and the preceding page"
                    <| fun _ ->
                        let initial = ClientState.create (absolutePath "/project") "draft"

                        let search =
                            initial
                            |> act (ClientAction.OpenPanel PanelKind.Status)
                            |> fst
                            |> act (ClientAction.OpenPanel PanelKind.Search)
                            |> fst

                        let evidence =
                            search
                            |> act (
                                ClientAction.RevealSearchResult(HistoryTarget.recordOnly (RecordId.create "record"))
                            )
                            |> fst

                        Expect.isNone evidence.panel "evidence reads conversation"
                        Expect.equal (fst evidence.coveredPanels.Head).name PanelKind.Search "source can be restored"
                        let restored = evidence |> act ClientAction.ReturnToSearch |> fst
                        let parent = restored |> act ClientAction.ClosePanel |> fst

                        Expect.equal
                            (parent.panel |> Option.map _.name)
                            (Some PanelKind.Status)
                            "original navigation stack remains intact"
                    testCase "Resume searches by the entered text and rejects an earlier search cursor"
                    <| fun () ->
                        let initial = ClientState.create (absolutePath "/project") "draft"
                        let opened, _ = act (ClientAction.OpenPanel PanelKind.Hub) initial

                        let loaded, _ =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        (PanelRouter.activeRequest opened opened.panel.Value).Value,
                                        HostReply.Sessions((SessionPage.create [] (Some "30")))
                                    )
                                ))
                                opened

                        let typed, _ =
                            updatePage (PanelAction.SetFieldText(FormField.HubQuery, "  project/sub  ")) loaded

                        let _, staleEffects = act (ClientAction.SearchSessions(Some "30")) typed
                        Expect.isEmpty staleEffects "an earlier search cursor cannot page the new query"

                        let _, effects = act (ClientAction.SearchSessions None) typed

                        match effects with
                        | [ ClientEffect.Send(Request.Sessions(_, query))
                            ClientEffect.Send(Request.Group(_, GroupRequest.List(Some "project/sub", None))) ] ->
                            Expect.equal query.query (Some "project/sub") "the host receives the trimmed directory text"
                            Expect.isNone query.cursor "the search starts at the first page"
                            Expect.isNone query.directory "the host uses text search for directories"
                        | _ -> failtestf "Expected a Sessions query, got %O" effects

                    testCase "opening Sessions omits inactive filters and starts fresh after dismissal"
                    <| fun _ ->
                        let initial = ClientState.create (absolutePath "/project") "draft"

                        let payload effects =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Sessions(_, body)) -> Some body
                                | _ -> None)

                        let opened, effects = act (ClientAction.OpenPanel PanelKind.Hub) initial
                        let first = payload effects
                        Expect.isNone (first.state) "all states means no state filter"
                        Expect.isNone (first.directory) "all directories means no exact path filter"

                        let filtered =
                            opened
                            |> updatePage (PanelAction.SetFieldText(FormField.HubQuery, "hello"))
                            |> fst
                            |> act ClientAction.ClosePanel
                            |> fst

                        let _, effects = act (ClientAction.OpenPanel PanelKind.Hub) filtered
                        let reopened = payload effects
                        Expect.isNone reopened.query "clears the dismissed query"
                        Expect.isNone reopened.directory "clears the dismissed directory"
                        Expect.isNone reopened.state "clears the dismissed state filter"
                ]
        ]
