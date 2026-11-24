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
open Galatea.App.ClientPresentationFixture
open Galatea.Terminal

let rec private pageActions =
    function
    | ClientAction.PanelGesture(_, actions) -> actions |> List.collect pageActions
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
      stepping = state = SessionRunState.Running
      binding =
        { provider = None
          model = "test"
          reasoning_effort = None
          workdir = (absolutePath "/project")
          tools = []
          permission_mode = SessionPermissionMode.Ask }
      question = None
      root = id
      profile = None
      workspace_write = None
      head = None
      budget_limit = None
      instance = "fixture"
      tokens_charged = 0L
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
                ClientPanel.create
                    initial.selected
                    (PanelState.Sessions
                        { SessionBrowserState.Empty with
                            page = Some("", panelResponse entries) })

            { initial with panel = Some panel }

        let mutable invalidate = ignore

        let actions =
            { dispatch =
                (fun action ->
                    let next, _ = ClientTransition.update (ClientEvent.Act action) state

                    if next.selected <> state.selected then
                        selected.Enqueue next.selected

                    state <- next
                    invalidate ())
              palette = TerminalTheme.createForBackground None }

        let panels = actions
        let presentation = TestPresentation(100, 20)
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

        let app, running =
            startView
                presentation
                (fun () ->
                    if state.panel.IsSome then
                        ClientPresentationFixture.renderPanels panels state 68 18
                    else
                        Ui.empty)
                cancellation.Token

        invalidate <- app.Invalidate

        let updateRows nextEntries =
            task {
                state <-
                    state
                    |> ClientPanels.update (fun panel ->
                        { ClientPanel.acceptSessions SessionsQuery.empty (panelResponse nextEntries) panel with
                            request = None })

                app.Invalidate()
                return! Task.Delay(50, cancellation.Token)
            }

        let updateStatus request notice =
            task {
                state <-
                    ClientPanels.update
                        (fun panel ->
                            { panel with
                                request = request
                                notice = notice })
                        state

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
                        |> ClientPresentationFixture.initialize 100 24

                    let reader =
                        TranscriptState().SetEntries
                            [ { id = "reply"
                                kind = TranscriptKind.AssistantMessage
                                summary = TranscriptSummary.plain ""
                                text = "A completed reply."
                                state = ItemState.Complete
                                complete = true
                                expanded = true } ]

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    readers =
                                        initial.interaction.readers
                                            .Add(ReaderKey.Conversation "draft", reader)
                                            .Add((ReaderKey.Panel("draft", PanelKind.Item, None)), reader) } }

                    let bounds key =
                        match key with
                        | "conversation" ->
                            Some
                                { X = 1
                                  Y = 1
                                  Width = 98
                                  Height = 18 }
                        | "item:display" ->
                            Some
                                { X = 51
                                  Y = 3
                                  Width = 47
                                  Height = 15 }
                        | _ -> None

                    let prepared =
                        ClientPresentation.prepareReaderLayouts
                            (ConversationView.transcriptHeight false)
                            (initial.interaction.readers |> Map.keys)
                            bounds
                            initial

                    let conversation = prepared.interaction.readers[ReaderKey.Conversation "draft"]

                    let item =
                        prepared.interaction.readers[(ReaderKey.Panel("draft", PanelKind.Item, None))]

                    let repeated =
                        ClientPresentation.prepareReaderLayouts
                            (ConversationView.transcriptHeight false)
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
                        (obj.ReferenceEquals(item.Rows[0], (item.Layout(47, 15)).Rows[0]))
                        "item drawing reuses completed rows at the arranged width"

                    let updated = ClientPresentationFixture.initialize 100 24 prepared

                    Expect.isTrue
                        (obj.ReferenceEquals(
                            item.Rows[0],
                            updated.interaction.readers[(ReaderKey.Panel("draft", PanelKind.Item, None))].Rows[0]
                        ))
                        "source reconciliation retains the prepared cache"
                testCase "rendering panels keeps the client snapshot and emits no interaction actions"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"
                    let mutable dispatched = []

                    let actions =
                        { dispatch = (fun action -> dispatched <- action :: dispatched)
                          palette = TerminalTheme.createForBackground None }

                    let panels = actions

                    for name in
                        [ PanelKind.Sessions
                          PanelKind.Search
                          PanelKind.Reference
                          PanelKind.Settings
                          PanelKind.Help ] do
                        let snapshot =
                            { initial with
                                panel =
                                    Some(
                                        ClientPanel.create initial.selected ((PanelState.tryCreate name |> Option.get))
                                    ) }

                        ClientPresentationFixture.renderPanels panels snapshot 80 20 |> ignore
                        ClientPresentationFixture.renderPanels panels snapshot 30 8 |> ignore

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
                        (ClientTransition.update)
                            (ClientEvent.Act(ClientAction.SetEditor((EditorKey.Message "draft"), editor)))
                            initial

                    let switched, _ =
                        (ClientTransition.update) (ClientEvent.Act(ClientAction.NewSession "other")) saved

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

                    let live =
                        { ClientState.create (absolutePath "/project") "draft" with
                            sessions =
                                Map.ofList
                                    [ "child-a",
                                      { snapshot "child-a" SessionRunState.Waiting with
                                          parent = Some "root-a" } ]
                            records =
                                Map.ofList
                                    [ "child-a",
                                      SessionRecords.addTasks
                                          [ HistoryResponseFixtures.task
                                                "child-a"
                                                "call-a"
                                                "call-a"
                                                "shell"
                                                TaskRunState.Waiting ]
                                          SessionRecords.empty ] }

                    let updated = SessionListPresentation.rows live loaded (Set.singleton "root-a")

                    Expect.equal
                        (updated |> List.map _.id)
                        [ "root-b"; "root-c"; "root-a"; "child-a" ]
                        "live activity revises labels without moving rows during browsing"

                    Expect.stringContains updated[3].label "Needs resolution: shell" "live Call names the activity"

                    let collapsed = SessionListPresentation.rows live loaded Set.empty
                    Expect.equal (collapsed |> List.map _.id) [ "root-b"; "root-c"; "root-a" ] "collapse hides child"
                    Expect.stringStarts collapsed[2].label "▸ Project A" "parent shows collapsed state"

                    Expect.stringStarts updated[2].label "▾ Project A" "parent shows expanded state"

                    Expect.stringStarts updated[3].label " ╰─ New session" "live snapshot overrides the loaded title"

                testCase "host text search matches a directory before paging"
                <| fun () ->
                    let row id directory : Galatea.App.Backend.SessionRow =
                        let stored = item id None "Untitled" "Idle" 2 1L

                        { snapshot =
                            { stored.snapshot with
                                binding =
                                    { stored.snapshot.binding with
                                        workdir = absolutePath directory } }
                          activity = stored.activity
                          priority = stored.priority
                          lastActivity = stored.last_activity
                          closed = false }

                    let rows = [ row "first" "/project/other"; row "second" "/project/wanted" ]

                    match
                        Galatea.App.Backend.Listing.page
                            { SessionsQuery.empty with
                                query = Some "WANTED"
                                page_size = Some 1 }
                            rows
                    with
                    | Ok page ->
                        Expect.equal
                            (page.entries |> List.map (fun entry -> entry.snapshot.session))
                            [ "second" ]
                            "directory search finds a later row"

                        Expect.isNone page.cursor "the unmatched row does not count toward paging"
                    | Error reason -> failtest reason

                testCase "pagination intent is preserved until a correlated response arrives"
                <| fun () ->
                    let opened, _ =
                        (ClientTransition.update)
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Sessions))
                            (ClientState.create (absolutePath "/project") "draft")

                    let firstId = opened.panel.Value.request.Value

                    let first =
                        { panelResponse [ item "one" None "One" "Idle" 2 1L ] with
                            cursor = Some "next" }

                    let loaded, _ =
                        (ClientTransition.update) (ClientEvent.Received(Notification.Sessions(firstId, first))) opened

                    Expect.equal loaded.panel.Value.sessionRows.Count 1 "first page is reconciled"

                    let request = ClientAction.SearchSessions(Some "next")

                    let pending, _ = (ClientTransition.update) (ClientEvent.Act request) loaded
                    let secondId = pending.panel.Value.request.Value
                    let second = panelResponse [ item "two" None "Two" "Idle" 2 2L ]

                    let appended, _ =
                        (ClientTransition.update)
                            (ClientEvent.Received(Notification.Sessions(secondId, second)))
                            pending

                    Expect.equal
                        (appended.panel.Value.sessionRows |> Map.toList |> List.map fst)
                        [ "one"; "two" ]
                        "second page joins first"

                    let duplicate, _ =
                        (ClientTransition.update)
                            (ClientEvent.Received(Notification.Sessions(secondId, second)))
                            appended

                    Expect.equal duplicate.panel appended.panel "duplicate reply is inert"

                    let covered, _ =
                        ClientTransition.update (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status)) appended

                    let returned, _ =
                        ClientTransition.update (ClientEvent.Act ClientAction.ClosePanel) covered

                    Expect.equal returned.panel.Value.sessionRows.Count 2 "Back retains both Session pages"

                testCase "late Session page stays with its original selector"
                <| fun () ->
                    let opened, _ =
                        (ClientTransition.update)
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Sessions))
                            (ClientState.create (absolutePath "/project") "a")

                    let requestId = opened.panel.Value.request.Value

                    let switched, _ =
                        (ClientTransition.update) (ClientEvent.Act(ClientAction.NewSession "b")) opened

                    let response = panelResponse [ item "old" None "Old" "Idle" 2 1L ]

                    let received, _ =
                        (ClientTransition.update)
                            (ClientEvent.Received(Notification.Sessions(requestId, response)))
                            switched

                    Expect.equal received.selected "b" "late query does not change selection"

                    Expect.isNone received.panel "late query does not open a panel"

                    Expect.isEmpty received.coveredPanels "late query does not enter B's panel cache" ]
          testList
              "integration"
              [ testCaseTask "following up from a closed child opens the parent and appends to its draft"
                <| fun () ->
                    task {
                        let workdir = absolutePath "/project"
                        let parent = snapshot "parent" SessionRunState.Idle

                        let child =
                            { snapshot "child" SessionRunState.Closed with
                                parent = Some parent.session
                                root = parent.session }

                        let update action state =
                            ClientTransition.update (ClientEvent.Act action) state |> fst

                        let initial = ClientState.create workdir child.session

                        let childView =
                            { initial.conversations[child.session] with
                                session = Some child.session }

                        let mutable state =
                            { initial with
                                conversations = initial.conversations.Add(child.session, childView)
                                sessions = Map.ofList [ parent.session, parent; child.session, child ] }
                            |> update (
                                ClientAction.SetEditor(EditorKey.Message parent.session, TextEditor "Parent draft. ")
                            )
                            |> update (ClientAction.OpenPanel PanelKind.Sessions)

                        let mutable invalidate = ignore

                        let inputs: TerminalClientView.FrameInputs =
                            { columns = 100
                              lines = 24
                              palette = TerminalTheme.createForBackground None
                              pulse = 0
                              dispatch =
                                fun action ->
                                    state <- update action state
                                    invalidate ()
                              copy = ignore
                              currentReader = fun key -> state.interaction.reader key
                              prepareReader = fun _ _ -> ()
                              renderAvatar = None }

                        let presentation = TestPresentation(100, 24)
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let app, running =
                            startView presentation (fun () -> TerminalClientView.render inputs state) cancellation.Token

                        invalidate <- app.Invalidate

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let! button =
                                            presentation.WaitForBounds(
                                                "sessions:button:follow-up-parent",
                                                cancellation.Token
                                            )

                                        presentation.Push(
                                            sprintf
                                                "\u001b[<0;%d;%dM\u001b[<0;%d;%dm"
                                                (button.X + 1)
                                                (button.Y + 1)
                                                (button.X + 1)
                                                (button.Y + 1)
                                        )

                                        do!
                                            presentation.WaitFor(
                                                "Parent draft. Regarding child Session child:",
                                                cancellation.Token
                                            )

                                        Expect.equal state.selected parent.session "the parent is selected"
                                        Expect.isNone state.panel "the Sessions panel is closed"
                                    })
                                (fun () -> stopView app running)
                    }
                testCaseTask "rename panel accepts a Unicode title through its editor"
                <| fun () ->
                    task {
                        let titles = ConcurrentQueue<string>()

                        let bound, _ =
                            (ClientTransition.update)
                                (ClientEvent.Received(
                                    Notification.Session
                                        { snapshot "s" SessionRunState.Idle with
                                            selector = "draft" }
                                ))
                                (ClientState.create (absolutePath "/project") "draft")

                        let opened, _ =
                            (ClientTransition.update) (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Rename)) bound

                        let mutable state = opened
                        let mutable invalidate = ignore

                        let actions =
                            { dispatch =
                                (fun action ->
                                    let next, effects = ClientTransition.update (ClientEvent.Act action) state

                                    for effect in effects do
                                        match effect with
                                        | ClientEffect.Send(Request.Rename(_, request)) -> titles.Enqueue request.title
                                        | _ -> ()

                                    state <- next
                                    invalidate ())
                              palette = TerminalTheme.createForBackground None }

                        let panels = actions
                        let presentation = TestPresentation(100, 20)
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let app, running =
                            startView
                                presentation
                                (fun () -> ClientPresentationFixture.renderPanels panels state 68 18)
                                cancellation.Token

                        invalidate <- app.Invalidate

                        do!
                            (Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! presentation.WaitFor("╭─ Title ─", cancellation.Token)

                                        let isEditor () =
                                            presentation.FocusedNode
                                            |> Option.exists (fun node -> node.MetricName = "rename:entry:title")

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
                                                (fun () -> titles.ToArray() |> Array.contains "新标题"),
                                                TimeSpan.FromSeconds 5.
                                            )

                                        return Expect.isTrue (awaited2) "Enter submits title"
                                    })
                                (fun () -> task { return! stopView app running }))
                    }

                testCaseTask "Resume rows show concise excerpts and filter the loaded results"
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
                                    do! presentation.WaitFor("compare retry behavior", cancellation)
                                    do! presentation.TabToMetric("sessions:entry:session-query", cancellation)

                                    for query in [ "shared"; "PROJECT"; "second"; "retry" ] do
                                        presentation.Push("\u0001\u000b" + query)
                                        do! presentation.WaitForEditorCursor(query.Length, cancellation)
                                        do! presentation.WaitFor("compare retry behavior", cancellation)

                                        if query = "shared" || query = "PROJECT" then
                                            do! presentation.WaitFor("investigate startup timing", cancellation)
                                        else
                                            do! presentation.WaitForAbsent("investigate startup timing", cancellation)

                                    presentation.Push("\u0001\u000bmissing")
                                    do! presentation.WaitFor("No matching Sessions.", cancellation)
                                    presentation.Push("\u0001\u000b")
                                    do! presentation.WaitFor("investigate startup timing", cancellation)
                                    presentation.Resize(40, 12)
                                    do! focusSessionList presentation cancellation
                                    do! waitForFocusedSession presentation "Shared work" cancellation

                                    let listBounds = presentation.Bounds "sessions:list" |> Option.get

                                    Expect.isGreaterThanOrEqual
                                        listBounds.Height
                                        4
                                        "the narrow list keeps room for navigation"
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
                                              node.MetricName = "sessions:button:toggle-children")
                                          |> not
                                          && observations < 10 do
                                        presentation.Push "\t"
                                        do! Task.Delay(40, cancellation)
                                        observations <- observations + 1

                                    Expect.equal
                                        (presentation.FocusedNode |> Option.map _.MetricName)
                                        (Some "sessions:button:toggle-children")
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
