module Galatea.App.SessionListPanelTests

open System
open System.Text.Json
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.App.TerminalInteractionTests
open Galatea.Tui
open Galatea.Terminal

let rec private pageActions =
    function
    | ClientAction.FromPage(_, actions) -> actions |> List.collect pageActions
    | action -> [ action ]

let private item id parent selector activity priority lastActivity =
    HostJson.serializeToElement
        {| session = id
           parent = parent
           selector = selector
           title = selector
           preview = ""
           state = "idle"
           activity = activity
           priority = priority
           last_activity = lastActivity
           binding = {| workdir = (absolutePath "/project") |} |}

    |> QueryResponseFixtures.entry

let private snapshot id state =
    { session = id
      selector = id
      title = None
      preview = ""
      parent = None
      state = state
      goal = None
      binding =
        { model = "test"
          reasoning_effort = None
          workdir = (absolutePath "/project")
          tools = [] }
      question = None
      budget_owner = id
      budget_limit = None
      balance = None
      instance = "fixture"
      revision = 0L
      history_position = 0L
      path_position = 0L
      active_calls = []
      tokens_charged = 0L
      blocked_calls = []
      running_calls = 0
      context =
        { estimated_tokens = None
          window_tokens = 1000L } }

let private panelResponse entries : SessionPage = { entries = entries; cursor = None }

