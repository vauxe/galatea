module Galatea.App.ClientBrowserStateTests

open System.Text.Json
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private json value = JsonSerializer.SerializeToElement value

let private transition event state =
    ClientTransition.update 100 40 event state

let private act action state =
    transition (ClientEvent.Act action) state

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

let tests =
    testList
        "client browser state"
        [ testList
              "unit"
              [ testCase "attention opened inside Sessions returns to its prior results and filters"
                <| fun _ ->
                    let original =
                        ClientState.create (absolutePath "/project") "draft"
                        |> act (ClientAction.OpenPanel "sessions")
                        |> fst

                    let original =
                        original
                        |> act (ClientAction.UpdatePanel("draft", TerminalPanelAction.SetSessionQuery "original"))
                        |> fst

                    let previousModel =
                        { ClientState.panelModel original with
                            directoryFilter = (absolutePath "/project")
                            stateFilter = "idle"
                            focusedSessionId = Some "session-a"
                            listSelections = Map.ofList [ "sessions:list", "session-a" ] }

                    let original =
                        { original with
                            panelModels = original.panelModels.Add("draft", previousModel)
                            interaction =
                                { original.interaction with
                                    terminal =
                                        { original.interaction.terminal with
                                            View = original.interaction.terminal.View.WithScroll("sessions:list", 7) } } }

                    let attention = original |> act ClientAction.OpenAttention |> fst
                    Expect.isTrue (ClientState.panelModel attention).attentionOnly "attention filter active"
                    let restored = attention |> act ClientAction.ClosePanel |> fst
                    Expect.equal (restored.panel |> Option.map _.name) (Some "sessions") "original browser remains open"
                    Expect.equal (ClientState.panelModel restored).sessionQuery "original" "original query returns"
                    Expect.isFalse (ClientState.panelModel restored).attentionOnly "original filter returns"

                    Expect.equal
                        (ClientState.panelModel restored).directoryFilter
                        (absolutePath "/project")
                        "directory returns"

                    Expect.equal (ClientState.panelModel restored).stateFilter "idle" "state filter returns"

                    Expect.equal
                        (ClientState.panelModel restored).focusedSessionId
                        (Some "session-a")
                        "selected Session returns"

                    Expect.equal
                        (ClientState.panelModel restored).listSelections["sessions:list"]
                        "session-a"
                        "selection identity returns"

                    Expect.equal restored.interaction.terminal.View.Scrolls["sessions:list"] 7 "browser scroll returns"
                testCase "nested source pages return one level at a time across Settings"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "draft"
                    let status = initial |> act (ClientAction.OpenPanel "status") |> fst
                    let goal = status |> act (ClientAction.OpenPanel "goal") |> fst
                    let call = goal |> act (ClientAction.OpenCall "call-id") |> fst
                    let settings = call |> act ClientAction.OpenSettings |> fst
                    let backCall = settings |> act ClientAction.CloseSettings |> fst
                    Expect.equal (backCall.panel |> Option.map _.name) (Some "call") "settings returns to source"
                    let backGoal = backCall |> act ClientAction.ClosePanel |> fst
                    Expect.equal (backGoal.panel |> Option.map _.name) (Some "goal") "Call returns to Goal"
                    let backStatus = backGoal |> act ClientAction.ClosePanel |> fst
                    Expect.equal (backStatus.panel |> Option.map _.name) (Some "status") "Goal returns to Status"
                    let composer = backStatus |> act ClientAction.ClosePanel |> fst
                    Expect.isNone composer.panel "final Back reaches conversation"
                testCase "goal evidence retains a source bookmark and the preceding page"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let goal =
                        initial
                        |> act (ClientAction.OpenPanel "status")
                        |> fst
                        |> act (ClientAction.OpenPanel "goal")
                        |> fst

                    let evidence = goal |> act (ClientAction.OpenEvidence "record") |> fst
                    Expect.isNone evidence.panel "evidence reads conversation"
                    let _, saved, _, _ = evidence.interaction.searchReturn.Value
                    Expect.equal saved.name "goal" "source can be restored"
                    let restored = evidence |> act (ClientAction.RestorePanel saved) |> fst
                    let parent = restored |> act ClientAction.ClosePanel |> fst

                    Expect.equal
                        (parent.panel |> Option.map _.name)
                        (Some "status")
                        "original navigation stack remains intact"
                testCase "opening Sessions omits inactive filters and preserves explicit filters on reopen"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let payload effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(_, body)) -> Some body
                            | _ -> None)

                    let opened, effects = act (ClientAction.OpenPanel "sessions") initial
                    let first = payload effects
                    Expect.isNone (first.state) "all states means no state filter"
                    Expect.isNone (first.directory) "all directories means no exact path filter"

                    let filtered =
                        opened
                        |> act (ClientAction.UpdatePanel("draft", TerminalPanelAction.SetSessionQuery "hello"))
                        |> fst
                        |> act (
                            ClientAction.UpdatePanel(
                                "draft",
                                TerminalPanelAction.SetDirectoryFilter(absolutePath "/project")
                            )
                        )
                        |> fst
                        |> act (ClientAction.UpdatePanel("draft", TerminalPanelAction.SetStateFilter "idle"))
                        |> fst
                        |> act ClientAction.ClosePanel
                        |> fst

                    let _, effects = act (ClientAction.OpenPanel "sessions") filtered
                    let reopened = payload effects
                    Expect.equal reopened.query (Some "hello") "retains the Session query"
                    Expect.equal reopened.directory (Some(absolutePath "/project")) "retains exact directory"
                    Expect.equal reopened.state (Some "idle") "retains active state filter"
                testCase "duplicate display labels keep the selected reference identity through refresh"
                <| fun _ ->
                    let first =
                        { token = "first"
                          label = "same.txt"
                          source = WorkspaceResponseFixtures.captured "first" "same.txt" "first" }

                    let second =
                        { token = "second"
                          label = "same.txt"
                          source = WorkspaceResponseFixtures.captured "second" "same.txt" "other" }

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
                            panel =
                                Some
                                    { name = "references"
                                      request = None
                                      data = None
                                      notice = None } }

                    let actions =
                        { target = "draft"
                          current = (fun () -> state)
                          dispatch = (fun action -> state <- act action state |> fst)
                          append = (fun _ _ -> ())
                          palette = (fun () -> TerminalTheme.create None)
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
                        (ClientState.panelModel state).listSelections["references:list"]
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
                        ((ClientState.conversation state).reader.Value.data.Value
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
                    let opened, effects = act (ClientAction.OpenPanel "files") initial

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
                        act (ClientAction.UpdatePanel("first", TerminalPanelAction.ExpandDirectory "src")) listed

                    let childQuery =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.List)
                            "list"
                            [ "path", ClientJson.value "src" ]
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
                        act
                            (ClientAction.UpdatePanel(
                                "first",
                                TerminalPanelAction.SelectList("files:list", "src/One.fs")
                            ))
                            child

                    let selected =
                        { selected with
                            interaction =
                                { selected.interaction with
                                    terminal =
                                        { selected.interaction.terminal with
                                            View = selected.interaction.terminal.View.WithScroll("files:list", 4) } } }

                    let preview =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.Preview)
                            "preview"
                            [ "path", ClientJson.value "src/One.fs" ]
                            selected

                    let reading, previewEffects = act preview selected
                    Expect.isNone reading.panel "reader closes the browser"

                    let reading =
                        reply
                            (sentId previewEffects)
                            (json
                                {| path = "src/One.fs"
                                   text = "module One" |})
                            reading

                    let reopened, reopenEffects = act (ClientAction.OpenPanel "files") reading
                    let model = ClientState.panelModel reopened
                    Expect.equal model.listSelections["files:list"] "src/One.fs" "row ID remains selected"
                    Expect.isTrue (model.expandedDirectories.Contains "src") "directory stays expanded"
                    Expect.isTrue (model.directories.ContainsKey "src") "child listing remains loaded"
                    Expect.equal reopened.interaction.terminal.View.Scrolls["files:list"] 4 "scroll returns"
                    Expect.isSome reopened.panel.Value.data "cached list remains visible during refresh"

                    Expect.equal
                        (ClientState.conversation reopened).reader.Value.path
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
                        (ClientState.panelModel late).browserData
                        "late result does not add a browser to second Session"

                    let returned, _ = act (ClientAction.SelectSession "first") late
                    let restoredPanel, _ = act (ClientAction.RestorePanel reopened.panel.Value) returned
                    Expect.isNone restoredPanel.panel.Value.request "restored browser does not reattach an old request"
                    Expect.isSome restoredPanel.panel.Value.data "restored browser keeps its list"

                    let restored, _ = act (ClientAction.OpenPanel "files") restoredPanel

                    Expect.equal
                        (ClientState.panelModel restored).listSelections["files:list"]
                        "src/One.fs"
                        "first Session selection survives"

                    Expect.equal
                        restored.interaction.terminal.View.Scrolls["files:list"]
                        4
                        "first Session scroll survives"

                    Expect.isNone (ClientState.conversation restored).reader.Value.request "reader stays loaded"
                testCase "Files search query and result identity survive a reader"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, _ = act (ClientAction.OpenPanel "files") initial

                    let searching, _ =
                        act
                            (ClientAction.UpdatePanel("first", TerminalPanelAction.SetFileSearch("needle", "src")))
                            opened

                    let search =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.Search)
                            "search"
                            [ "path", ClientJson.value "src"; "query", ClientJson.value "needle" ]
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
                        act
                            (ClientAction.UpdatePanel("first", TerminalPanelAction.SelectList("files:list", hitId)))
                            result

                    let preview =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.Preview)
                            "preview"
                            [ "path", ClientJson.value "src/One.fs" ]
                            selected

                    let reading, _ = act preview selected
                    let reopened, effects = act (ClientAction.OpenPanel "files") reading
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
                        (ClientState.panelModel reopened).listSelections["files:list"]
                        hitId
                        "hit identity remains selected"
                testCase "overlapping directory expansions keep both child listings"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, rootEffects = act (ClientAction.OpenPanel "files") initial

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
                                (ClientAction.UpdatePanel(
                                    "first",
                                    TerminalPanelAction.ExpandDirectory(absolutePath ("/project/" + path))
                                ))
                                state

                        let prepared = expanded

                        let request =
                            ClientState.query
                                (RequestOperation.Workspace WorkspaceOperation.List)
                                "list"
                                [ "path", ClientJson.value path ]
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
                        ((ClientState.panelModel receivedA).directories.ContainsKey(absolutePath "/project/a"))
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

                    let model = ClientState.panelModel receivedBoth

                    Expect.isTrue
                        (model.directories.ContainsKey(absolutePath "/project/a"))
                        "first directory is populated"

                    Expect.isTrue
                        (model.directories.ContainsKey(absolutePath "/project/b"))
                        "second directory is populated"

                    let pageReady = receivedBoth

                    let pageRequest =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.List)
                            "list"
                            [ "path", ClientJson.value (absolutePath "/project/a")
                              "cursor", ClientJson.value "next-a" ]
                            pageReady

                    let pageWaiting, pageEffects = act pageRequest pageReady

                    let otherReady = pageWaiting

                    let otherRequest =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.List)
                            "list"
                            [ "path", ClientJson.value (absolutePath "/project/b") ]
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

                    let aItems, _ =
                        (ClientState.panelModel appended).directories[(absolutePath "/project/a")]

                    Expect.equal
                        aItems.Length
                        2
                        "paging uses the original cursor even after another directory starts loading"
                testCase "superseded and closed directory requests cannot refill the browser"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, rootEffects = act (ClientAction.OpenPanel "files") initial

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
                            ClientState.query
                                (RequestOperation.Workspace WorkspaceOperation.List)
                                "list"
                                [ "path", ClientJson.value "a" ]
                                prepared

                        let loading, effects = act request prepared
                        loading, sentId effects

                    let expanded, _ =
                        act
                            (ClientAction.UpdatePanel(
                                "first",
                                TerminalPanelAction.ExpandDirectory(absolutePath "/project/a")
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
                        ((ClientState.panelModel oldResult).directories.ContainsKey(absolutePath "/project/a"))
                        "an older request for the same path is superseded"

                    let closed, _ = act ClientAction.ClosePanel oldResult
                    let reopened, _ = act (ClientAction.OpenPanel "files") closed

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
                        ((ClientState.panelModel lateResult).directories.ContainsKey(absolutePath "/project/a"))
                        "closing and reopening the browser invalidates its prior directory request"
                testCase "directory responses from an old workdir cannot populate the new browser"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, rootEffects = act (ClientAction.OpenPanel "files") initial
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
                        ((ClientState.panelModel stale).directories.ContainsKey(absolutePath "/project"))
                        "changing the workspace owner invalidates the old listing"

                    Expect.isNone stale.panel.Value.data "the old workspace cannot replace panel data"
                    Expect.isNone stale.panel.Value.request "the invalid request is retired"
                testCase "Files identifies retained search hits while a newer search waits or fails"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, _ = act (ClientAction.OpenPanel "files") initial

                    let searching, _ =
                        act
                            (ClientAction.UpdatePanel("first", TerminalPanelAction.SetFileSearch("alpha", "src")))
                            opened

                    let alpha =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.Search)
                            "search"
                            [ "path", ClientJson.value "src"; "query", ClientJson.value "alpha" ]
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

                    let betaReady, _ =
                        act (ClientAction.UpdatePanel("first", TerminalPanelAction.SetFileSearch("beta", "src"))) found

                    let beta =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.Search)
                            "search"
                            [ "path", ClientJson.value "src"; "query", ClientJson.value "beta" ]
                            betaReady

                    let waiting, betaEffects = act beta betaReady
                    let betaId = sentId betaEffects

                    let actions =
                        { target = "first"
                          current = (fun () -> waiting)
                          dispatch = ignore
                          append = (fun _ _ -> ())
                          palette = (fun () -> TerminalTheme.create None)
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
                    let opened, _ = act (ClientAction.OpenPanel "files") initial

                    let focused =
                        { opened with
                            interaction =
                                { opened.interaction with
                                    terminal =
                                        { opened.interaction.terminal with
                                            FocusedKey = "files:list"
                                            FocusedRegion = "panel" } } }

                    let preview =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.Preview)
                            "preview"
                            [ "path", ClientJson.value "One.fs" ]
                            focused

                    let reading, _ = act preview focused
                    let reopened, _ = act (ClientAction.OpenPanel "files") reading

                    Expect.equal reopened.interaction.terminal.FocusedKey "files:list" "list focus is restored"
                    Expect.equal reopened.interaction.terminal.FocusedRegion "panel" "focus stays in browser"

                    let editor =
                        { Key = "files:entry:Path or name"
                          Region = "panel"
                          Bounds = Rect.Empty
                          IsEditor = true }

                    let fallback = ClientNavigation.fallback reopened "panel" [ editor ]
                    Expect.equal fallback.Value.Key editor.Key "missing prior control falls back inside panel"
                testCase "deliberately opening Files supersedes an older search return"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"

                    let saved =
                        { name = "search"
                          request = None
                          data = None
                          notice = None }

                    let returning =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    searchReturn = Some("first", saved, (TranscriptState()).Bookmark(), Set.empty) } }

                    let restored, _ = act (ClientAction.RestorePanel saved) returning
                    Expect.isSome restored.interaction.searchReturn "explicit return still owns its bookmark"

                    let files, _ = act (ClientAction.OpenPanel "files") returning
                    Expect.isNone files.interaction.searchReturn "new Files navigation supersedes the old return"
                testCase "Changes reopen with selection and replace removed status rows on refresh"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "first"
                    let opened, effects = act (ClientAction.OpenPanel "changes") initial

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
                        act
                            (ClientAction.UpdatePanel(
                                "first",
                                TerminalPanelAction.SelectList("changes:list", "src/One.fs")
                            ))
                            listed

                    let selected =
                        { selected with
                            interaction =
                                { selected.interaction with
                                    terminal =
                                        { selected.interaction.terminal with
                                            View = selected.interaction.terminal.View.WithScroll("changes:list", 3) } } }

                    let diff =
                        ClientState.query
                            (RequestOperation.Workspace WorkspaceOperation.GitDiff)
                            "git_diff"
                            [ "path", ClientJson.value "src/One.fs" ]
                            selected

                    let reading, _ = act diff selected
                    let reopened, refreshEffects = act (ClientAction.OpenPanel "changes") reading
                    let model = ClientState.panelModel reopened

                    Expect.equal model.listSelections["changes:list"] "src/One.fs" "change path remains selected"
                    Expect.equal reopened.interaction.terminal.View.Scrolls["changes:list"] 3 "Changes scroll returns"

                    Expect.isTrue
                        (model.gitStatusEntries.ContainsKey "src/One.fs")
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

                    let model = ClientState.panelModel refreshed
                    Expect.isFalse (model.gitStatusEntries.ContainsKey "src/One.fs") "removed change is discarded"
                    Expect.isTrue (model.gitStatusEntries.ContainsKey "src/Two.fs") "new change appears" ] ]
