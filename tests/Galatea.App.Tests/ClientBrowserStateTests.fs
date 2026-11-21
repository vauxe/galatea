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

/// Types `@` into the composer and answers the local path search with two candidates.
let private referencePicker state =
    let opened = state |> act (ClientAction.InsertComposerText "@") |> fst

    opened
    |> transition (ClientEvent.PathsFound(opened.selected, "", [ "first.fs"; "second.fs" ]))
    |> fst

let private composerText (state: ClientSnapshot) = (ClientState.composerEditor state).Text

let private referenceList state dispatch =
    let actions =
        { target = state.selected
          current = (fun () -> state)
          dispatch = dispatch
          palette = (fun () -> TerminalTheme.createForBackground None)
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
                                        state = SessionRunState.Waiting }
                                  activity = "Waiting for you"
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
                              palette = (fun () -> TerminalTheme.createForBackground None)
                              openLink = ignore
                              reconnect = ignore
                              revealResult = ignore }

                        let list =
                            TerminalPanels(actions).Render(returned)
                            |> findList "sessions:list"
                            |> Option.get

                        Expect.equal list.Items.Length 1 "render only original results"
                        Expect.stringContains (string list.Items[0]) "original" "render the original Session"

                testCase "search results without provenance remain visible without inventing a jump target"
                <| fun () ->
                    let result: HistoryItem =
                        { id = "stream:display"
                          record = None
                          session = "s"
                          sequence = 0L
                          recorded_at_ms = 0L
                          kind = ItemKind.Assistant
                          label = "Found text"
                          tool = None
                          text = Some "preview"
                          state = None
                          call = None
                          turn = None
                          source = None
                          parts = []
                          part_count = 0
                          arguments = None
                          summary = None
                          metadata = None
                          availability = ContentAvailability.Exact }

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
                          palette = (fun () -> TerminalTheme.createForBackground None)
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

                testCase "reference pointer activation inserts its row while keyboard follows the current selection"
                <| fun () ->
                    let opened = ClientState.create (absolutePath "/project") "draft" |> referencePicker
                    let queued = ResizeArray<ClientAction>()
                    let list = referenceList opened queued.Add
                    list.OnFocus 1
                    let selected = opened |> act queued[0] |> fst

                    let keyboard =
                        ClientComposer.acceptReference opened.activePanel.Value selected |> Option.get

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

                testCase "reference callbacks cannot insert after covering dismissal reopening or a conversation switch"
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
                            Expect.isEmpty effects "old callbacks issue no effects"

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
                          palette = (fun () -> TerminalTheme.createForBackground None)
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
                    let budget = status |> act (ClientAction.OpenPanel PanelKind.Budget) |> fst
                    let call = budget |> act (ClientAction.OpenCall "call-id") |> fst
                    let settings = call |> act (ClientAction.OpenPanel PanelKind.Settings) |> fst
                    let backCall = settings |> act ClientAction.ClosePanel |> fst

                    Expect.equal
                        (backCall.panel |> Option.map _.name)
                        (Some PanelKind.Call)
                        "settings returns to source"

                    let backBudget = backCall |> act ClientAction.ClosePanel |> fst

                    Expect.equal
                        (backBudget.panel |> Option.map _.name)
                        (Some PanelKind.Budget)
                        "Call returns to Budget"

                    let backStatus = backBudget |> act ClientAction.ClosePanel |> fst

                    Expect.equal
                        (backStatus.panel |> Option.map _.name)
                        (Some PanelKind.Status)
                        "Budget returns to Status"

                    let composer = backStatus |> act ClientAction.ClosePanel |> fst
                    Expect.isNone composer.panel "final Back reaches conversation"
                testCase "evidence retains a source bookmark and the preceding page"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let budget =
                        initial
                        |> act (ClientAction.OpenPanel PanelKind.Status)
                        |> fst
                        |> act (ClientAction.OpenPanel PanelKind.Budget)
                        |> fst

                    let evidence =
                        budget |> act (ClientAction.OpenEvidence(RecordId.create "record")) |> fst

                    Expect.isNone evidence.panel "evidence reads conversation"
                    let saved = evidence.interaction.searchReturn.Value.pageId
                    Expect.equal evidence.panels[saved].name PanelKind.Budget "source can be restored"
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
                    Expect.equal reopened.state (Some SessionRunState.Idle) "retains active state filter" ] ]
