module Galatea.App.ClientBrowserStateTests

open System.Text.Json
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private json value = HostJson.serializeToElement value

let private transition event state =
    ClientTransition.update 100 40 event state

let private act action state =
    transition (ClientEvent.Act action) state

let private updatePage action (state: ClientSnapshot) =
    act (ClientAction.UpdatePanel(PanelOwner.Page(state.activePanel.Value), action)) state

let private sentId effects =
    effects
    |> List.pick (function
        | ClientEffect.Send request -> Some(Request.id request)
        | _ -> None)

let private workspacePayload effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(WorkspaceRequest(_, payload)) -> Some payload
        | _ -> None)

let private reply id data state =
    transition
        (ClientEvent.Received(
            WorkspaceResponseFixtures.forRequest id (state.pending.TryFind id |> Option.map _.request) data
        ))
        state
    |> fst

let rec private findList key (element: Element) =
    if element.Key = key then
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

let rec private findButton label (element: Element) =
    match element.Node with
    | Button spec when spec.Label = label -> Some spec.Activate
    | Stack(_, children)
    | Flow children -> children |> List.tryPick (findButton label)
    | Layers layers -> layers |> List.tryPick (fun layer -> findButton label layer.Content)
    | Padded(_, _, _, _, child)
    | Bordered(_, child)
    | Painted(_, child)
    | Scroll child
    | Placed(_, _, child) -> findButton label child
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

let private referencePicker state =
    let opened = state |> act (ClientAction.OpenPanel PanelKind.Reference) |> fst

    let page =
        { hits =
            [ "first.fs"; "second.fs" ]
            |> List.map (fun path ->
                { path = path
                  kind = SearchHitKind.File
                  line = None
                  column = None
                  preview = None
                  preview_truncated = false })
          continuation = None
          skipped_excluded = 0L
          skipped_links = 0L
          skipped_binary = 0L
          skipped_oversized = 0L }

    ClientPanels.update
        opened.activePanel.Value
        (fun panel ->
            let loaded =
                panel
                |> ClientPanel.withData (Some(ClientPanelData.Workspace(WorkspaceReply.Search page)))
                |> ClientPanel.withSearchSource (Some("", "."))

            { loaded with request = None })
        opened