let private withSessionPanel entries check =
    task {
        let selected = ConcurrentQueue<string>()

        let mutable state =
            let initial = ClientState.create (absolutePath "/project") "draft"

            let panel =
                { saveOnClose = true
                  view = PanelViewState.Empty
                  viewIdentity = 0L
                  owner = "draft"
                  state =
                    PanelState.create PanelKind.Sessions
                    |> PanelState.withData (Some(ClientPanelData.Sessions(panelResponse entries)))
                  request = None
                  notice = None }

            { initial with
                activePanel = Some 1L
                viewSequence = 1L
                panels = initial.panels.Add(1L, panel)
                panelStates = Map.ofList [ "draft", ConversationPanelState.empty ] }

        let mutable invalidate = ignore

        let actions =
            { target = "draft"
              current = (fun () -> state)
              dispatch =
                (fun action ->
                    for action in pageActions action do
                        match action with
                        | ClientAction.SelectSession id -> selected.Enqueue id
                        | _ -> ()

                    let next, _ = ClientTransition.update 100 24 (ClientEvent.Act action) state
                    state <- next
                    invalidate ())
              palette = (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
              openLink = ignore
              reconnect = ignore
              revealResult = ignore }

        let panels = TerminalPanels actions
        let presentation = TestPresentation(100, 20)
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

        let app, running =
            startView
                presentation
                (fun () ->
                    if state.panel.IsSome then
                        panels.Render(state)
                    else
                        Ui.empty)
                cancellation.Token

        invalidate <- app.Invalidate

        let updateRows nextEntries =
            task {
                state <-
                    { state with
                        panels =
                            state.panels
                            |> Map.change
                                state.activePanel.Value
                                (Option.map (fun panel ->
                                    { ClientPanel.withData
                                          (Some(ClientPanelData.Sessions(panelResponse nextEntries)))
                                          panel with
                                        request = None })) }

                app.Invalidate()
                return! Task.Delay(50, cancellation.Token)
            }

        let updateStatus request notice =
            task {
                state <-
                    { state with
                        panels =
                            state.panels
                            |> Map.change
                                state.activePanel.Value
                                (Option.map (fun panel ->
                                    { panel with
                                        request = request
                                        notice = notice })) }

                app.Invalidate()
                return! Task.Delay(50, cancellation.Token)
            }

        use _viewLifetime =
            { new IAsyncDisposable with
                member _.DisposeAsync() = ValueTask(stopView app running :> Task) }

        try
            match entries with
            | first :: _ -> do! presentation.WaitFor(first.snapshot.selector, cancellation.Token)
            | [] -> do! presentation.WaitFor("No matching Sessions.", cancellation.Token)

            return! check presentation selected updateRows updateStatus cancellation.Token
        finally
            ()
    }

let private focusSessionList (presentation: TestPresentation) (cancellation: CancellationToken) =
    task {
        let hasFocus () =
            presentation.FocusedNode
            |> Option.exists (fun node -> node.MetricName = "sessions:list")

        let mutable observations = 0

        while not (hasFocus ()) && observations < 16 do
            cancellation.ThrowIfCancellationRequested()
            presentation.Push "\t"
            do! Task.Delay(40, cancellation)
            observations <- observations + 1

        return Expect.isTrue (hasFocus ()) "keyboard navigation reaches the Session list"
    }

/// Wait until the focused Session row shows a title or notice.
let private waitForFocusedSession (presentation: TestPresentation) (shown: string) (cancellation: CancellationToken) =
    task {
        let focusedRow () =
            presentation.FocusedListItem
            |> Option.exists (fun row -> row.Contains(shown, StringComparison.Ordinal))

        let mutable observations = 0

        while not (focusedRow ()) && observations < 30 do
            cancellation.ThrowIfCancellationRequested()
            do! Task.Delay(20, cancellation)
            observations <- observations + 1

        return
            Expect.isTrue
                (focusedRow ())
                (sprintf "the Session row showing %s has focus: %A" shown presentation.FocusedListItem)
    }

let tests =
    testList
        "session list panel"
        [ testList
              "unit"
              [ testCase "prepared reading canvases reuse completed rows at their actual widths"
                <| fun () ->
                    let initial =
                        ClientState.create (absolutePath "/project") "draft"
                        |> ClientPresentationFixture.initialize ClientPreferences.defaults 100 24

                    let source =
                        TranscriptState().SetEntries
                            [ { id = "file"
                                kind = TranscriptKind.Source
                                summary = TranscriptSummary.plain ("")
                                text = "A completed file preview."
                                state = ItemState.Complete
                                complete = true
                                expanded = true } ]

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    readers =
                                        initial.interaction.readers
                                            .Add(ReaderKey.Conversation "draft", source)
                                            .Add((ReaderKey.Panel("draft", PanelKind.Reader, None)), source) } }

                    let bounds key =
                        match key with
                        | "conversation" ->
                            Some
                                { X = 1
                                  Y = 1
                                  Width = 98
                                  Height = 18 }
                        | "reader:display" ->
                            Some
                                { X = 51
                                  Y = 3
                                  Width = 47
                                  Height = 15 }
                        | _ -> None

                    let prepared =
                        ClientPresentation.prepareReaderLayouts (initial.interaction.readers |> Map.keys) bounds initial

                    let conversation = prepared.interaction.readers[ReaderKey.Conversation "draft"]

                    let file =
                        prepared.interaction.readers[(ReaderKey.Panel("draft", PanelKind.Reader, None))]

                    let repeated =
                        ClientPresentation.prepareReaderLayouts
                            (prepared.interaction.readers |> Map.keys)
                            bounds
                            prepared

                    Expect.isTrue
                        (obj.ReferenceEquals(prepared, repeated))
                        "unchanged canvas bounds emit no model replacement"

                    Expect.isTrue
                        (obj.ReferenceEquals(conversation.Rows[0], (conversation.Layout(98, 18)).Rows[0]))
                        "conversation drawing reuses completed rows at the arranged width"

                    Expect.isTrue
                        (obj.ReferenceEquals(file.Rows[0], (file.Layout(47, 15)).Rows[0]))
                        "file drawing reuses completed rows at the arranged width"

                    let updated =
                        ClientPresentationFixture.initialize ClientPreferences.defaults 100 24 prepared

                    Expect.isTrue
                        (obj.ReferenceEquals(
                            file.Rows[0],
                            updated.interaction.readers[(ReaderKey.Panel("draft", PanelKind.Reader, None))].Rows[0]
                        ))
                        "source reconciliation retains the prepared cache"
                testCase "rendering panels keeps the client snapshot and emits no interaction actions"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"
                    let mutable dispatched = []

                    let actions =
                        { target = "draft"
                          current = (fun () -> initial)
                          dispatch = (fun action -> dispatched <- action :: dispatched)
                          palette =
                            (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                          openLink = ignore
                          reconnect = ignore
                          revealResult = ignore }

                    let panels = TerminalPanels actions

                    for name in
                        [ PanelKind.Sessions
                          PanelKind.Search
                          PanelKind.Reference
                          PanelKind.Files
                          PanelKind.Settings
                          PanelKind.Help ] do
                        let snapshot =
                            { initial with
                                activePanel = Some 1L
                                viewSequence = 1L
                                panels =
                                    Map.ofList
                                        [ 1L,
                                          { saveOnClose = true
                                            view = PanelViewState.Empty
                                            viewIdentity = 0L
                                            owner = initial.selected
                                            state = PanelState.create name |> PanelState.withData (None)
                                            request = None
                                            notice = None } ] }

                        panels.Render(snapshot, width = 80, height = 20) |> ignore
                        panels.Render(snapshot, width = 30, height = 8) |> ignore

                        Expect.equal
                            snapshot.interaction
                            initial.interaction
                            "layout does not create or mutate editor and reader state"

                    Expect.isEmpty dispatched "rendering never performs an interaction transition"
                testCase "editor and reader snapshots remain owned by their original session"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"
                    let editor = (TextEditor "draft").Insert " text"

                    let saved, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Act(ClientAction.SetEditor((EditorKey.Message "draft"), editor)))
                            initial

                    let switched, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Act(ClientAction.NewSession "other")) saved

                    Expect.isEmpty effects "editing has no I/O"
                    Expect.isTrue initial.interaction.editors.IsEmpty "the old snapshot is unchanged"

                    Expect.equal
                        switched.interaction.editors[(EditorKey.Message "draft")].Text
                        "draft text"
                        "session changes retain the original editor"

                    Expect.equal
                        (switched.interaction.editors[(EditorKey.Message "draft")].Undo()).Text
                        "draft"
                        "retained editor includes undo history"
                testCase "session list uses title then preview and never labels a row with selector"
                <| fun () ->
                    let entries =
                        [ HostJson.serializeToElement
                              {| session = "one"
                                 selector = "random-one"
                                 title = "会议计划"
                                 preview = "Other"
                                 parent = None
                                 activity = "Idle"
                                 priority = 2
                                 last_activity = 3L
                                 binding = {| workdir = (absolutePath "/project") |} |}
                          HostJson.serializeToElement
                              {| session = "two"
                                 selector = "random-two"
                                 title = ""
                                 preview = "Inspect the logs"
                                 parent = None
                                 activity = "Idle"
                                 priority = 2
                                 last_activity = 2L
                                 binding = {| workdir = (absolutePath "/project") |} |}
                          HostJson.serializeToElement
                              {| session = "three"
                                 selector = "random-three"
                                 title = ""
                                 preview = ""
                                 parent = None
                                 activity = "Idle"
                                 priority = 2
                                 last_activity = 1L
                                 binding = {| workdir = (absolutePath "/project") |} |} ]
                        |> List.map QueryResponseFixtures.entry

                    let rows =
                        SessionListPresentation.rows
                            (ClientState.create (absolutePath "/project") "draft")
                            entries
                            Set.empty

                    Expect.equal (rows |> List.map _.id) [ "one"; "two"; "three" ] "IDs remain routing keys"
                    Expect.stringContains rows[0].label "会议计划" "title wins"
                    Expect.stringContains rows[1].label "Inspect the logs" "preview fallback"
                    Expect.stringContains rows[2].label "New session" "generic fallback"

                    Expect.isFalse
                        (rows |> List.exists (fun row -> row.label.Contains "random-"))
                        "selectors are hidden"

                    let renamed =
                        { ClientState.create (absolutePath "/project") "draft" with
                            sessions =
                                Map.ofList
                                    [ "one",
                                      { snapshot "one" SessionRunState.Idle with
                                          title = Some "新标题" } ] }

                    let refreshed = SessionListPresentation.rows renamed entries Set.empty
                    Expect.stringContains refreshed[0].label "新标题" "live Session update overrides loaded panel row"

                testCase "rows keep children nested and promote live attention"
                <| fun () ->
                    let loaded =
                        [ item "root-a" None "Project A" "Idle" 2 10L
                          item "child-a" (Some "root-a") "Inspect" "Idle" 2 9L
                          item "root-b" None "Project B" "Ready to respond" 1 20L
                          item "root-c" None "Project C" "Idle" 2 30L ]

                    let initial =
                        SessionListPresentation.rows
                            (ClientState.create (absolutePath "/project") "draft")
                            loaded
                            Set.empty

                    Expect.equal
                        (initial |> List.map _.id)
                        [ "root-b"; "root-c"; "root-a" ]
                        "backend priority and recency order roots with children hidden by default"

                    Expect.stringStarts initial[2].label "▸ Project A" "a parent offers a disclosure"

                    let expanded =
                        SessionListPresentation.rows
                            (ClientState.create (absolutePath "/project") "draft")
                            loaded
                            (Set.singleton "root-a")

                    Expect.equal
                        (expanded |> List.map _.id)
                        [ "root-b"; "root-c"; "root-a"; "child-a" ]
                        "explicit disclosure reveals the child under its parent"

                    Expect.stringStarts expanded[3].label " ╰─ Inspect" "child label shows nesting"

                    let blockedCall =
                        { session = "child-a"
                          call = "call-a"
                          target = (CallTargetView.Tool "shell")
                          state = CallRunState.Blocked
                          sequence = 40L

                          arguments = None
                          result = None
                          summary = None
                          approval = None
                          problem = None }

                    let live =
                        { ClientState.create (absolutePath "/project") "draft" with
                            sessions =
                                Map.ofList
                                    [ "child-a",
                                      { snapshot "child-a" SessionRunState.Idle with
                                          parent = Some "root-a" } ]
                            calls = Map.ofList [ blockedCall.call, blockedCall ] }

                    let updated = SessionListPresentation.rows live loaded (Set.singleton "root-a")

                    Expect.equal
                        (updated |> List.map _.id)
                        [ "root-b"; "root-c"; "root-a"; "child-a" ]
                        "live activity revises labels without moving rows during browsing"

                    Expect.stringContains updated[3].label "Needs resolution: shell" "live Call names the activity"

                    let collapsed = SessionListPresentation.rows live loaded Set.empty
                    Expect.equal (collapsed |> List.map _.id) [ "root-b"; "root-c"; "root-a" ] "collapse hides child"
                    Expect.stringStarts collapsed[2].label "▸ Project A" "parent shows collapsed state"

                    let simple =
                        SessionListPresentation.rowsWithSymbols true live loaded (Set.singleton "root-a")

                    Expect.stringStarts simple[2].label "[-] Project A" "simple mode replaces disclosure glyphs"

                    Expect.stringStarts
                        simple[3].label
                        " '- New session"
                        "live snapshot overrides the loaded title and simple mode omits the child glyph"

                testCase "pagination intent is preserved until a correlated response arrives"
                <| fun () ->
                    let opened, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Sessions))
                            (ClientState.create (absolutePath "/project") "draft")

                    let firstId = opened.panel.Value.request.Value
                    let first = panelResponse [ item "one" None "One" "Idle" 2 1L ]

                    let loaded, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Sessions(firstId, first)))
                            opened

                    Expect.equal loaded.panel.Value.sessionRows.Count 1 "first page is reconciled"

                    let request =
                        ClientAction.QuerySessions
                            { SessionsQuery.empty with
                                cursor = Some "next" }

                    let pending, _ = (ClientTransition.update 120 40) (ClientEvent.Act request) loaded
                    let secondId = pending.panel.Value.request.Value
                    let second = panelResponse [ item "two" None "Two" "Idle" 2 2L ]

                    let appended, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Sessions(secondId, second)))
                            pending

                    Expect.equal
                        (appended.panel.Value.sessionRows |> Map.toList |> List.map fst)
                        [ "one"; "two" ]
                        "second page joins first"

                    let duplicate, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Sessions(secondId, second)))
                            appended

                    Expect.equal
                        (ClientState.panelState duplicate)
                        (ClientState.panelState appended)
                        "duplicate reply is inert"

                    let covered, _ =
                        ClientTransition.update
                            100
                            40
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status))
                            appended

                    let returned, _ =
                        ClientTransition.update 100 40 (ClientEvent.Act ClientAction.ClosePanel) covered

                    Expect.equal returned.panel.Value.sessionRows.Count 2 "Back retains both Session pages"

                testCase "late Session page stays with its original selector"
                <| fun () ->
                    let opened, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Sessions))
                            (ClientState.create (absolutePath "/project") "a")

                    let requestId = opened.panel.Value.request.Value

                    let switched, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Act(ClientAction.NewSession "b")) opened

                    let response = panelResponse [ item "old" None "Old" "Idle" 2 1L ]

                    let received, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Sessions(requestId, response)))
                            switched

                    Expect.equal received.selected "b" "late query does not change selection"

                    Expect.isNone received.panel "late query does not open a panel"

                    Expect.isEmpty
                        (ClientState.panelState received).browserCache.browsers
                        "late query does not enter B's panel cache"

                testCase "reader response updates its cache under an open picker"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let preview =
                        WorkspaceResponseFixtures.query
                            WorkspaceOperation.Preview
                            [ "path", JsonFixture.value "note.txt" ]
                            initial

                    let reading, _ = (ClientTransition.update 120 40) (ClientEvent.Act preview) initial
                    let requestId = reading.panel.Value.request.Value

                    let covered, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Files))
                            reading

                    let data =
                        HostJson.serializeToElement
                            {| path = (absolutePath "/project/note.txt")
                               source_version = "preview-v1"
                               media_type = "text/plain"
                               text = "preview"
                               range_start = 0
                               range_end = 7
                               file_byte_length = 7
                               complete = true |}

                    let received, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(WorkspaceResponseFixtures.forRequest (requestId) None (data)))
                            covered

                    Expect.equal received.panel.Value.name PanelKind.Files "picker remains open"

                    let readerPanel =
                        received.panels
                        |> Map.values
                        |> Seq.find (fun panel -> panel.owner = "draft" && panel.name = PanelKind.Reader)

                    Expect.equal
                        (readerPanel.data |> Option.bind ClientPanelData.workspaceText |> Option.get).path
                        (absolutePath "/project/note.txt")
                        "reader cache follows its own response" ]
          testList
              "integration"
              [ testCaseTask "rename panel accepts a Unicode title through its editor"
                <| fun () ->
                    task {
                        let actionsSeen = ConcurrentQueue<ClientAction>()

                        let bound, _ =
                            (ClientTransition.update 120 40)
                                (ClientEvent.Received(
                                    Notification.Session
                                        { snapshot "s" SessionRunState.Idle with
                                            selector = "draft" }
                                ))
                                (ClientState.create (absolutePath "/project") "draft")

                        let opened, _ =
                            (ClientTransition.update 120 40)
                                (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Rename))
                                bound

                        let mutable state = opened
                        let mutable invalidate = ignore

                        let actions =
                            { target = "draft"
                              current = (fun () -> state)
                              dispatch =
                                (fun action ->
                                    pageActions action |> List.iter actionsSeen.Enqueue
                                    let next, _ = ClientTransition.update 100 24 (ClientEvent.Act action) state
                                    state <- next
                                    invalidate ())
                              palette =
                                (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                              openLink = ignore
                              reconnect = ignore
                              revealResult = ignore }

                        let panels = TerminalPanels actions
                        let presentation = TestPresentation(100, 20)
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let app, running =
                            startView presentation (fun () -> panels.Render(state)) cancellation.Token

                        invalidate <- app.Invalidate

                        do!
                            (Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! presentation.WaitFor("╭─ Title ─", cancellation.Token)

                                        let isEditor () =
                                            presentation.FocusedNode
                                            |> Option.exists (fun node -> node.MetricName = "rename:entry:Title")

                                        let focused () =
                                            presentation.FocusedNode |> Option.map _.MetricName

                                        let mutable observations = 0

                                        while not (isEditor ()) && observations < 8 do
                                            let before = focused ()
                                            presentation.Push "\t"

                                            let! awaited1 =
                                                Galatea.TestSupport.TestWait.Until(
                                                    (fun () -> focused () <> before),
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            awaited1 |> ignore
                                            observations <- observations + 1

                                        Expect.isTrue (isEditor ()) "Title editor receives keyboard focus"
                                        presentation.Push "新标题\r"

                                        let! awaited2 =
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () ->
                                                    actionsSeen.ToArray()
                                                    |> Array.contains (ClientAction.RenameSession "新标题")),
                                                TimeSpan.FromSeconds 5.
                                            )

                                        return Expect.isTrue (awaited2) "Enter submits title"
                                    })
                                (fun () -> task { return! stopView app running }))
                    }

                testCaseTask "model menu keeps candidate separate until explicit Apply"
                <| fun () ->
                    task {
                        let initial = ClientState.create (absolutePath "/project") "draft"

                        let data =
                            HostJson.serializeToElement
                                {| model_choices = [| "current"; "candidate" |]
                                   reasoning_choices = [| "low" |]
                                   saved = {| model = "saved" |}
                                   effective = {| model = "current" |} |}

                        let mutable state =
                            { initial with
                                conversations =
                                    initial.conversations.Add(
                                        "draft",
                                        { initial.conversations["draft"] with
                                            modelChoice = BindingChoice.Inherited(Some "current") }
                                    )
                                activePanel = Some 1L
                                viewSequence = 1L
                                panels =
                                    Map.ofList
                                        [ 1L,
                                          { saveOnClose = true
                                            view = PanelViewState.Empty
                                            viewIdentity = 0L
                                            owner = initial.selected
                                            state =
                                              PanelState.create PanelKind.Model
                                              |> PanelState.withData (
                                                  Some(ClientPanelData.Settings(SettingsFixtures.snapshot data))
                                              )
                                            request = None
                                            notice = None } ] }

                        let mutable invalidate = ignore
                        let actionsSeen = ConcurrentQueue<ClientAction>()

                        let actions =
                            { target = "draft"
                              current = (fun () -> state)
                              dispatch =
                                (fun action ->
                                    pageActions action |> List.iter actionsSeen.Enqueue
                                    let next, _ = ClientTransition.update 100 24 (ClientEvent.Act action) state
                                    state <- next
                                    invalidate ())
                              palette =
                                (fun () -> TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                              openLink = ignore
                              reconnect = ignore
                              revealResult = ignore }

                        let panels = TerminalPanels actions
                        let presentation = TestPresentation(100, 25)
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let app, running =
                            startView presentation (fun () -> panels.Render(state)) cancellation.Token

                        invalidate <- app.Invalidate

                        do!
                            (Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! presentation.WaitFor("Current model", cancellation.Token)
                                        do! presentation.WaitFor("current", cancellation.Token)

                                        Expect.stringContains presentation.Screen "Saved default" "scope is visible"
                                        Expect.stringContains presentation.Screen "saved" "saved model is visible"

                                        let focus metric =
                                            task {
                                                let mutable observations = 0

                                                while (presentation.FocusedNode |> Option.map _.MetricName)
                                                      <> Some metric
                                                      && observations < 16 do
                                                    presentation.Push "\t"
                                                    do! Task.Delay(40, cancellation.Token)
                                                    observations <- observations + 1

                                                return
                                                    Expect.equal
                                                        (presentation.FocusedNode |> Option.map _.MetricName)
                                                        (Some metric)
                                                        metric
                                            }

                                        do! focus "model:list:model-choices"
                                        presentation.Push "\u001b[B"
                                        presentation.Push "\r"

                                        do!
                                            Galatea.TestSupport.TestWait.Until(
                                                (fun () ->
                                                    presentation.Screen.Split('\n')
                                                    |> Array.exists (fun row ->
                                                        row.Contains "Candidate" && row.Contains "candidate")),
                                                TimeSpan.FromSeconds 2.
                                            )
                                            |> fun t ->
                                                task {
                                                    let! ok = t
                                                    Expect.isTrue ok "Candidate row shows candidate"
                                                }


                                        Expect.equal
                                            (ClientState.conversation state).model
                                            (Some "current")
                                            "highlighting and accepting a candidate do not change the effective model"

                                        do! focus "model:button:Use for this conversation"
                                        presentation.Push "\r"
                                        do! Task.Delay(100, cancellation.Token)

                                        Expect.equal
                                            (ClientState.conversation state).model
                                            (Some "candidate")
                                            "Apply changes the local draft"

                                        return
                                            Expect.isTrue
                                                (actionsSeen.ToArray()
                                                 |> Array.exists (function
                                                     | ClientAction.SetBinding(_, Some "candidate", _) -> true
                                                     | _ -> false))
                                                "Apply sends the scoped model action"
                                    })
                                (fun () -> task { return! stopView app running }))
                    }

                testCaseTask "selected Session details show a concise preview without shrinking a narrow list"
                <| fun () ->
                    task {
                        let entry id preview activity =
                            HostJson.serializeToElement
                                {| session = id
                                   parent = (None: string option)
                                   selector = "Shared work"
                                   title = "Shared work"
                                   preview = preview
                                   state = "idle"
                                   activity = activity
                                   priority = 2
                                   last_activity = if id = "first" then 20L else 10L
                                   binding = {| workdir = (absolutePath "/project") |} |}
                            |> QueryResponseFixtures.entry

                        let entries =
                            [ entry "first" "  investigate\nstartup   timing " "Idle"
                              entry "second" "compare retry behavior" "Idle" ]

                        do!
                            withSessionPanel entries (fun presentation _ _ _ cancellation ->
                                task {
                                    do! presentation.WaitFor("investigate startup timing", cancellation)

                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\u001b[B"

                                    do! presentation.WaitFor("compare retry behavior", cancellation)

                                    Expect.isFalse
                                        (presentation.ScreenContains "investigate startup timing")
                                        "the detail follows the focused Session"

                                    presentation.Resize(40, 12)
                                    do! (presentation.WaitForAbsent("Excerpt:", cancellation))
                                    do! waitForFocusedSession presentation "Shared work" cancellation
                                    let listBounds = presentation.Bounds "sessions:list" |> Option.get

                                    Expect.isGreaterThanOrEqual
                                        listBounds.Height
                                        4
                                        "the narrow list keeps room for navigation"

                                    return
                                        Expect.isFalse
                                            (presentation.ScreenContains "Excerpt:")
                                            "short screens hide secondary details"
                                })

                    }

                testCaseTask "empty Session list distinguishes loading failure and no matches"
                <| fun () ->
                    task {
                        do!
                            withSessionPanel [] (fun presentation _ _ updateStatus cancellation ->
                                task {
                                    do! updateStatus (Some "pending") None
                                    do! (presentation.WaitFor("Loading Sessions", cancellation))

                                    Expect.isFalse
                                        (presentation.ScreenContains "No matching Sessions.")
                                        "loading is not an empty result"

                                    do! updateStatus None (Some "Backend unavailable")
                                    do! (presentation.WaitFor("Session search failed", cancellation))

                                    Expect.stringContains
                                        presentation.Screen
                                        "Backend unavailable"
                                        "the query error stays visible"

                                    Expect.isFalse
                                        (presentation.ScreenContains "No matching Sessions.")
                                        "failure is not an empty result"

                                    do! updateStatus None None
                                    do! (presentation.WaitFor("No matching Sessions.", cancellation))

                                    return
                                        Expect.isFalse
                                            (presentation.ScreenContains "Session search failed")
                                            "a true empty result is distinct"
                                })

                    }

                testCaseTask "Enter keeps the focused Session after refreshed rows reorder"
                <| fun () ->
                    task {
                        let initial =
                            [ item "session-a" None "Project A" "Idle" 2 20L
                              item "session-b" None "Project B" "Idle" 2 10L ]

                        let reordered =
                            [ item "session-a" None "Project A" "Idle" 2 10L
                              item "session-b" None "Project B" "Idle" 2 30L ]

                        do!
                            withSessionPanel initial (fun presentation selected updateRows _ cancellation ->
                                task {
                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\u001b[B"
                                    do! waitForFocusedSession presentation "Project B" cancellation
                                    do! updateRows reordered
                                    do! waitForFocusedSession presentation "Project B" cancellation
                                    presentation.Push "\r"
                                    do! Task.Delay(100, cancellation)

                                    return
                                        Expect.equal
                                            (selected.ToArray())
                                            [| "session-b" |]
                                            "activation follows the same Session ID"
                                })

                    }
                testCaseTask "Session disclosure is separate from Enter and Right opening"
                <| fun () ->
                    task {
                        let entries =
                            [ item "root" None "Project" "Idle" 2 20L
                              item "child" (Some "root") "Inspect" "Idle" 2 10L ]

                        do!
                            withSessionPanel entries (fun presentation selected _ _ cancellation ->
                                task {
                                    Expect.isFalse
                                        (presentation.Screen.Contains("Inspect", StringComparison.Ordinal))
                                        "children start hidden"

                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\u001b[C"
                                    do! Task.Delay(100, cancellation)

                                    return
                                        Expect.equal (selected.ToArray()) [| "root" |] "Right opens the root Session"
                                })


                        do!
                            withSessionPanel entries (fun presentation selected _ _ cancellation ->
                                task {
                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\r"
                                    do! Task.Delay(100, cancellation)

                                    return
                                        Expect.equal (selected.ToArray()) [| "root" |] "Enter opens the root Session"
                                })


                        do!
                            withSessionPanel entries (fun presentation selected _ _ cancellation ->
                                task {
                                    do! focusSessionList presentation cancellation
                                    let mutable observations = 0

                                    while presentation.FocusedNode
                                          |> Option.exists (fun node ->
                                              node.MetricName = "sessions:button:Show children")
                                          |> not
                                          && observations < 10 do
                                        presentation.Push "\t"
                                        do! Task.Delay(40, cancellation)
                                        observations <- observations + 1

                                    Expect.equal
                                        (presentation.FocusedNode |> Option.map _.MetricName)
                                        (Some "sessions:button:Show children")
                                        "disclosure is a separate focusable action"

                                    presentation.Push "\r"
                                    do! presentation.WaitFor("Inspect", cancellation)

                                    return
                                        Expect.isEmpty (selected.ToArray()) "showing children does not open a Session"
                                })

                    }
                testCaseTask "a removed focused Session gets a disabled placeholder until navigation"
                <| fun () ->
                    task {
                        let initial =
                            [ item "session-a" None "Project A" "Idle" 2 20L
                              item "session-b" None "Project B" "Idle" 2 10L ]

                        let refreshed = [ item "session-a" None "Project A" "Idle" 2 30L ]

                        do!
                            withSessionPanel initial (fun presentation selected updateRows _ cancellation ->
                                task {
                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\u001b[B"
                                    do! waitForFocusedSession presentation "Project B" cancellation
                                    do! updateRows refreshed

                                    do! presentation.WaitFor("Selected Session is unavailable", cancellation)


                                    do!
                                        waitForFocusedSession
                                            presentation
                                            "Selected Session is unavailable"
                                            cancellation

                                    presentation.Push "\r"
                                    do! Task.Delay(100, cancellation)

                                    Expect.isEmpty
                                        (selected.ToArray())
                                        "Enter on the disabled row cannot select another Session"

                                    presentation.Push "\u001b[B"
                                    do! waitForFocusedSession presentation "Project A" cancellation
                                    presentation.Push "\r"
                                    do! Task.Delay(100, cancellation)

                                    return
                                        Expect.equal
                                            (selected.ToArray())
                                            [| "session-a" |]
                                            "moving to a live Session enables its action"
                                })

                    } ] ]