let private referenceList state dispatch =
    let actions =
        { target = state.selected
          current = (fun () -> state)
          dispatch = dispatch
          palette = (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
          openLink = ignore
          reconnect = ignore
          revealResult = ignore }

    TerminalPanels(actions).Render(state)
    |> findList "reference:completion"
    |> Option.get

let tests =
    testList
        "client browser state"
        [ testList
              "unit"
              [ testCase "Attention responses cannot replace the covered Sessions result or cursor"
                <| fun () ->
                    let page names cursor : SessionPage =
                        { entries =
                            names
                            |> List.map (fun name ->
                                { snapshot =
                                    { QueryResponseFixtures.snapshot name with
                                        title = Some name
                                        state = SessionRunState.Paused }
                                  activity = "Paused"
                                  priority = 0L
                                  last_activity = 0L })
                          cursor = cursor }

                    let receive id data state =
                        transition (ClientEvent.Received(Notification.Sessions(id, data))) state |> fst

                    for attentionFirst in [ false; true ] do
                        let initial = ClientState.create (absolutePath "/project") "draft"

                        let filtered =
                            initial
                            |> act (ClientAction.OpenPanel PanelKind.Sessions)
                            |> fst
                            |> updatePage (PanelAction.SetFieldText(PanelField.SessionQuery, "original"))
                            |> fst

                        let sessions, effects = act (ClientAction.OpenPanel PanelKind.Sessions) filtered
                        let originalId = sessions.activePanel.Value
                        let request = sentId effects
                        let attention, effects = act ClientAction.OpenAttention sessions
                        let attentionRequest = sentId effects
                        Expect.isTrue attention.pending[request].current "covering the page does not supersede its read"

                        let responses =
                            [ request, page [ "original" ] (Some "original-next")
                              attentionRequest, page [ "other" ] (Some "attention-next") ]

                        let responses = if attentionFirst then List.rev responses else responses

                        let loaded =
                            (attention, responses)
                            ||> List.fold (fun state (id, data) -> receive id data state)

                        let returned, _ = act ClientAction.ClosePanel loaded
                        Expect.equal returned.activePanel (Some originalId) "return to original page identity"

                        Expect.equal
                            (ClientState.pageText PanelField.SessionQuery "" returned)
                            "original"
                            "restore original query"

                        Expect.equal
                            returned.panel.Value.sessionPage
                            (Some(page [ "original" ] (Some "original-next")))
                            "result and cursor stay with their page"

                        let actions =
                            { target = returned.selected
                              current = (fun () -> returned)
                              dispatch = ignore
                              palette =
                                (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                              openLink = ignore
                              reconnect = ignore
                              revealResult = ignore }

                        let list =
                            TerminalPanels(actions).Render(returned)
                            |> findList "sessions:list"
                            |> Option.get

                        Expect.equal list.Items.Length 1 "render only original results"
                        Expect.stringContains (string list.Items[0]) "original" "render the original Session"

                testCase "Files and a covered reference picker own independent directory pagination"
                <| fun () ->
                    let directory cursor names =
                        WorkspaceReply.List
                            { path = absolutePath "/project"
                              cursor = cursor
                              repository = None
                              items =
                                names
                                |> List.map (fun name ->
                                    { name = name
                                      path = absolutePath ("/project/" + name)
                                      directory = false
                                      link = false
                                      git = None }) }

                    let receive id data state =
                        transition (ClientEvent.Received(Notification.Workspace(id, data))) state |> fst

                    let query cursor state =
                        act (ClientState.workspace (WorkspaceAction.List(".", cursor, 128, false)) state) state

                    for pickerFirst in [ false; true ] do
                        let opened, effects =
                            act
                                (ClientAction.OpenPanel PanelKind.Files)
                                (ClientState.create (absolutePath "/project") "draft")

                        let files = opened.activePanel.Value

                        let first =
                            receive (sentId effects) (directory (Some "files-next") [ "a.fs" ]) opened

                        let loading, effects = query (Some "files-next") first
                        let continuation = sentId effects
                        let picker, _ = act (ClientAction.OpenPanel PanelKind.Reference) loading
                        let pickerId = picker.activePanel.Value
                        let picker, effects = query None picker

                        let responses =
                            [ continuation, directory None [ "b.fs" ]
                              sentId effects, directory (Some "picker-next") [ "picker.fs" ] ]

                        let responses = if pickerFirst then List.rev responses else responses

                        let loaded =
                            (picker, responses)
                            ||> List.fold (fun state (id, data) -> receive id data state)

                        Expect.equal
                            (loaded.panels[files].tree.pages[(absolutePath "/project")].items
                             |> List.map _.name)
                            [ "a.fs"; "b.fs" ]
                            "covered Files continuation uses its own first page"

                        Expect.equal
                            loaded.panels[pickerId].tree.pages[(absolutePath "/project")].cursor
                            (Some "picker-next")
                            "picker owns its cursor"

                        let returned, _ = act ClientAction.ClosePanel loaded
                        Expect.equal returned.activePanel (Some files) "return to Files"

                        Expect.equal
                            returned.panel.Value.tree.pages[(absolutePath "/project")].items.Length
                            2
                            "keep both Files pages"

                        let closed, _ = act ClientAction.ClosePanel returned
                        Expect.isFalse (closed.panels.ContainsKey files) "closed page identity is released"
                        let reopened, _ = act (ClientAction.OpenPanel PanelKind.Files) closed
                        Expect.notEqual reopened.activePanel (Some files) "reopening uses a new identity"

                        Expect.equal
                            reopened.panel.Value.tree.pages
                            returned.panel.Value.tree.pages
                            "move the saved tree into the reopened page"

                        Expect.isFalse
                            ((ClientState.panelState reopened).browserCache.browsers.ContainsKey PanelKind.Files)
                            "open page has no second cached copy"

                testCase "search results without provenance remain visible without inventing a jump target"
                <| fun () ->
                    use wire =
                        JsonDocument.Parse
                            """{"id":"stream:display","session":"s","sequence":0,"recorded_at_ms":0,"kind":"assistant","label":"Found text","text":"preview","parts":[],"part_count":0,"availability":"exact"}"""

                    let result = (HistoryItem.decode wire.RootElement |> Result.defaultWith failwith)
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let opened = ClientPanels.openPanel PanelKind.Search None initial

                    let page =
                        { snapshot = Some 1L
                          entries = [ result ]
                          cursor = None }

                    let mutable state =
                        { opened with
                            panels =
                                opened.panels.Add(
                                    opened.activePanel.Value,
                                    ClientPanel.withData (Some(ClientPanelData.History page)) opened.panel.Value
                                ) }

                    let mutable revealed = None

                    let actions =
                        { target = "main"
                          current = (fun () -> state)
                          dispatch = (fun action -> state <- act action state |> fst)
                          palette =
                            (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                          openLink = ignore
                          reconnect = ignore
                          revealResult = (fun target -> revealed <- Some target) }

                    let list =
                        TerminalPanels(actions).Render(state)
                        |> findList "search:list"
                        |> Option.defaultWith (fun () -> failtest "missing results")

                    Expect.equal list.Items.Length 1 "legacy result remains visible"
                    list.OnActivate 0
                    Expect.isNone revealed "no record is inferred from the display key"
                    Expect.isSome state.notice "missing provenance is explained"
                    Expect.isEmpty state.pending "no read is sent"

                testCase "reference pointer activation captures its row while keyboard follows the current selection"
                <| fun () ->
                    let opened = ClientState.create (absolutePath "/project") "draft" |> referencePicker
                    let queued = ResizeArray<ClientAction>()
                    let list = referenceList opened queued.Add
                    list.OnFocus 1
                    let selected = opened |> act queued[0] |> fst

                    let keyboard =
                        ClientComposer.acceptReference opened.activePanel.Value selected |> Option.get

                    let _, keyboardEffects = act keyboard selected

                    Expect.equal
                        (ClientJson.text "path" (workspacePayload keyboardEffects))
                        "second.fs"
                        "keyboard uses the current selection on its page"

                    list.OnActivate 0
                    let _, pointerEffects = act queued[1] selected

                    Expect.equal
                        (ClientJson.text "path" (workspacePayload pointerEffects))
                        "first.fs"
                        "pointer uses the displayed row rather than another selected row"

                testCase
                    "reference callbacks cannot capture after covering dismissal reopening or a conversation switch"
                <| fun () ->
                    let opened = ClientState.create (absolutePath "/project") "draft" |> referencePicker
                    let page = opened.activePanel.Value
                    let queued = ResizeArray<ClientAction>()
                    let list = referenceList opened queued.Add
                    list.OnActivate 0
                    let pointer = queued[0]
                    let keyboard = ClientComposer.acceptReference page opened |> Option.get
                    let closed = opened |> act ClientAction.ClosePanel |> fst
                    let reopened = closed |> referencePicker

                    let other =
                        opened |> act (ClientAction.NewSession "other") |> fst |> referencePicker

                    let covered = opened |> act (ClientAction.OpenPanel PanelKind.Sessions) |> fst

                    for current in [ covered; closed; reopened; other ] do
                        Expect.isNone
                            (ClientComposer.acceptReference page current)
                            "an old key binding cannot resolve another page's selection"

                        queued.Clear()
                        list.OnFocus 1
                        list.OnActivate 1

                        for action in [ pointer; keyboard ] @ List.ofSeq queued do
                            let unchanged, effects = act action current
                            Expect.equal unchanged current "old callbacks preserve the current page and conversation"
                            Expect.isEmpty effects "old callbacks cannot issue a file capture"

                testCase "page buttons retain their owner through covering dismissal reopening and queued dispatch"
                <| fun () ->
                    let mutable state =
                        ClientState.create (absolutePath "/project") "draft"
                        |> act (ClientAction.OpenPanel PanelKind.Sessions)
                        |> fst
                        |> updatePage (PanelAction.SetFieldText(PanelField.SessionQuery, "original"))
                        |> fst

                    let originalId = state.activePanel.Value
                    let queued = ResizeArray<ClientAction>()

                    let actions =
                        { target = state.selected
                          current = (fun () -> state)
                          dispatch = queued.Add
                          palette =
                            (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                          openLink = ignore
                          reconnect = ignore
                          revealResult = ignore }

                    let toggleAttention =
                        TerminalPanels(actions)
                            .Render(
                                state,
                                pageId = originalId,
                                panel =
                                    { state.panel.Value with
                                        notice = Some "Snapshot copy" }
                            )
                        |> findButton "Attention only: off"
                        |> Option.get

                    toggleAttention ()
                    let queuedActions = List.ofSeq queued

                    let accepted, effects =
                        ((state, []), queuedActions)
                        ||> List.fold (fun (curr, acc) action ->
                            let next, nextEffects = act action curr
                            next, acc @ nextEffects)

                    Expect.isNonEmpty effects "the active page can query"
                    Expect.isSome accepted.panel.Value.request "query belongs to the active page"

                    state <- state |> act ClientAction.OpenAttention |> fst

                    let reject expected =
                        for action in queuedActions do
                            let actual, effects = act action expected
                            Expect.equal actual expected "stale callbacks leave the entire snapshot unchanged"
                            Expect.isEmpty effects "stale callbacks cannot issue requests"

                    reject state
                    queued.Clear()
                    toggleAttention ()
                    Expect.isEmpty queued "covered button callbacks cannot invoke host actions"

                    state <-
                        state
                        |> act ClientAction.ClosePanel
                        |> fst
                        |> act ClientAction.ClosePanel
                        |> fst

                    reject state
                    state <- state |> act (ClientAction.OpenPanel PanelKind.Sessions) |> fst
                    Expect.notEqual state.activePanel (Some originalId) "reopening gets a new action owner"
                    reject state

                testCase "covered Settings reject queued edits and accept them after return"
                <| fun () ->
                    let settings =
                        ClientState.create (absolutePath "/project") "draft"
                        |> act (ClientAction.OpenPanel PanelKind.Settings)
                        |> fst

                    let edit =
                        ClientAction.FromPage(
                            settings.activePanel.Value,
                            [ ClientAction.UpdatePanel(
                                  PanelOwner.Conversation(settings.selected),
                                  PanelAction.SetFieldText(PanelField.Model, "candidate")
                              ) ]
                        )

                    let accepted = settings |> act edit |> fst

                    Expect.equal
                        (ClientState.panelEditor (PanelField.Model) "" accepted).Text
                        "candidate"
                        "active Settings accept edits"

                    let covered = settings |> act (ClientAction.OpenPanel PanelKind.Model) |> fst
                    let unchanged, effects = act edit covered
                    Expect.equal unchanged covered "covered Settings cannot change the shared configuration draft"
                    Expect.isEmpty effects "the rejected edit has no effects"
                    let returned = covered |> act ClientAction.ClosePanel |> fst |> act edit |> fst

                    Expect.equal
                        (ClientState.panelEditor (PanelField.Model) "" returned).Text
                        "candidate"
                        "return restores the Settings action owner"

                testCase "page action sequence can close before copying but cannot run after dismissal"
                <| fun () ->
                    let opened =
                        ClientState.create (absolutePath "/project") "draft"
                        |> act (ClientAction.OpenPanel PanelKind.Item)
                        |> fst

                    let action =
                        ClientAction.FromPage(
                            opened.activePanel.Value,
                            [ ClientAction.ClosePanel; ClientAction.Copy "chosen" ]
                        )

                    let closed, effects = act action opened
                    Expect.isNone closed.activePanel "the sequence closes its originating page"
                    Expect.contains effects (ClientEffect.Copy "chosen") "copy still runs after that page closes"
                    let unchanged, staleEffects = act action closed
                    Expect.equal unchanged closed "the dismissed page cannot start another sequence"
                    Expect.isEmpty staleEffects "stale copy is refused"

                testCase "opening the visible Question refreshes its data without another return frame"
                <| fun () ->
                    let question id =
                        { id = id
                          text = id
                          options = [ "Yes"; "No" ] }

                    let session =
                        { QueryResponseFixtures.snapshot "session" with
                            selector = "draft"
                            question = Some(question "first") }

                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let initial =
                        { initial with
                            sessions = Map.ofList [ session.session, session ]
                            conversations =
                                initial.conversations.Add(
                                    "draft",
                                    { initial.conversations["draft"] with
                                        session = Some session.session }
                                ) }

                    let browser = initial |> act (ClientAction.OpenPanel PanelKind.Sessions) |> fst
                    let opened = browser |> act (ClientAction.OpenPanel PanelKind.Question) |> fst

                    let changed =
                        { opened with
                            sessions =
                                opened.sessions.Add(
                                    session.session,
                                    { session with
                                        question = Some(question "next") }
                                ) }

                    let refreshed = changed |> act (ClientAction.OpenPanel PanelKind.Question) |> fst
                    Expect.equal refreshed.activePanel opened.activePanel "refresh retains the page identity"

                    Expect.equal
                        refreshed.interaction.navigation
                        opened.interaction.navigation
                        "refresh adds no return frame"

                    Expect.equal
                        refreshed.panel.Value.data
                        (Some(ClientPanelData.Question(question "next")))
                        "refresh shows the current question"

                    let returned = refreshed |> act ClientAction.ClosePanel |> fst
                    Expect.equal returned.activePanel browser.activePanel "one close returns to the preceding browser"
                    let reopened = returned |> act (ClientAction.OpenPanel PanelKind.Question) |> fst

                    Expect.notEqual
                        reopened.activePanel
                        opened.activePanel
                        "opening after dismissal allocates a new identity"

                testCase "page edits cannot escape a covered dismissed or reopened page"
                <| fun () ->
                    let original =
                        ClientState.create (absolutePath "/project") "draft"
                        |> act (ClientAction.OpenPanel PanelKind.Sessions)
                        |> fst

                    let original =
                        original
                        |> updatePage (PanelAction.SetFieldText(PanelField.SessionQuery, "keep"))
                        |> fst

                    let originalId = original.activePanel.Value
                    let attention = original |> act ClientAction.OpenAttention |> fst
                    let attentionId = attention.activePanel.Value

                    let stale id state =
                        state
                        |> act (
                            ClientAction.UpdatePanel(
                                PanelOwner.Page(id),
                                PanelAction.SetFieldText(PanelField.SessionQuery, "stale")
                            )
                        )
                        |> fst

                    let covered = stale originalId attention

                    Expect.equal
                        (ClientEditors.pageText covered.panels[originalId] PanelField.SessionQuery "" covered)
                        "keep"
                        "covered filter is unchanged"

                    Expect.equal
                        (ClientState.pageText PanelField.SessionQuery "" covered)
                        ""
                        "attention has independent fields"

                    let returned = covered |> act ClientAction.ClosePanel |> fst |> stale attentionId

                    Expect.equal
                        (ClientState.pageText PanelField.SessionQuery "" returned)
                        "keep"
                        "dismissed callback cannot modify the returning page"

                    let reopened =
                        returned
                        |> act ClientAction.ClosePanel
                        |> fst
                        |> act (ClientAction.OpenPanel PanelKind.Sessions)
                        |> fst
                        |> stale originalId

                    Expect.notEqual reopened.activePanel (Some originalId) "reopening allocates a new event owner"

                    Expect.equal
                        (ClientState.pageText PanelField.SessionQuery "" reopened)
                        "keep"
                        "saved fields survive but old callbacks do not"

                testCase "attention opened inside Sessions returns to its prior results and filters"
                <| fun _ ->
                    let original =
                        ClientState.create (absolutePath "/project") "draft"
                        |> act (ClientAction.OpenPanel PanelKind.Sessions)
                        |> fst

                    let original =
                        original
                        |> updatePage (PanelAction.SetFieldText(PanelField.SessionQuery, "original"))
                        |> fst

                    let original =
                        ClientEditors.setText
                            (EditorKey.Page(original.panel.Value.viewIdentity, PanelField.DirectoryFilter))
                            (absolutePath "/project")
                            original

                    let previousModel =
                        { (ClientState.pageState original) with
                            stateFilter = Some SessionRunState.Idle
                            focusedSessionId = Some "session-a"
                            listSelections =
                                Map.ofList
                                    [ { panel = PanelKind.Sessions
                                        slot = PanelListSlot.Main },
                                      "session-a" ] }

                    let original =
                        { original with
                            panels =
                                original.panels.Add(
                                    original.activePanel.Value,
                                    { original.panel.Value with
                                        view = previousModel }
                                )
                            interaction =
                                { original.interaction with
                                    terminal =
                                        { original.interaction.terminal with
                                            View =
                                                original.interaction.terminal.View.WithScroll(
                                                    original.panel.Value.listViewKey PanelListSlot.Main,
                                                    7
                                                ) } } }

                    let attention = original |> act ClientAction.OpenAttention |> fst
                    Expect.isTrue (ClientState.pageState attention).attentionOnly "attention filter active"

                    let attention =
                        { attention with
                            interaction =
                                { attention.interaction with
                                    terminal =
                                        { attention.interaction.terminal with
                                            View =
                                                attention.interaction.terminal.View.WithScroll(
                                                    attention.panel.Value.listViewKey PanelListSlot.Main,
                                                    2
                                                ) } } }

                    let restored = attention |> act ClientAction.ClosePanel |> fst

                    Expect.equal
                        (restored.panel |> Option.map _.name)
                        (Some PanelKind.Sessions)
                        "original browser remains open"

                    Expect.equal
                        (ClientState.pageText PanelField.SessionQuery "" restored)
                        "original"
                        "original query returns"

                    Expect.isFalse (ClientState.pageState restored).attentionOnly "original filter returns"

                    Expect.equal
                        (ClientState.pageText PanelField.DirectoryFilter "" restored)
                        (absolutePath "/project")
                        "directory returns"

                    Expect.equal
                        (ClientState.pageState restored).stateFilter
                        (Some SessionRunState.Idle)
                        "state filter returns"

                    Expect.equal
                        (ClientState.pageState restored).focusedSessionId
                        (Some "session-a")
                        "selected Session returns"

                    Expect.equal
                        (ClientState.pageState restored).listSelections[{ panel = PanelKind.Sessions
                                                                          slot = PanelListSlot.Main }]
                        "session-a"
                        "selection identity returns"

                    Expect.equal
                        restored.interaction.terminal.View.Scrolls[restored.panel.Value.listViewKey PanelListSlot.Main]
                        7
                        "browser scroll returns"

                    Expect.isFalse
                        (restored.interaction.terminal.View.Scrolls.ContainsKey(
                            attention.panel.Value.listViewKey PanelListSlot.Main
                        ))
                        "dismissed overlay does not retain scroll state"
                testCase "nested source pages return one level at a time across Settings"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "draft"
                    let status = initial |> act (ClientAction.OpenPanel PanelKind.Status) |> fst
                    let goal = status |> act (ClientAction.OpenPanel PanelKind.Goal) |> fst
                    let call = goal |> act (ClientAction.OpenCall "call-id") |> fst
                    let settings = call |> act (ClientAction.OpenPanel PanelKind.Settings) |> fst
                    let backCall = settings |> act ClientAction.ClosePanel |> fst

                    Expect.equal
                        (backCall.panel |> Option.map _.name)
                        (Some PanelKind.Call)
                        "settings returns to source"

                    let backGoal = backCall |> act ClientAction.ClosePanel |> fst
                    Expect.equal (backGoal.panel |> Option.map _.name) (Some PanelKind.Goal) "Call returns to Goal"
                    let backStatus = backGoal |> act ClientAction.ClosePanel |> fst

                    Expect.equal
                        (backStatus.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "Goal returns to Status"

                    let composer = backStatus |> act ClientAction.ClosePanel |> fst
                    Expect.isNone composer.panel "final Back reaches conversation"
                testCase "goal evidence retains a source bookmark and the preceding page"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let goal =
                        initial
                        |> act (ClientAction.OpenPanel PanelKind.Status)
                        |> fst
                        |> act (ClientAction.OpenPanel PanelKind.Goal)
                        |> fst

                    let evidence =
                        goal |> act (ClientAction.OpenEvidence(RecordId.create "record")) |> fst

                    Expect.isNone evidence.panel "evidence reads conversation"
                    let saved = evidence.interaction.searchReturn.Value.pageId
                    Expect.equal evidence.panels[saved].name PanelKind.Goal "source can be restored"
                    let restored = evidence |> act (ClientAction.RestorePanel saved) |> fst
                    let parent = restored |> act ClientAction.ClosePanel |> fst

                    Expect.equal
                        (parent.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "original navigation stack remains intact"
                testCase "opening Sessions omits inactive filters and preserves explicit filters on reopen"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let payload effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(_, body)) -> Some body
                            | _ -> None)

                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Sessions) initial
                    let first = payload effects
                    Expect.isNone (first.state) "all states means no state filter"
                    Expect.isNone (first.directory) "all directories means no exact path filter"

                    let filtered =
                        opened
                        |> updatePage (PanelAction.SetFieldText(PanelField.SessionQuery, "hello"))
                        |> fst
                        |> updatePage (PanelAction.SetFieldText(PanelField.DirectoryFilter, absolutePath "/project"))
                        |> fst
                        |> updatePage (PanelAction.SetStateFilter(Some SessionRunState.Idle))
                        |> fst
                        |> act ClientAction.ClosePanel
                        |> fst

                    let _, effects = act (ClientAction.OpenPanel PanelKind.Sessions) filtered
                    let reopened = payload effects
                    Expect.equal reopened.query (Some "hello") "retains the Session query"
                    Expect.equal reopened.directory (Some(absolutePath "/project")) "retains exact directory"
                    Expect.equal reopened.state (Some SessionRunState.Idle) "retains active state filter"
                testCase "duplicate display labels keep the selected reference identity through refresh"
                <| fun _ ->
                    let first = WorkspaceResponseFixtures.captured "first" "same.txt" "first"

                    let second = WorkspaceResponseFixtures.captured "second" "same.txt" "other"

                    let mutable state = ClientState.create (absolutePath "/project") "draft"
                    let conversation = ClientState.conversation state

                    state <-
                        { state with
                            conversations =
                                state.conversations.Add(
                                    "draft",
                                    { conversation with
                                        references = [ first; second ] }
                                )
                            activePanel = Some 1L
                            viewSequence = 1L
                            panels =
                                Map.ofList
                                    [ 1L,
                                      { saveOnClose = true
                                        view = PanelViewState.Empty
                                        viewIdentity = 0L
                                        owner = state.selected
                                        state = PanelState.create PanelKind.References |> PanelState.withData (None)
                                        request = None
                                        notice = None } ] }

                    let actions =
                        { target = "draft"
                          current = (fun () -> state)
                          dispatch = (fun action -> state <- act action state |> fst)
                          palette =
                            (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                          openLink = ignore
                          reconnect = ignore
                          revealResult = ignore }

                    let panels = TerminalPanels actions

                    let list () =
                        panels.Render(state)
                        |> findList "references:list"
                        |> Option.defaultWith (fun () -> failtest "reference list is missing")

                    let original = list ()
                    Expect.equal original.Items[0] original.Items[1] "labels deliberately collide"
                    original.OnFocus 1

                    Expect.equal
                        (ClientState.pageState state).listSelections[{ panel = PanelKind.References
                                                                       slot = PanelListSlot.Main }]
                        "second"
                        "selection stores token"

                    let reordered = ClientState.conversation state

                    state <-
                        { state with
                            conversations =
                                state.conversations.Add(
                                    "draft",
                                    { reordered with
                                        references = [ second; first ] }
                                ) }

                    let refreshed = list ()
                    Expect.equal refreshed.Selected 0 "selection follows the same reference after reordering"
                    refreshed.OnActivate refreshed.Selected

                    Expect.equal
                        (state.panel.Value.data.Value
                         |> ClientPanelData.workspace
                         |> Option.bind (function
                             | WorkspaceReply.Capture captured -> Some captured.token
                             | _ -> None)
                         |> Option.get)
                        "second"
                        "activation still targets the selected reference"
                testCase "Files reopen after reading with its query, selection, tree and scroll"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Files) initial

                    let listed =
                        reply
                            (sentId effects)
                            (json
                                {| path = "."
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = "src"
                                          name = "src"
                                          directory = true
                                          link = false
                                          git = (None: obj option) |} |] |})
                            opened

                    let expanded, _ =
                        act
                            (ClientAction.UpdateDirectory(listed.activePanel.Value, DirectoryAction.Expand "src"))
                            listed

                    let childQuery =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.List
                            [ "path", JsonFixture.value "src" ]
                            expanded

                    let loading, childEffects = act childQuery expanded

                    let child =
                        reply
                            (sentId childEffects)
                            (json
                                {| path = "src"
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = "src/One.fs"
                                          name = "One.fs"
                                          directory = false
                                          link = false
                                          git = (None: obj option) |} |] |})
                            loading

                    let selected, _ =
                        updatePage
                            (PanelAction.SelectList(
                                { panel = PanelKind.Files
                                  slot = PanelListSlot.Main },
                                "src/One.fs"
                            ))
                            child

                    let selected =
                        { selected with
                            interaction =
                                { selected.interaction with
                                    terminal =
                                        { selected.interaction.terminal with
                                            View =
                                                selected.interaction.terminal.View.WithScroll(
                                                    selected.panel.Value.listViewKey PanelListSlot.Main,
                                                    4
                                                ) } } }

                    let preview =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.Preview
                            [ "path", JsonFixture.value "src/One.fs" ]
                            selected

                    let reading, previewEffects = act preview selected

                    Expect.equal
                        (reading.panel |> Option.map _.name)
                        (Some PanelKind.Reader)
                        "reader replaces the active browser"

                    let reading =
                        reply
                            (sentId previewEffects)
                            (json
                                {| path = "src/One.fs"
                                   text = "module One" |})
                            reading

                    let reopened, reopenEffects = act (ClientAction.OpenPanel PanelKind.Files) reading
                    let model = ClientState.pageState reopened

                    Expect.equal
                        model.listSelections[{ panel = PanelKind.Files
                                               slot = PanelListSlot.Main }]
                        "src/One.fs"
                        "row ID remains selected"

                    Expect.isTrue (reopened.panel.Value.tree.expanded.Contains "src") "directory stays expanded"
                    Expect.isTrue (reopened.panel.Value.tree.pages.ContainsKey "src") "child listing remains loaded"

                    Expect.equal
                        reopened.interaction.terminal.View.Scrolls[reopened.panel.Value.listViewKey PanelListSlot.Main]
                        4
                        "scroll returns"

                    Expect.isNonEmpty reopened.panel.Value.tree.pages "cached list remains visible during refresh"

                    Expect.equal
                        (reopened.panels
                         |> Map.values
                         |> Seq.find (fun panel -> panel.owner = "first" && panel.name = PanelKind.Reader)
                         |> _.reader.Value.path)
                        "src/One.fs"
                        "reader remains retained"

                    let second, _ = act (ClientAction.NewSession "second") reopened

                    let late =
                        reply
                            (sentId reopenEffects)
                            (json
                                {| path = "."
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items = [||] |})
                            second

                    Expect.equal late.selected "second" "late result does not switch Session"
                    Expect.isNone late.panel "late result does not reopen browser"

                    Expect.isEmpty
                        (ClientState.panelState late).browserCache.browsers
                        "late result does not add a browser to second Session"

                    let returned, _ = act (ClientAction.SelectSession "first") late

                    let restoredPanel, _ =
                        act (ClientAction.RestorePanel reopened.activePanel.Value) returned

                    Expect.isNone restoredPanel.panel "a dismissed page identity cannot reopen an old request"

                    let restored, _ = act (ClientAction.OpenPanel PanelKind.Files) restoredPanel
                    Expect.isNonEmpty restored.panel.Value.tree.pages "reopening keeps the cached list"
                    Expect.notEqual restored.activePanel reopened.activePanel "reopening allocates a fresh page"

                    Expect.equal
                        (ClientState.pageState restored).listSelections[{ panel = PanelKind.Files
                                                                          slot = PanelListSlot.Main }]
                        "src/One.fs"
                        "first Session selection survives"

                    Expect.equal
                        restored.interaction.terminal.View.Scrolls[restored.panel.Value.listViewKey PanelListSlot.Main]
                        4
                        "first Session scroll survives"

                    Expect.isNone
                        ((ClientState.panelState restored).browserCache.browsers[PanelKind.Reader].request)
                        "reader stays loaded"
                testCase "Files search query and result identity survive a reader"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, _ = act (ClientAction.OpenPanel PanelKind.Files) initial

                    let searching, _ = updatePage (PanelAction.SetFileSearch("needle", "src")) opened

                    let search =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.Search
                            [ "path", JsonFixture.value "src"; "query", JsonFixture.value "needle" ]
                            searching

                    let loading, effects = act search searching

                    let result =
                        reply
                            (sentId effects)
                            (json
                                {| complete = true
                                   skipped_excluded = 0
                                   skipped_links = 0
                                   skipped_binary = 0
                                   skipped_oversized = 0
                                   hits =
                                    [| {| path = "src/One.fs"
                                          kind = "Text"
                                          line = 3
                                          column = 7
                                          preview = "needle"
                                          preview_truncated = false |} |]
                                   continuation = "" |})
                            loading

                    let hitId = String.concat "\u0000" [ "src/One.fs"; "Text"; "3"; "7" ]

                    let selected, _ =
                        updatePage
                            (PanelAction.SelectList(
                                { panel = PanelKind.Files
                                  slot = PanelListSlot.Main },
                                hitId
                            ))
                            result

                    let preview =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.Preview
                            [ "path", JsonFixture.value "src/One.fs" ]
                            selected

                    let reading, _ = act preview selected
                    let reopened, effects = act (ClientAction.OpenPanel PanelKind.Files) reading
                    let payload = workspacePayload effects

                    Expect.equal (ClientJson.text "operation" payload) "search" "reopen refreshes search mode"
                    Expect.equal (ClientJson.text "query" payload) "needle" "reopen uses saved query"
                    Expect.equal (ClientJson.text "path" payload) "src" "reopen uses saved search directory"

                    Expect.isSome
                        (reopened.panel.Value.data
                         |> Option.bind ClientPanelData.workspace
                         |> Option.bind (function
                             | WorkspaceReply.Search page -> Some page.hits
                             | _ -> None))
                        "saved hits remain visible"

                    Expect.equal
                        (ClientState.pageState reopened).listSelections[{ panel = PanelKind.Files
                                                                          slot = PanelListSlot.Main }]
                        hitId
                        "hit identity remains selected"
                testCase "overlapping directory expansions keep both child listings"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, rootEffects = act (ClientAction.OpenPanel PanelKind.Files) initial

                    let listed =
                        reply
                            (sentId rootEffects)
                            (json
                                {| path = (absolutePath "/project")
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = (absolutePath "/project/a")
                                          name = "a"
                                          directory = true
                                          link = false
                                          git = (None: obj option) |}
                                       {| path = (absolutePath "/project/b")
                                          name = "b"
                                          directory = true
                                          link = false
                                          git = (None: obj option) |} |] |})
                            opened

                    let requestDirectory path state =
                        let expanded, _ =
                            act
                                (ClientAction.UpdateDirectory(
                                    state.activePanel.Value,
                                    DirectoryAction.Expand(absolutePath ("/project/" + path))
                                ))
                                state

                        let prepared = expanded

                        let request =
                            WorkspaceResponseFixtures.query
                                WorkspaceOperation.List
                                [ "path", JsonFixture.value path ]
                                prepared

                        let loading, effects = act request prepared
                        loading, sentId effects

                    let waitingA, aId = requestDirectory "a" listed
                    let waitingBoth, bId = requestDirectory "b" waitingA

                    let receivedA =
                        reply
                            aId
                            (json
                                {| path = (absolutePath "/project/a")
                                   complete = false
                                   repository = (None: string option)
                                   cursor = "next-a"
                                   items =
                                    [| {| path = (absolutePath "/project/a/One.fs")
                                          name = "One.fs"
                                          directory = false
                                          link = false
                                          git = (None: obj option) |} |] |})
                            waitingBoth

                    Expect.isTrue
                        (receivedA.panel.Value.tree.pages.ContainsKey(absolutePath "/project/a"))
                        "the first expanded directory keeps its result while the second request is pending"

                    let receivedBoth =
                        reply
                            bId
                            (json
                                {| path = (absolutePath "/project/b")
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = (absolutePath "/project/b/Two.fs")
                                          name = "Two.fs"
                                          directory = false
                                          link = false
                                          git = (None: obj option) |} |] |})
                            receivedA

                    Expect.isTrue
                        (receivedBoth.panel.Value.tree.pages.ContainsKey(absolutePath "/project/a"))
                        "first directory is populated"

                    Expect.isTrue
                        (receivedBoth.panel.Value.tree.pages.ContainsKey(absolutePath "/project/b"))
                        "second directory is populated"

                    let pageReady = receivedBoth

                    let pageRequest =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.List
                            [ "path", JsonFixture.value (absolutePath "/project/a")
                              "cursor", JsonFixture.value "next-a" ]
                            pageReady

                    let pageWaiting, pageEffects = act pageRequest pageReady

                    let otherReady = pageWaiting

                    let otherRequest =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.List
                            [ "path", JsonFixture.value (absolutePath "/project/b") ]
                            otherReady

                    let waitingBothPages, _ = act otherRequest otherReady

                    let appended =
                        reply
                            (sentId pageEffects)
                            (json
                                {| path = (absolutePath "/project/a")
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = (absolutePath "/project/a/Three.fs")
                                          name = "Three.fs"
                                          directory = false
                                          link = false
                                          git = (None: obj option) |} |] |})
                            waitingBothPages

                    let aItems = appended.panel.Value.tree.pages[(absolutePath "/project/a")].items

                    Expect.equal
                        aItems.Length
                        2
                        "paging uses the original cursor even after another directory starts loading"
                testCase "superseded and closed directory requests cannot refill the browser"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, rootEffects = act (ClientAction.OpenPanel PanelKind.Files) initial

                    let listed =
                        reply
                            (sentId rootEffects)
                            (json
                                {| path = (absolutePath "/project")
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = (absolutePath "/project/a")
                                          name = "a"
                                          directory = true
                                          link = false
                                          git = (None: obj option) |} |] |})
                            opened

                    let queryDirectory state =
                        let prepared = state

                        let request =
                            WorkspaceResponseFixtures.query
                                WorkspaceOperation.List
                                [ "path", JsonFixture.value "a" ]
                                prepared

                        let loading, effects = act request prepared
                        loading, sentId effects

                    let expanded, _ =
                        act
                            (ClientAction.UpdateDirectory(
                                opened.activePanel.Value,
                                DirectoryAction.Expand(absolutePath "/project/a")
                            ))
                            listed

                    let first, oldId = queryDirectory expanded
                    let second, newId = queryDirectory first

                    let oldResult =
                        reply
                            oldId
                            (json
                                {| path = (absolutePath "/project/a")
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = (absolutePath "/project/a/Old.fs")
                                          name = "Old.fs"
                                          directory = false
                                          link = false
                                          git = (None: obj option) |} |] |})
                            second

                    Expect.isFalse
                        (oldResult.panel.Value.tree.pages.ContainsKey(absolutePath "/project/a"))
                        "an older request for the same path is superseded"

                    let closed, _ = act ClientAction.ClosePanel oldResult
                    let reopened, _ = act (ClientAction.OpenPanel PanelKind.Files) closed

                    let lateResult =
                        reply
                            newId
                            (json
                                {| path = (absolutePath "/project/a")
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = (absolutePath "/project/a/New.fs")
                                          name = "New.fs"
                                          directory = false
                                          link = false
                                          git = (None: obj option) |} |] |})
                            reopened

                    Expect.isFalse
                        (lateResult.panel.Value.tree.pages.ContainsKey(absolutePath "/project/a"))
                        "closing and reopening the browser invalidates its prior directory request"
                testCase "directory responses from an old workdir cannot populate the new browser"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, rootEffects = act (ClientAction.OpenPanel PanelKind.Files) initial
                    let requestId = sentId rootEffects

                    let moved, _ =
                        act (ClientAction.SetBinding(Some(absolutePath "/other"), None, None)) opened

                    let stale =
                        reply
                            requestId
                            (json
                                {| path = (absolutePath "/project")
                                   complete = true
                                   repository = (None: string option)
                                   cursor = ""
                                   items =
                                    [| {| path = (absolutePath "/project/old")
                                          name = "old"
                                          directory = true
                                          link = false
                                          git = (None: obj option) |} |] |})
                            moved

                    Expect.isFalse
                        (stale.panel.Value.tree.pages.ContainsKey(absolutePath "/project"))
                        "changing the workspace owner invalidates the old listing"

                    Expect.isNone stale.panel.Value.data "the old workspace cannot replace panel data"
                    Expect.isNone stale.panel.Value.request "the invalid request is retired"
                testCase "Files identifies retained search hits while a newer search waits or fails"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, _ = act (ClientAction.OpenPanel PanelKind.Files) initial

                    let searching, _ = updatePage (PanelAction.SetFileSearch("alpha", "src")) opened

                    let alpha =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.Search
                            [ "path", JsonFixture.value "src"; "query", JsonFixture.value "alpha" ]
                            searching

                    let loading, alphaEffects = act alpha searching

                    let found =
                        reply
                            (sentId alphaEffects)
                            (json
                                {| complete = true
                                   skipped_excluded = 0
                                   skipped_links = 0
                                   skipped_binary = 0
                                   skipped_oversized = 0
                                   hits =
                                    [| {| path = "src/One.fs"
                                          kind = "Text"
                                          line = 1
                                          column = 1
                                          preview = "alpha"
                                          preview_truncated = false |} |]
                                   continuation = "" |})
                            loading

                    let betaReady, _ = updatePage (PanelAction.SetFileSearch("beta", "src")) found

                    let beta =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.Search
                            [ "path", JsonFixture.value "src"; "query", JsonFixture.value "beta" ]
                            betaReady

                    let waiting, betaEffects = act beta betaReady
                    let betaId = sentId betaEffects

                    let actions =
                        { target = "first"
                          current = (fun () -> waiting)
                          dispatch = ignore
                          palette =
                            (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                          openLink = ignore
                          reconnect = ignore
                          revealResult = ignore }

                    let render state =
                        TerminalPanels
                            { actions with
                                current = (fun () -> state) }
                        |> fun panels -> panels.Render(state) |> visibleText

                    let pendingText = render waiting

                    Expect.stringContains
                        pendingText
                        "Previous search results for “alpha” in src"
                        "old result source is visible"

                    Expect.stringContains pendingText "Searching “beta” in src" "new search is visibly pending"

                    let failed, _ =
                        transition
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some betaId
                                      session = None
                                      text = "search refused" }
                            ))
                            waiting

                    let failedText = render failed
                    Expect.stringContains failedText "Previous search results for “alpha” in src" "old source remains"
                    Expect.stringContains failedText "Search for “beta” in src failed" "failed query is explicit"
                    Expect.stringContains failedText "search refused" "failure details remain available"
                testCase "Files restores the previous focused control after a reader"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, _ = act (ClientAction.OpenPanel PanelKind.Files) initial

                    let focused =
                        { opened with
                            interaction =
                                { opened.interaction with
                                    terminal =
                                        { opened.interaction.terminal with
                                            FocusedKey = "files:list"
                                            FocusedRegion = "panel" } } }

                    let preview =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.Preview
                            [ "path", JsonFixture.value "One.fs" ]
                            focused

                    let reading, _ = act preview focused
                    let reopened, _ = act (ClientAction.OpenPanel PanelKind.Files) reading

                    Expect.equal reopened.interaction.terminal.FocusedKey "files:list" "list focus is restored"
                    Expect.equal reopened.interaction.terminal.FocusedRegion "panel" "focus stays in browser"

                    let editor =
                        { Key = "files:entry:Path or name"
                          Region = "panel"
                          Bounds = Rect.Empty
                          IsEditor = true
                          SkipVerticalNavigation = false }

                    let fallback = ClientNavigation.fallback reopened "panel" [ editor ]
                    Expect.equal fallback.Value.Key editor.Key "missing prior control falls back inside panel"
                testCase "deliberately opening Files supersedes an older search return"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"

                    let initial = ClientPanels.openPanel PanelKind.Search None initial
                    let saved = initial.activePanel.Value

                    let returning =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    searchReturn =
                                        Some
                                            { target = "first"
                                              pageId = saved
                                              bookmark = (TranscriptState()).Bookmark()
                                              expanded = Set.empty } } }

                    let restored, _ = act (ClientAction.RestorePanel saved) returning
                    Expect.isSome restored.interaction.searchReturn "explicit return still owns its bookmark"

                    let files, _ = act (ClientAction.OpenPanel PanelKind.Files) returning
                    Expect.isNone files.interaction.searchReturn "new Files navigation supersedes the old return"
                testCase "Changes reopen with selection and replace removed status rows on refresh"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Changes) initial

                    let listed =
                        reply
                            (sentId effects)
                            (json
                                {| repository = (absolutePath "/project")
                                   complete = true
                                   source_version = "status-v1"
                                   total_entries = 1
                                   cursor = ""
                                   entries =
                                    [| {| path = "src/One.fs"
                                          index = " "
                                          worktree = "M"
                                          untracked = false
                                          conflicted = false
                                          renamed_from = (None: string option) |} |] |})
                            opened

                    let selected, _ =
                        updatePage
                            (PanelAction.SelectList(
                                { panel = PanelKind.Changes
                                  slot = PanelListSlot.Main },
                                "src/One.fs"
                            ))
                            listed

                    let selected =
                        { selected with
                            interaction =
                                { selected.interaction with
                                    terminal =
                                        { selected.interaction.terminal with
                                            View =
                                                selected.interaction.terminal.View.WithScroll(
                                                    selected.panel.Value.listViewKey PanelListSlot.Main,
                                                    3
                                                ) } } }

                    let diff =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.GitDiff
                            [ "path", JsonFixture.value "src/One.fs" ]
                            selected

                    let reading, _ = act diff selected

                    let reopened, refreshEffects =
                        act (ClientAction.OpenPanel PanelKind.Changes) reading

                    let model = ClientState.pageState reopened

                    Expect.equal
                        model.listSelections[{ panel = PanelKind.Changes
                                               slot = PanelListSlot.Main }]
                        "src/One.fs"
                        "change path remains selected"

                    Expect.equal
                        reopened.interaction.terminal.View.Scrolls[reopened.panel.Value.listViewKey PanelListSlot.Main]
                        3
                        "Changes scroll returns"

                    Expect.isTrue
                        (reopened.panel.Value.gitStatusEntries.ContainsKey "src/One.fs")
                        "cached changed file remains visible"

                    let refreshed =
                        reply
                            (sentId refreshEffects)
                            (json
                                {| repository = (absolutePath "/project")
                                   complete = true
                                   source_version = "status-v1"
                                   total_entries = 1
                                   cursor = ""
                                   entries =
                                    [| {| path = "src/Two.fs"
                                          index = " "
                                          worktree = "M"
                                          untracked = false
                                          conflicted = false
                                          renamed_from = (None: string option) |} |] |})
                            reopened

                    let panel = refreshed.panel.Value
                    Expect.isFalse (panel.gitStatusEntries.ContainsKey "src/One.fs") "removed change is discarded"
                    Expect.isTrue (panel.gitStatusEntries.ContainsKey "src/Two.fs") "new change appears" ] ]
