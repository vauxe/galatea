module Galatea.App.SessionListPanelTests

open System
open System.Text.Json
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.App.Transport
open Galatea.App.TerminalInteractionTests
open Galatea.Tui
open Galatea.App.ClientPresentationFixture
open Galatea.Terminal

let rec private pageActions =
    function
    | ClientAction.PanelGesture(_, actions) -> actions |> List.collect pageActions
    | action -> [ action ]

let private item id (parent: string option) selector activity priority lastActivity =
    TestJson.element (
        TestJson.objectValue
            [
                "session", box (id)
                "parent", box (parent)
                "selector", box (selector)
                "title", box (selector)
                "preview", box ("")
                "state", box ("idle")
                "activity", box (activity)
                "priority", box (priority)
                "last_activity", box (lastActivity)
                "workspace", box (WorkspaceSnapshot.Dir((absolutePath "/project"), SnapshotAccess.ReadWrite))
            ]
    )

    |> QueryResponseFixtures.entry

let private snapshot id state =
    {
        group_id = None
        session = id
        selector = id
        title = None
        preview = ""
        parent = None
        state = state
        stepping = state = SessionRunState.Running
        binding =
            {
                provider = None
                model = "test"
                reasoning_effort = None
                tools = []
                permission_mode = SessionPermissionMode.Ask
            }
        todos = None
        question = None
        root = id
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

let private panelResponse entries = SessionPage.create entries None

let private loadedChildHub () =
    let update event state =
        ClientTransition.update 0L event state |> fst

    let initial = ClientState.create (absolutePath "/project") "draft"
    let hub = initial |> update (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Hub))
    let child = item "child" (Some "parent") "Child" "Idle" 2 0L
    let parent = item "parent" None "Parent" "Idle" 2 0L

    hub
    |> update (
        ClientEvent.Received(
            ServerFrame.Reply(
                (PanelRouter.activeRequest hub hub.panel.Value).Value,
                HostReply.Sessions(panelResponse [ child ])
            )
        )
    )
    |> update (ClientEvent.Received(ServerFrame.Event(HostEvent.SummaryUpdated parent)))

let private withSessionPanel entries check =
    task {
        let selected = ConcurrentQueue<string>()

        let mutable state =
            let initial = ClientState.create (absolutePath "/project") "draft"

            let panel =
                ClientPanel.create
                    (PanelId 0L)
                    initial.selected
                    (PanelPage.Hub
                        { HubModel.Empty with
                            page = Some("", (HubPage.create (HubModel.orderedIds entries) (None)))
                        })

            { initial with
                panelStack = PanelStack.show (panel, [])
                sessions = QueryResponseFixtures.listed entries
            }


        let actions =
            {
                dispatch =
                    (fun action ->
                        let next, _ = ClientTransition.update 0L (ClientEvent.Act action) state

                        if next.selected <> state.selected then
                            selected.Enqueue next.selected

                        state <- next)
                palette = TerminalTheme.createForBackground None
            }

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


        let updateRows nextEntries =
            app.Post(fun () ->
                state <-
                    { state with
                        sessions = QueryResponseFixtures.listed nextEntries
                    }
                    |> ClientConfigTestFixture.settlePanelRequests
                    |> PanelRouter.update (
                        ClientPanel.updateSessions (
                            HubModel.accept
                                SessionsQuery.empty
                                (panelResponse nextEntries)
                                (QueryResponseFixtures.listed nextEntries)
                        )
                    ))

        let updateStatus request notice =
            app.Post(fun () ->
                let next = ClientConfigTestFixture.settlePanelRequests state

                let next =
                    match request with
                    | Some id ->
                        ClientState.sendPanelRequest
                            RequestContext.Default
                            (Request.Sessions(id, SessionsQuery.empty))
                            next
                        |> fst
                    | None -> next

                state <- PanelRouter.update (fun panel -> { panel with notice = notice }) next)

        use _viewLifetime =
            { new IAsyncDisposable with
                member _.DisposeAsync() = ValueTask(stopView app running :> Task)
            }

        try
            match entries with
            | first :: _ -> do! presentation.WaitFor(first.snapshot.selector, cancellation.Token)
            | [] -> do! presentation.WaitFor("No matching sessions.", cancellation.Token)

            return! check presentation selected updateRows updateStatus cancellation.Token
        finally
            ()
    }

let private focusSessionList (presentation: TestPresentation) (cancellation: CancellationToken) =
    presentation.TabToMetric("hub:list", cancellation)

let private waitForFocusedSession (presentation: TestPresentation) (shown: string) (cancellation: CancellationToken) =
    task {
        while presentation.FocusedListItem
              |> Option.exists (fun row -> row.Contains(shown, StringComparison.Ordinal))
              |> not do
            do! Task.Delay(10, cancellation)
    }

let private waitForSelection (selected: ConcurrentQueue<string>) (cancellation: CancellationToken) =
    task {
        while selected.IsEmpty do
            do! Task.Delay(10, cancellation)
    }

let private hubRows = HubRows.rows (TerminalTheme.createForBackground None) 110

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "prepared reading canvases reuse completed rows at their actual widths"
                <| fun () ->
                    let initial =
                        ClientState.create (absolutePath "/project") "draft"
                        |> ClientPresentationFixture.initialize 100 24
                        |> PanelRouter.openPanel (
                            PanelPage.Item(ItemPanelState.init ItemMode.Diagnostics ItemInspectionState.empty)
                        )

                    let panel = initial.panel.Value

                    let itemKey = ReaderKey.Panel(panel.scope, panel.owner, ReaderSlot.Body)

                    let reader =
                        TranscriptState().SetEntries
                            [
                                {
                                    id = "reply"
                                    kind = TranscriptKind.AssistantMessage
                                    summary = TranscriptSummary.plain ""
                                    text = "A completed reply."
                                    readFailed = false
                                    state = ItemState.Complete
                                    complete = true
                                    expanded = true
                                }
                            ]

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    readers =
                                        initial.interaction.readers
                                            .Add(ReaderKey.Conversation "draft", reader)
                                            .Add(itemKey, reader)
                                }
                        }

                    let bounds key =
                        match key with
                        | "conversation" ->
                            Some
                                {
                                    X = 1
                                    Y = 1
                                    Width = 98
                                    Height = 18
                                }
                        | key when key = panel.ControlKey "reader-body" ->
                            Some
                                {
                                    X = 51
                                    Y = 3
                                    Width = 47
                                    Height = 15
                                }
                        | _ -> None

                    let prepared =
                        ClientPresentation.prepareReaderLayouts
                            (fun bounds reader -> reader.Layout(bounds.Width, bounds.Height))
                            (initial.interaction.readers |> Map.keys)
                            bounds
                            initial

                    let conversation = prepared.interaction.readers[ReaderKey.Conversation "draft"]

                    let item = prepared.interaction.readers[itemKey]

                    let repeated =
                        ClientPresentation.prepareReaderLayouts
                            (fun bounds reader -> reader.Layout(bounds.Width, bounds.Height))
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
                        (obj.ReferenceEquals(item.Rows[0], updated.interaction.readers[itemKey].Rows[0]))
                        "source reconciliation retains the prepared cache"
                testCase "rendering panels keeps the client snapshot and emits no interaction actions"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"

                    let reader =
                        TranscriptState()
                            .SetEntries(
                                [
                                    {
                                        id = "reply"
                                        kind = TranscriptKind.AssistantMessage
                                        summary = TranscriptSummary.plain ""
                                        text = "First line\nSecond line\nThird line"
                                        readFailed = false
                                        state = ItemState.Complete
                                        complete = true
                                        expanded = true
                                    }
                                ]
                            )
                            .Layout(20, 2)
                            .Scroll(-1)
                            .BeginSelection({ entryId = "reply"; offset = 0 })
                            .ExtendSelection({ entryId = "reply"; offset = 5 })

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    editors =
                                        Map.ofList
                                            [
                                                EditorKey.Message "draft",
                                                (TextEditor "draft text").MoveDocumentStart().MoveDocumentEnd(true)
                                            ]
                                    readers = Map.ofList [ ReaderKey.Conversation "draft", reader ]
                                }
                        }

                    let interactionValues (interaction: TerminalInteractionState) =
                        let editors =
                            interaction.editors
                            |> Map.map (fun _ editor -> editor.Text, editor.Cursor, editor.Anchor)

                        let readers =
                            interaction.readers
                            |> Map.map (fun _ reader ->
                                reader.Top, reader.HorizontalOffset, reader.Follow, reader.Cursor, reader.Selection)

                        editors, readers, interaction.terminal

                    let before = interactionValues initial.interaction
                    let mutable dispatched = []

                    let panels =
                        {
                            dispatch = (fun action -> dispatched <- action :: dispatched)
                            palette = TerminalTheme.createForBackground None
                        }

                    for name in
                        [
                            PanelKind.Hub
                            PanelKind.Search
                            PanelKind.Rewind
                            PanelKind.Settings
                            PanelKind.Close
                        ] do
                        let snapshot =
                            { initial with
                                panelStack =
                                    PanelStack.show (
                                        ClientPanel.create
                                            (PanelId 0L)
                                            initial.selected
                                            (PanelRouter.tryCreate name "" |> Option.get),
                                        initial.coveredPanels
                                    )
                            }

                        for width, height in [ 80, 20; 30, 8 ] do
                            let element = ClientPresentationFixture.renderPanels panels snapshot width height

                            let bounds =
                                { Rect.Empty with
                                    Width = width
                                    Height = height
                                }

                            let terminal = snapshot.interaction.terminal
                            let tree = UiLayout.arrange terminal.View terminal.FocusedKey element bounds bounds
                            let cells = CellBuffer(width, height)
                            let theme = TerminalTheme.theme panels.palette

                            UiDraw.draw
                                theme
                                (UiPrepare.update terminal.View tree)
                                terminal.FocusedKey
                                (HashSet<Arranged>(HashIdentity.Reference))
                                ValueNone
                                theme.Text
                                cells
                                tree
                            |> ignore

                            Expect.equal
                                (interactionValues snapshot.interaction)
                                before
                                $"Rendering {name} at %d{width}x%d{height} preserves interaction state"

                    Expect.isEmpty dispatched "rendering never performs an interaction transition"
                testCase "editor and reader snapshots remain owned by their original session"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "draft"
                    let editor = (TextEditor "draft").Insert " text"

                    let saved, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.SetEditor((EditorKey.Message "draft"), editor)))
                            initial

                    let switched, _ =
                        (ClientTransition.update 0L) (ClientEvent.Act(ClientAction.NewSession "other")) saved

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
                        [
                            TestJson.element (
                                TestJson.objectValue
                                    [
                                        "session", box ("one")
                                        "selector", box ("random-one")
                                        "title", box ("会议计划")
                                        "preview", box ("Other")
                                        "parent", box (None: string option)
                                        "activity", box ("Idle")
                                        "priority", box (2)
                                        "last_activity", box (3L)
                                        "workspace",
                                        box (WorkspaceSnapshot.Dir((absolutePath "/project"), SnapshotAccess.ReadWrite))
                                    ]
                            )
                            TestJson.element (
                                TestJson.objectValue
                                    [
                                        "session", box ("two")
                                        "selector", box ("random-two")
                                        "title", box ("")
                                        "preview", box ("Inspect the logs")
                                        "parent", box (None: string option)
                                        "activity", box ("Idle")
                                        "priority", box (2)
                                        "last_activity", box (2L)
                                        "workspace",
                                        box (WorkspaceSnapshot.Dir((absolutePath "/project"), SnapshotAccess.ReadWrite))
                                    ]
                            )
                            TestJson.element (
                                TestJson.objectValue
                                    [
                                        "session", box ("three")
                                        "selector", box ("random-three")
                                        "title", box ("")
                                        "preview", box ("")
                                        "parent", box (None: string option)
                                        "activity", box ("Idle")
                                        "priority", box (2)
                                        "last_activity", box (1L)
                                        "workspace",
                                        box (WorkspaceSnapshot.Dir((absolutePath "/project"), SnapshotAccess.ReadWrite))
                                    ]
                            )
                        ]
                        |> List.map QueryResponseFixtures.entry

                    let rows = hubRows entries Set.empty

                    Expect.equal (rows |> List.map _.id) [ "one"; "two"; "three" ] "IDs remain routing keys"
                    Expect.stringContains rows[0].label "会议计划" "title wins"
                    Expect.stringContains rows[1].label "Inspect the logs" "preview fallback"
                    Expect.stringContains rows[2].label "New session" "generic fallback"

                    Expect.isFalse
                        (rows |> List.exists (fun row -> row.label.Contains "random-"))
                        "selectors are hidden"

                    let index = QueryResponseFixtures.listed entries

                    let page =
                        HubModel.accept SessionsQuery.empty (SessionPage.create entries None) index HubModel.Empty

                    let previous = entries.Head

                    let updated =
                        index.list
                            { previous with
                                snapshot =
                                    { previous.snapshot with
                                        title = Some "新标题"
                                    }
                            }

                    let refreshed = hubRows (HubModel.rows updated page) Set.empty
                    Expect.stringContains refreshed[0].label "新标题" "live Session update overrides loaded panel row"

                testCase "wide Hub rows preserve long session metadata and use semantic tones"
                <| fun () ->
                    let palette = TerminalTheme.createForBackground None
                    let title = "A conversation title that exceeds thirty-six columns"
                    let preview = "A long session excerpt that comfortably exceeds forty columns"
                    let directory = absolutePath "/project/a-workspace-directory-with-a-very-long-name"
                    let row = item "wide" None title "Needs response" 0 10L

                    let row =
                        { row with
                            snapshot =
                                { row.snapshot with
                                    preview = preview
                                    state = SessionRunState.Waiting
                                    workspace = WorkspaceSnapshot.Dir(directory, SnapshotAccess.ReadWrite)
                                }
                        }

                    let wide = HubRows.rows palette 200 [ row ] Set.empty |> List.exactlyOne
                    let narrow = HubRows.rows palette 66 [ row ] Set.empty |> List.exactlyOne

                    for text in [ title; directory; preview ] do
                        Expect.stringContains wide.label text "the whole label fits at wide width"

                    Expect.isLessThanOrEqual
                        (TextWidth.measure narrow.label)
                        64
                        "keeps within the narrow list after the selection marker"

                    let tone row (text: string) color =
                        Expect.exists
                            row.ranges
                            (fun (start, length, style) ->
                                row.label.Substring(start, length).Contains(text, StringComparison.Ordinal)
                                && style = ListRangeStyle.Styled(Style.foreground color))
                            $"style for {text}"

                    tone wide "Needs response" palette.Attention
                    tone wide directory palette.Muted
                    tone wide preview palette.Muted

                    let worktree =
                        { row with
                            activity = "Running"
                            snapshot =
                                { row.snapshot with
                                    state = SessionRunState.Running
                                    workspace =
                                        WorkspaceSnapshot.Worktree(
                                            directory,
                                            "checkout",
                                            directory,
                                            "main",
                                            SnapshotWorktreeState.Active,
                                            Some preview,
                                            SnapshotAccess.ReadWrite
                                        )
                                }
                        }

                    let running = HubRows.rows palette 230 [ worktree ] Set.empty |> List.exactlyOne
                    tone running "Running" palette.Accent
                    tone running "Worktree" palette.Accent

                    let tight entry budget =
                        let status = " · " + entry.activity
                        let width = 4 + TextWidth.measure status + 2 * budget
                        let rendered = HubRows.rows palette width [ entry ] Set.empty |> List.exactlyOne

                        let metadataStart =
                            rendered.label.IndexOf(status, StringComparison.Ordinal) + status.Length

                        Expect.isLessThanOrEqual (TextWidth.measure rendered.label) (width - 2) "no row overflow"
                        rendered, metadataStart

                    for budget in 6..7 do
                        let rendered, start = tight row budget

                        Expect.stringStarts
                            (rendered.label.Substring start)
                            " · …/"
                            "the directory precedes the excerpt"

                    for budget in 6..11 do
                        let rendered, start = tight worktree budget

                        Expect.exists
                            rendered.ranges
                            (fun (offset, _, style) ->
                                offset = start && style = ListRangeStyle.Styled(Style.foreground palette.Accent))
                            "the Worktree label precedes its detail and excerpt"

                    let state = ClientPanelTestFixture.groups ()
                    let _, tree = ClientPanelTestFixture.frame 150 40 ignore state

                    match
                        (ClientPanelTestFixture.find (ClientPanelTestFixture.main PanelKind.Hub) tree).Element.Node
                    with
                    | ListBox spec ->
                        let label = ClientPanelTestFixture.group.title

                        let index =
                            spec.Items
                            |> Seq.findIndex (fun item -> item.StartsWith(label, StringComparison.Ordinal))

                        Expect.exists
                            spec.StyledRanges[index]
                            (fun (start, _, style) ->
                                start = label.Length
                                && style = ListRangeStyle.Styled(Style.foreground palette.Muted))
                            "group member counts use the muted suffix after the primary title"
                    | _ -> failtest "Expected the Hub list"

                testCase "rows keep children nested and promote live attention"
                <| fun () ->
                    let loaded =
                        [
                            item "root-a" None "Project A" "Idle" 2 10L
                            item "child-a" (Some "root-a") "Inspect" "Idle" 2 9L
                            item "root-b" None "Project B" "Ready to respond" 1 20L
                            item "root-c" None "Project C" "Idle" 2 30L
                        ]

                    let index = QueryResponseFixtures.listed loaded

                    let page =
                        HubModel.accept SessionsQuery.empty (SessionPage.create loaded None) index HubModel.Empty

                    let rows = HubModel.rows index page
                    let initial = hubRows rows Set.empty

                    Expect.equal
                        (initial |> List.map _.id)
                        [ "root-b"; "root-c"; "root-a" ]
                        "backend priority and recency order roots with children hidden by default"

                    Expect.stringStarts initial[2].label "▸ Project A" "a parent offers a disclosure"

                    let expanded = hubRows rows (Set.singleton "root-a")

                    Expect.equal
                        (expanded |> List.map _.id)
                        [ "root-b"; "root-c"; "root-a"; "child-a" ]
                        "explicit disclosure reveals the child under its parent"

                    Expect.stringStarts expanded[3].label " ╰─ Inspect" "child label shows nesting"

                    let child = loaded[1]

                    let live =
                        index.list
                            { child with
                                snapshot =
                                    { child.snapshot with
                                        title = None
                                        state = SessionRunState.Waiting
                                    }
                                priority = 0L
                                activity = "Needs resolution: shell"
                            }

                    let updated = hubRows (HubModel.rows live page) (Set.singleton "root-a")

                    Expect.equal
                        (updated |> List.map _.id)
                        [ "root-b"; "root-c"; "root-a"; "child-a" ]
                        "live activity revises labels without moving rows during browsing"

                    Expect.stringContains updated[3].label "Needs resolution: shell" "live Call names the activity"

                    let collapsed = hubRows (HubModel.rows live page) Set.empty
                    Expect.equal (collapsed |> List.map _.id) [ "root-b"; "root-c"; "root-a" ] "collapse hides child"
                    Expect.stringStarts collapsed[2].label "▸ Project A" "parent shows collapsed state"

                    Expect.stringStarts updated[2].label "▾ Project A" "parent shows expanded state"

                    Expect.stringStarts updated[3].label " ╰─ New session" "live snapshot overrides the loaded title"

                testCase "an oversized single row advances its cursor and preserves server search membership"
                <| fun () ->
                    let query =
                        { SessionsQuery.empty with
                            query = Some "needle"
                        }

                    let row id path : SessionListEntry =
                        {
                            snapshot =
                                { QueryResponseFixtures.snapshot id with
                                    title = Some(String('x', 600) + "needle")
                                    workspace = WorkspaceSnapshot.Dir(path, SnapshotAccess.ReadWrite)
                                }
                                |> SessionSummary.ofDetail
                            priority = 1L
                            activity = ""
                            last_activity = 0L
                        }

                    let rows = [ row "a" (String('<', 180000)); row "b" "/project" ]

                    let first = Galatea.App.Backend.Listing.finish ([ rows.Head ], rows.Length)

                    Expect.isLessThan
                        (System.Text.Encoding.UTF8.GetByteCount(
                            Protocol.encode (ServerFrame.Reply("id", HostReply.Sessions(first)))
                        ))
                        ClientLimits.maxObjectUtf8Bytes
                        "full wire frame fits"

                    let entry = List.exactlyOne first.entries
                    Expect.equal entry.snapshot.workspace WorkspaceSnapshot.None "an abbreviated path cannot be applied"

                    let hub =
                        HubModel.accept
                            query
                            first
                            (QueryResponseFixtures.listed first.entries)
                            { HubModel.Empty with
                                filter = TextEditor "needle"
                            }

                    Expect.isTrue
                        (HubActions.canOpenSession "a" (QueryResponseFixtures.listed first.entries) hub)
                        "server hit beyond title preview remains selectable"

                    Expect.isTrue (HubModel.needsRefresh entry hub) "summary changes re-run the server filter"
                    Expect.isSome first.cursor "oversized row advances"
                    Expect.equal first.cursor (Some "1:0:a") "the cursor belongs to the oversized row"

                testCase "list pages bound titles and exclude todos while retaining byte-budget and cursor guarantees"
                <| fun () ->
                    let todos =
                        List.replicate
                            12
                            {
                                title = String('<', 200)
                                status = Galatea.Protocol.TodoStatus.Pending
                            }

                    let title = Some(String('<', 1_048_576))
                    let ids = [ for index in 1..100 -> $"session-%03d{index}" ]

                    let row id : SessionListEntry =
                        {
                            snapshot =
                                { snapshot id SessionRunState.Idle with
                                    todos = Some todos
                                    title = title
                                    workspace = WorkspaceSnapshot.Dir(String('x', 13000), SnapshotAccess.ReadWrite)
                                }
                                |> SessionSummary.ofDetail
                            activity = "Idle"
                            priority = 2L
                            last_activity = 1L
                        }

                    let rows = ids |> List.map row

                    let read cursor =
                        let remaining =
                            match cursor with
                            | None -> rows
                            | Some key ->
                                rows
                                |> List.skipWhile (fun row -> Some("2:1:" + row.snapshot.session) <> Some key)
                                |> List.tail

                        let page = Galatea.App.Backend.Listing.finish (remaining, remaining.Length)

                        Expect.isNonEmpty page.entries "every cursor makes progress"
                        let ordinary = SessionPage.create page.entries page.cursor

                        let reply p =
                            ServerFrame.Reply("req", HostReply.Sessions(p))

                        Expect.equal
                            (Protocol.encode (reply page))
                            (Protocol.encode (reply ordinary))
                            "prepared entries use the canonical JSON"

                        Expect.equal page ordinary "wire preparation preserves page equality"

                        Expect.isLessThanOrEqual
                            (TestJson.bytes page).Length
                            ClientLimits.maxReplyUtf8Bytes
                            "page fits the reply budget"

                        use document =
                            JsonDocument.Parse(
                                (NotificationLine.encode (ServerFrame.Reply("req", HostReply.Sessions(page)))).bytes
                            )

                        Expect.equal (TestJson.operation document.RootElement) "session.list" "wire reply kind"

                        for entry in page.entries do
                            Expect.equal entry.snapshot.title.Value.Length 512 "bounded title"

                        Expect.isFalse
                            (document.RootElement.GetRawText().Contains("\"todos\""))
                            "details stay out of the page"

                        page

                    let first = read None
                    Expect.isSome first.cursor "byte truncation emits a cursor even when all rows fit the count limit"

                    let rec remaining (page: SessionPage) seen =
                        let next = page.entries |> List.map _.snapshot.session
                        let seen = seen @ next

                        match page.cursor with
                        | Some cursor when seen.Length < ids.Length -> remaining (read (Some cursor)) seen
                        | Some _ -> failtest "pagination continued beyond the expected row count"
                        | None -> seen

                    Expect.sequenceEqual (remaining first []) ids "all Sessions appear once in keyset order"

                    let next = (read first.cursor).entries.Head

                    let larger =
                        SessionPage.create (first.entries @ [ next ]) (Some $"2:1:{next.snapshot.session}")

                    Expect.isGreaterThan
                        (TestJson.bytes larger).Length
                        ClientLimits.maxReplyUtf8Bytes
                        "one more row would exceed the budget"

                testCase "pagination intent is preserved until a correlated response arrives"
                <| fun () ->
                    let opened, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Hub))
                            (ClientState.create (absolutePath "/project") "draft")

                    let firstId = (PanelRouter.activeRequest opened opened.panel.Value).Value

                    let first = SessionPage.create [ item "one" None "One" "Idle" 2 1L ] (Some "next")

                    let loaded, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Reply(firstId, HostReply.Sessions(first))))
                            opened

                    Expect.equal (QueryResponseFixtures.panelRows loaded).Count 1 "first page is reconciled"

                    let request = ClientAction.SearchSessions(Some "next")

                    let pending, _ = (ClientTransition.update 0L) (ClientEvent.Act request) loaded
                    let secondId = (PanelRouter.activeRequest pending pending.panel.Value).Value
                    let second = panelResponse [ item "two" None "Two" "Idle" 2 2L ]

                    let appended, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Reply(secondId, HostReply.Sessions(second))))
                            pending

                    Expect.equal
                        ((QueryResponseFixtures.panelRows appended) |> Map.toList |> List.map fst)
                        [ "one"; "two" ]
                        "second page joins first"

                    let duplicate, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Reply(secondId, HostReply.Sessions(second))))
                            appended

                    Expect.equal duplicate.panel appended.panel "duplicate reply is inert"

                    let covered, _ =
                        ClientTransition.update 0L (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status)) appended

                    let returned, _ =
                        ClientTransition.update 0L (ClientEvent.Act ClientAction.ClosePanel) covered

                    Expect.equal (QueryResponseFixtures.panelRows returned).Count 2 "Back retains both Session pages"

                testCase "Session index retains a listed child and its parent only while referenced"
                <| fun () ->
                    let step event state =
                        ClientTransition.update 0L event state |> fst

                    let start = ClientState.create (absolutePath "/project") "draft"
                    let hub = start |> step (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Hub))
                    let child = item "child" (Some "parent") "Child" "Idle" 2 0L

                    let loaded =
                        hub
                        |> step (
                            ClientEvent.Received(
                                ServerFrame.Reply(
                                    (PanelRouter.activeRequest hub hub.panel.Value).Value,
                                    HostReply.Sessions(panelResponse [ child ])
                                )
                            )
                        )

                    let broadcast id =
                        step (
                            ClientEvent.Received(
                                ServerFrame.Event(HostEvent.SummaryUpdated(item id None id "Idle" 2 0L))
                            )
                        )

                    let updated = loaded |> broadcast "unrelated" |> broadcast "parent"

                    Expect.equal
                        (Map.keys updated.sessions.entries |> Set.ofSeq)
                        (set [ "child"; "parent" ])
                        "store only related summaries"

                    let closed = updated |> step (ClientEvent.Act ClientAction.ClosePanel)
                    Expect.isEmpty closed.sessions.entries "closing the last page releases both entries"

                testCase "Session index updates one summary with a large Status page open"
                <| fun () ->
                    let update event state =
                        ClientTransition.update 0L event state |> fst

                    let opened, effects =
                        ClientState.create (absolutePath "/project") "draft"
                        |> ClientTransition.update 0L (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status))

                    let request =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.HostStatus(id, None, None)) -> Some id
                            | _ -> None)

                    let rows =
                        List.init 3000 (fun i ->
                            let id = string i

                            {
                                session = id
                                selector = id
                                parent = Some "root"
                                title = None
                                workdir = ""
                                model = "test"
                                state = SessionRunState.Idle
                                stepping = false
                                turn_steps = 0
                                consecutive_tool_failures = 0
                                tokens_charged = 0L
                                budget_limit = None
                                last_activity = 0L
                                tasks = []
                            })

                    let status =
                        { QueryResponseFixtures.hostStatus with
                            sessions = rows
                        }

                    let loaded =
                        opened
                        |> update (ClientEvent.Received(ServerFrame.Reply(request, HostReply.HostStatus(status))))

                    let row = item "0" (Some "root") "updated" "Idle" 2 0L

                    let broadcast row =
                        ClientEvent.Received(ServerFrame.Event(HostEvent.SummaryUpdated row))

                    let known = broadcast row
                    let unrelated = broadcast (item "unrelated" None "unrelated" "Idle" 2 0L)
                    let mutable state = loaded
                    let before = GC.GetAllocatedBytesForCurrentThread()

                    for _ in 1..20 do
                        state <- state |> update known |> update unrelated

                    let allocated = GC.GetAllocatedBytesForCurrentThread() - before
                    printfn "Status: 40 summary broadcasts allocated %d bytes" allocated
                    Expect.isLessThan allocated (4L * 1024L * 1024L) $"40 broadcasts allocated {allocated} bytes"

                    Expect.isTrue
                        (obj.ReferenceEquals(loaded.panel.Value, state.panel.Value))
                        "Status panel instance is reused"

                    Expect.equal (state.sessions.row "0") (Some row) "referenced summary updated"
                    Expect.isNone (state.sessions.row "unrelated") "unrelated summary ignored"

                testCase "Session index retains a summary-only Hub selection and its known parent"
                <| fun () ->
                    let loaded = loadedChildHub ()

                    let opened, _ =
                        ClientTransition.update 0L (ClientEvent.Act(ClientAction.OpenBrowserSession "child")) loaded

                    Expect.isNone opened.panel "opening the conversation dismisses the Hub"
                    Expect.equal (ClientState.conversation opened).session (Some "child") "canonical ID bound"
                    Expect.isNone (opened.sessions.detail "child") "no detail received"

                    for id in [ "child"; "parent" ] do
                        Expect.isSome (opened.sessions.row id) $"retained summary for {id}"

                    Expect.equal (opened.sessions.entry "child").parent (Some "parent") "parent relationship retained"

                testCase "Session index waits for current connection detail after an offline Hub selection"
                <| fun () ->
                    let update event = ClientTransition.update 0L event
                    let offline, _ = loadedChildHub () |> update (ClientEvent.Disconnected "gap")

                    let selected, _ =
                        offline |> update (ClientEvent.Act(ClientAction.OpenBrowserSession "child"))

                    Expect.equal
                        (ClientState.conversation selected).session
                        (Some "child")
                        "offline selection binds the ID"

                    let connected, refresh = selected |> update ClientEvent.Reconnected
                    Expect.isNone (ClientState.desiredSubscription connected) "reconnect waits for confirmation"
                    let waiting, reads = connected |> update ClientEvent.Tick

                    let id =
                        refresh @ reads
                        |> List.pick (function
                            | ClientEffect.Send(Request.GetSession(id, "child")) -> Some id
                            | _ -> None)

                    Expect.isNone (ClientState.desiredSubscription waiting) "sending a read does not confirm it"

                    let detail =
                        { snapshot "child" SessionRunState.Idle with
                            parent = Some "parent"
                            root = "parent"
                        }

                    let confirmed, _ =
                        waiting
                        |> update (ClientEvent.Received(ServerFrame.Reply(id, HostReply.SessionDetail(detail))))

                    Expect.equal
                        (ClientState.desiredSubscription confirmed)
                        (Some "child")
                        "matching detail enables canonical subscription"

                testCase "late Session page stays with its original selector"
                <| fun () ->
                    let opened, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Hub))
                            (ClientState.create (absolutePath "/project") "a")

                    let requestId = (PanelRouter.activeRequest opened opened.panel.Value).Value

                    let switched, _ =
                        (ClientTransition.update 0L) (ClientEvent.Act(ClientAction.NewSession "b")) opened

                    let response = panelResponse [ item "old" None "Old" "Idle" 2 1L ]

                    let received, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Reply(requestId, HostReply.Sessions(response))))
                            switched

                    Expect.equal received.selected "b" "late query does not change selection"

                    Expect.isNone received.panel "late query does not open a panel"

                    Expect.isEmpty received.coveredPanels "late query does not enter B's panel cache"
            ]
        testList
            "integration"
            [
                testCaseTask "following up from a closed child opens the parent and appends to its draft"
                <| fun () ->
                    task {
                        let workdir = absolutePath "/project"
                        let parent = snapshot "parent" SessionRunState.Idle

                        let child =
                            { snapshot "child" SessionRunState.Closed with
                                parent = Some parent.session
                                root = parent.session
                            }

                        let update action state =
                            ClientTransition.update 0L (ClientEvent.Act action) state |> fst

                        let initial = ClientState.create workdir child.session

                        let childView =
                            ((initial.conversations[child.session]) |> ConversationState.bind (child.session))

                        let mutable state =
                            { initial with
                                conversations = initial.conversations.Add(child.session, childView)
                                sessions = QueryResponseFixtures.cached [ parent.session, parent; child.session, child ]
                            }
                            |> update (
                                ClientAction.SetEditor(EditorKey.Message parent.session, TextEditor "Parent draft. ")
                            )
                            |> update (ClientAction.OpenPanel PanelKind.Hub)

                        let mutable invalidate = ignore

                        let inputs: TerminalClientView.FrameInputs =
                            {
                                columns = 100
                                lines = 24
                                palette = TerminalTheme.createForBackground None
                                pulse = 0
                                dispatch =
                                    fun action ->
                                        state <- update action state
                                        invalidate ()


                                terminalLink = None
                                nextCompanionCharacter = None
                                renderAvatar = None
                            }

                        let presentation = TestPresentation(100, 24)
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let app, running =
                            startView
                                presentation
                                (fun () -> ClientPresentationFixture.renderView inputs state)
                                cancellation.Token

                        invalidate <- app.Invalidate

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! focusSessionList presentation cancellation.Token
                                        presentation.Push "f"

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
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Event(
                                        HostEvent.Session
                                            { snapshot "s" SessionRunState.Idle with
                                                selector = "draft"
                                            }
                                    )
                                ))
                                (ClientState.create (absolutePath "/project") "draft")

                        let opened, _ =
                            (ClientTransition.update 0L)
                                (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Rename))
                                bound

                        let mutable state = opened
                        let mutable invalidate = ignore

                        let actions =
                            {
                                dispatch =
                                    (fun action ->
                                        let next, effects = ClientTransition.update 0L (ClientEvent.Act action) state

                                        for effect in effects do
                                            match effect with
                                            | ClientEffect.Send(Request.Rename(_, request)) ->
                                                titles.Enqueue request.title
                                            | _ -> ()

                                        state <- next
                                        invalidate ())
                                palette = TerminalTheme.createForBackground None
                            }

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
                                        do! presentation.WaitFor("Title", cancellation.Token)

                                        let isEditor () =
                                            presentation.FocusedNode
                                            |> Option.exists (fun node ->
                                                node.MetricName = opened.panel.Value.ControlKey "title")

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
                            TestJson.element (
                                TestJson.objectValue
                                    [
                                        "session", box (id)
                                        "parent", box ((None: string option))
                                        "selector", box ("Shared work")
                                        "title", box ("Shared work")
                                        "preview", box (preview)
                                        "state", box ("idle")
                                        "activity", box (activity)
                                        "priority", box (2)
                                        "last_activity", box (if id = "first" then 20L else 10L)
                                        "workspace",
                                        box (WorkspaceSnapshot.Dir((absolutePath "/project"), SnapshotAccess.ReadWrite))
                                    ]
                            )
                            |> QueryResponseFixtures.entry

                        let entries =
                            [
                                entry "first" "  investigate\nstartup   timing " "Idle"
                                entry "second" "compare retry behavior" "Idle"
                            ]

                        do!
                            withSessionPanel entries (fun presentation _ _ _ cancellation ->
                                task {
                                    do! presentation.WaitFor("investigate startup timing", cancellation)
                                    do! presentation.WaitFor("compare retry behavior", cancellation)
                                    do! focusSessionList presentation cancellation
                                    presentation.Push "/"
                                    do! presentation.TabToMetric("hub:entry:hub-query", cancellation)

                                    for query in [ "shared"; "PROJECT"; "second"; "retry" ] do
                                        presentation.Push("\u0001\u000b" + query)
                                        do! presentation.WaitForEditorCursor(query.Length, cancellation)
                                        do! presentation.WaitFor("compare retry behavior", cancellation)

                                        if query = "shared" || query = "PROJECT" then
                                            do! presentation.WaitFor("investigate startup timing", cancellation)
                                        else
                                            do! presentation.WaitForAbsent("investigate startup timing", cancellation)

                                    presentation.Push("\u0001\u000bmissing")
                                    do! presentation.WaitFor("No matching sessions.", cancellation)
                                    presentation.Push("\u0001\u000b")
                                    do! presentation.WaitFor("investigate startup timing", cancellation)
                                    presentation.Resize(40, 12)
                                    do! focusSessionList presentation cancellation
                                    do! waitForFocusedSession presentation "Shared work" cancellation

                                    let listBounds = presentation.Bounds "hub:list" |> Option.get

                                    Expect.isGreaterThanOrEqual
                                        listBounds.Height
                                        4
                                        "the narrow list keeps group for navigation"
                                })
                    }

                testCaseTask "empty Session list distinguishes loading failure and no matches"
                <| fun () ->
                    task {
                        do!
                            withSessionPanel [] (fun presentation _ _ updateStatus cancellation ->
                                task {
                                    updateStatus (Some "pending") None
                                    do! (presentation.WaitFor("Loading sessions", cancellation))

                                    Expect.isFalse
                                        (presentation.ScreenContains "No matching sessions.")
                                        "loading is not an empty result"

                                    updateStatus None (Some(PanelNotice.Attention "Backend unavailable"))
                                    do! (presentation.WaitFor("Session search failed", cancellation))

                                    Expect.stringContains
                                        presentation.Screen
                                        "Backend unavailable"
                                        "the query error stays visible"

                                    Expect.isFalse
                                        (presentation.ScreenContains "No matching sessions.")
                                        "failure is not an empty result"

                                    updateStatus None None
                                    do! (presentation.WaitFor("No matching sessions.", cancellation))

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
                            [
                                item "session-a" None "Project A" "Idle" 2 20L
                                item "session-b" None "Project B" "Idle" 2 10L
                            ]

                        let reordered =
                            [
                                item "session-a" None "Project A" "Idle" 2 10L
                                item "session-b" None "Project B" "Idle" 2 30L
                            ]

                        do!
                            withSessionPanel initial (fun presentation selected updateRows _ cancellation ->
                                task {
                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\u001b[B"
                                    do! waitForFocusedSession presentation "Project B" cancellation
                                    let listKey = presentation.FocusedNode.Value.MetricName
                                    presentation.Push "\t"

                                    let! nextKey =
                                        presentation.WaitForFrame(
                                            "Tab leaves the Hub list",
                                            (fun frame ->
                                                frame.FocusedNode
                                                |> Option.map _.MetricName
                                                |> Option.filter ((<>) listKey)),
                                            cancellation
                                        )

                                    Expect.isTrue
                                        (nextKey.EndsWith("detail:delete", StringComparison.Ordinal))
                                        "Tab reaches Delete"

                                    presentation.Push "\u001b[Z"
                                    do! waitForFocusedSession presentation "Project B" cancellation
                                    updateRows reordered

                                    do!
                                        Fixtures.eventually 5. "the refreshed list shows B before A" (fun () ->
                                            let screen = presentation.Screen
                                            let first = screen.IndexOf("Project B", StringComparison.Ordinal)

                                            first >= 0
                                            && first < screen.IndexOf("Project A", StringComparison.Ordinal))

                                    do! waitForFocusedSession presentation "Project B" cancellation
                                    presentation.Push "\r"
                                    do! waitForSelection selected cancellation

                                    return
                                        Expect.equal
                                            (selected.ToArray())
                                            [| "session-b" |]
                                            "activation follows the same Session ID"
                                })

                    }
                testCaseTask "Session arrows disclose children and Enter opens the selected Session"
                <| fun () ->
                    task {
                        let entries =
                            [
                                item "root" None "Project" "Idle" 2 20L
                                item "child" (Some "root") "Inspect" "Idle" 2 10L
                            ]

                        do!
                            withSessionPanel entries (fun presentation selected _ _ cancellation ->
                                task {
                                    Expect.isFalse
                                        (presentation.Screen.Contains("Inspect", StringComparison.Ordinal))
                                        "children start hidden"

                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\u001b[C"
                                    do! presentation.WaitFor("Inspect", cancellation)
                                    Expect.isEmpty (selected.ToArray()) "Right only expands children"
                                    presentation.Push "\u001b[D"
                                    do! presentation.WaitForAbsent("Inspect", cancellation)
                                    Expect.isEmpty (selected.ToArray()) "Left only collapses children"
                                })


                        do!
                            withSessionPanel entries (fun presentation selected _ _ cancellation ->
                                task {
                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\r"
                                    do! waitForSelection selected cancellation

                                    return
                                        Expect.equal (selected.ToArray()) [| "root" |] "Enter opens the root Session"
                                })


                        do!
                            withSessionPanel entries (fun presentation selected _ _ cancellation ->
                                task {
                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\u001b[C"
                                    do! presentation.WaitFor("Inspect", cancellation)
                                    Expect.isEmpty (selected.ToArray()) "showing children does not open a Session"
                                    presentation.Push "\u001b[B"
                                    do! waitForFocusedSession presentation "Inspect" cancellation
                                    presentation.Push "\r"
                                    do! waitForSelection selected cancellation

                                    return
                                        Expect.equal (selected.ToArray()) [| "child" |] "Enter opens the focused child"
                                })

                    }
                testCaseTask "a removed focused Session gets a disabled placeholder until navigation"
                <| fun () ->
                    task {
                        let initial =
                            [
                                item "session-a" None "Project A" "Idle" 2 20L
                                item "session-b" None "Project B" "Idle" 2 10L
                            ]

                        let refreshed = [ item "session-a" None "Project A" "Idle" 2 30L ]

                        do!
                            withSessionPanel initial (fun presentation selected updateRows _ cancellation ->
                                task {
                                    do! focusSessionList presentation cancellation
                                    presentation.Push "\u001b[B"
                                    do! waitForFocusedSession presentation "Project B" cancellation
                                    updateRows refreshed

                                    do! presentation.WaitFor("Selected Session is unavailable", cancellation)


                                    do!
                                        waitForFocusedSession
                                            presentation
                                            "Selected Session is unavailable"
                                            cancellation

                                    presentation.Push "\r"
                                    presentation.Push "\u001b[B"
                                    do! waitForFocusedSession presentation "Project A" cancellation

                                    Expect.isEmpty
                                        (selected.ToArray())
                                        "Enter on the disabled row cannot select another Session"

                                    presentation.Push "\r"
                                    do! waitForSelection selected cancellation

                                    return
                                        Expect.equal
                                            (selected.ToArray())
                                            [| "session-a" |]
                                            "moving to a live Session enables its action"
                                })

                    }
            ]
    ]


module private PanelInteraction =

    open System
    open System.Collections.Generic
    open Expecto
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui
    open Galatea.TestSupport

    open Galatea.App.ClientPanelTestFixture

    let private workspace groups =
        let state = sessions ()

        let request =
            state.pending
            |> Map.toSeq
            |> Seq.pick (fun (id, pending) ->
                match pending.request with
                | Request.Group(_, GroupRequest.List(None, None)) -> Some id
                | _ -> None)

        ClientTransition.update
            0L
            (ClientEvent.Received(ServerFrame.Reply(request, HostReply.Group(GroupReply.Listed(groups, None)))))
            state
        |> fst

    let tests =
        testList
            "session list gestures/unit"
            [
                testCase "Sessions Enter opens and Right expands without opening a childless row"
                <| fun () ->
                    let state = sessions ()
                    let expanded, effects = invoke "Right" (main PanelKind.Hub) state
                    Expect.isEmpty effects "expansion starts no request"
                    Expect.isTrue (expanded.panel.Value.sessions.Value.expandedSessions.Contains "root") "expanded"
                    let collapsed, _ = invoke "Left" (main PanelKind.Hub) expanded
                    Expect.isEmpty collapsed.panel.Value.sessions.Value.expandedSessions "collapsed"

                    let only =
                        state
                        |> panelState (
                            PanelPage.Hub
                                { HubModel.Empty with
                                    page = Some("", (HubPage.create ([ root.session ]) (None)))
                                }

                        )

                    let unchanged, effects = invoke "Right" (main PanelKind.Hub) only
                    Expect.equal unchanged.panel only.panel "childless Right is a no-op"
                    Expect.isEmpty effects "childless Right starts no request"

                    expectAction "Enter" (main PanelKind.Hub) (ClientAction.OpenBrowserSession "root") state
                testCase "Hub reclaims the selected sealed checkout and returns focus to its Session"
                <| fun () ->
                    let initial = sessions ()

                    let workspace state =
                        WorkspaceSnapshot.Worktree(
                            "/tree",
                            "wt",
                            "/repo",
                            "base",
                            state,
                            Some "edit",
                            SnapshotAccess.ReadWrite
                        )

                    let update (state: ClientSnapshot) status =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.SummaryUpdated
                                        { (QueryResponseFixtures.panelRows state).["root"] with
                                            snapshot =
                                                SessionSummary.ofDetail
                                                    { root with
                                                        workspace = workspace status
                                                    }
                                        }
                                )
                            ))
                            state
                        |> fst

                    let state = update initial SnapshotWorktreeState.Sealed
                    let before, _ = frame 110 40 ignore state
                    Expect.stringContains before "Reclaim worktree…" "row action"
                    let confirming, effects = invoke "r" (main PanelKind.Hub) state
                    Expect.isEmpty effects "R only opens confirmation"

                    Expect.equal
                        confirming.panel.Value.sessions.Value.confirmation
                        (Some(HubConfirmation.ReclaimWorktree("root", "wt")))
                        "selected checkout"

                    let warning, _ = frame 110 40 ignore confirming

                    Expect.stringContains
                        warning
                        "Remove the managed worktree checkout from disk? Session history is kept."
                        "explicit consequence"

                    let pending, sends =
                        invoke "Enter" (inPanel PanelKind.Hub "detail:confirm-delete") confirming

                    let id =
                        sends
                        |> List.pick (function
                            | ClientEffect.Send(Request.Worktree(id, WorktreeRequest.Reclaim wt)) when wt.value = "wt" ->
                                Some id
                            | _ -> None)

                    let wt =
                        {
                            id = "wt"
                            owner_session = Some "root"
                            owner_title = None
                            repo_root = "/repo"
                            path = "/tree"
                            base_commit = "base"
                            state = SnapshotWorktreeState.Reclaimed
                            status = WorktreeStatus.Reclaimed
                            ahead_commits = None
                            borrowers = 0
                            diff_summary = Some "edit"
                            created_at = 0L
                            updated_at = 1L
                        }

                    let refused, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request id
                                        code = ProblemCode.Refused
                                        text = "busy checkout"
                                    }
                            ))
                            pending

                    Expect.isNone refused.panel.Value.sessions.Value.confirmation "reclaim refusal clears confirmation"

                    Expect.equal
                        refused.panel.Value.notice
                        (Some(PanelNotice.Attention "busy checkout"))
                        "failure remains visible"

                    let focusedRefusal = resolveFocused refused

                    Expect.equal
                        focusedRefusal.interaction.terminal.FocusedKey
                        (panelKey HubModel.listKey focusedRefusal)
                        "refusal restores list focus"

                    let retryable = update refused SnapshotWorktreeState.ReclaimPending
                    let retryScreen, _ = frame 110 40 ignore retryable
                    Expect.stringContains retryScreen "Reclaim worktree…" "pending reclaim offers retry"
                    let retry, _ = invoke "r" (main PanelKind.Hub) retryable

                    Expect.equal
                        retry.panel.Value.sessions.Value.confirmation
                        confirming.panel.Value.sessions.Value.confirmation
                        "R retries pending checkout"

                    let completed, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Worktree(WorktreeReply.Reclaimed wt))))
                            pending

                    Expect.isNone completed.panel.Value.sessions.Value.confirmation "confirmation cleared"

                    Expect.equal
                        completed.panel.Value.notice
                        (Some(PanelNotice.Info "Worktree reclaimed; Session history kept."))
                        "notice"

                    let focused = resolveFocused completed

                    Expect.equal
                        focused.interaction.terminal.FocusedKey
                        (panelKey HubModel.listKey focused)
                        "Hub list focus"

                    let refreshed = update completed SnapshotWorktreeState.Reclaimed
                    let screen, _ = frame 110 40 ignore refreshed
                    Expect.stringContains screen "reclaimed" "updated row"

                    Expect.isFalse
                        (screen.Contains("Reclaim worktree…", StringComparison.Ordinal))
                        "reclaimed row has no reclaim action"
                testCase "Hub confirms close and apply on the selected row and restores focus on success or refusal"
                <| fun () ->
                    let initial = sessions ()
                    let dir = "/repo"

                    let tree =
                        WorkspaceSnapshot.Worktree(
                            "/checkout",
                            "wt",
                            dir,
                            "base",
                            SnapshotWorktreeState.Sealed,
                            Some "edit",
                            SnapshotAccess.ReadWrite
                        )

                    let parent =
                        { root with
                            session = "parent"
                            workspace = WorkspaceSnapshot.Dir(dir, SnapshotAccess.ReadWrite)
                        }

                    let sealedState =
                        { initial with
                            sessions =
                                (initial.sessions.observe DetailSource.Read parent).observe
                                    DetailSource.Read
                                    ({ root with
                                        parent = Some "parent"
                                        workspace = tree
                                        state = SessionRunState.Closed
                                    })
                        }


                    let sealedState =
                        let row = (QueryResponseFixtures.panelRows initial).["root"]

                        let update =
                            { row with
                                snapshot = SessionSummary.ofDetail (sealedState.sessions.detail "root").Value
                            }

                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.SummaryUpdated update)))
                            sealedState
                        |> fst

                    let wt =
                        {
                            id = "wt"
                            owner_session = Some "root"
                            owner_title = None
                            repo_root = dir
                            path = "/checkout"
                            base_commit = "base"
                            state = SnapshotWorktreeState.Sealed
                            status = WorktreeStatus.Dirty
                            ahead_commits = None
                            borrowers = 0
                            diff_summary = Some "edit"
                            created_at = 0L
                            updated_at = 1L
                        }

                    let actions =
                        [
                            "c",
                            initial,
                            "Close…",
                            "Close this session and any open descendants",
                            HubConfirmation.CloseSession "root",
                            (fun id -> Request.Control(id, ControlRequest.Close "root")),
                            (fun id ->
                                ServerFrame.Reply(
                                    id,
                                    HostReply.Accepted(AdmissionKind.Control, "root", "control-" + id, 0L)
                                )),
                            "Session closed. History is kept."
                            "m",
                            sealedState,
                            "Apply to repo…",
                            "Apply sealed worktree changes to /repo?",
                            HubConfirmation.ApplyWorktree("root", "wt", dir),
                            (fun id ->
                                Request.Worktree(
                                    id,
                                    WorktreeRequest.Apply(WorktreeId.create "wt", AbsolutePath.create (dir), false)
                                )),
                            (fun id ->
                                ServerFrame.Reply(
                                    id,
                                    HostReply.Worktree(WorktreeReply.Applied(wt, dir, "1 file changed"))
                                )),
                            "Applied worktree wt to /repo."
                        ]

                    for key, state, label, warning, confirmation, makeRequest, accepted, notice in actions do
                        Expect.stringContains (frame 140 40 ignore state |> fst) label "selected row button"
                        let confirming, effects = invoke key (main PanelKind.Hub) state
                        Expect.isEmpty effects "keyboard shortcut opens confirmation"

                        Expect.equal
                            confirming.panel.Value.sessions.Value.confirmation
                            (Some confirmation)
                            "action and target"

                        if key = "m" then
                            let browser = confirming.panel.Value.sessions.Value

                            let parentRow =
                                { (QueryResponseFixtures.panelRows confirming).["root"] with
                                    snapshot = SessionSummary.ofDetail parent
                                }

                            let unavailable =
                                { parentRow with
                                    snapshot =
                                        { parentRow.snapshot with
                                            workspace = WorkspaceSnapshot.None
                                        }
                                }

                            let changed, _ =
                                ClientTransition.update
                                    0L
                                    (ClientEvent.Received(ServerFrame.Event(HostEvent.SummaryUpdated unavailable)))
                                    confirming

                            let cancelled, effects = HubActions.act DetailAction.AcceptHubConfirmation changed
                            Expect.isSome browser.confirmation "confirmation was open"
                            Expect.isEmpty effects "stale path never sent"
                            Expect.isNone cancelled.panel.Value.sessions.Value.confirmation "confirmation cancelled"
                            Expect.isSome cancelled.panel.Value.notice "eligibility change reported"

                        Expect.stringContains (frame 140 40 ignore confirming |> fst) warning "confirmation warning"

                        let pending, sends =
                            invoke "Enter" (inPanel PanelKind.Hub "detail:confirm-delete") confirming

                        let request =
                            sends
                            |> List.pick (function
                                | ClientEffect.Send request -> Some request
                                | _ -> None)

                        let id = Request.id request
                        Expect.equal request (makeRequest id) "confirmed wire request"

                        for reply, status in
                            [
                                accepted id, PanelNotice.Info notice
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request id
                                        code = ProblemCode.Refused
                                        text = "refused"
                                    },
                                PanelNotice.Attention "refused"
                            ] do
                            let finished, _ = ClientTransition.update 0L (ClientEvent.Received reply) pending
                            Expect.isNone finished.panel.Value.sessions.Value.confirmation "confirmation cleared"
                            Expect.isNone (PanelRouter.activeRequest finished finished.panel.Value) "request cleared"
                            Expect.equal finished.panel.Value.notice (Some status) "result visible"
                            let focused = resolveFocused finished

                            Expect.equal
                                focused.interaction.terminal.FocusedKey
                                (panelKey HubModel.listKey focused)
                                "list focus"
                testCase "Hub keeps a live workspace change when an older list reply arrives"
                <| fun () ->
                    let initial = workspace []
                    let row = (QueryResponseFixtures.panelRows initial).["root"]
                    let waiting, effects = HubActions.search None initial

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Sessions(id, _)) -> Some id
                            | _ -> None)

                    let changed =
                        { row with
                            snapshot =
                                { row.snapshot with
                                    workspace = WorkspaceSnapshot.Dir("/new", SnapshotAccess.ReadWrite)
                                }
                        }

                    let live, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.SummaryUpdated changed)))
                            waiting

                    let received, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Reply(id, HostReply.Sessions(panelResponse [ row ]))))
                            live

                    Expect.equal
                        (QueryResponseFixtures.panelRows received).["root"].snapshot.workspace
                        changed.snapshot.workspace
                        "newer live workspace survives paging"

                testCase "Hub d confirms session deletion"
                <| fun () ->
                    let deleted, _ = invoke "d" (main PanelKind.Hub) (sessions ())
                    Expect.isSome deleted.panel.Value.sessions.Value.confirmation "inline confirmation opens"
                    let screen, _ = frame 110 40 ignore deleted
                    Expect.stringContains screen "[Force delete]" "confirmation action retained"
                testCase "Hub list Enter is inert during Session deletion confirmation"
                <| fun () ->
                    let deleted, _ = invoke "d" (main PanelKind.Hub) (workspace [])

                    for row in [ HubRowId.Session "root"; HubRowId.NewGroup ] do
                        let confirmed =
                            PanelRouter.update
                                (ClientPanel.updateSessions (fun browser -> { browser with focusedRow = Some row }))
                                deleted

                        let actions = ResizeArray<ClientAction>()
                        let _, tree = frame 110 40 actions.Add confirmed
                        press "Enter" (find (main PanelKind.Hub) tree)
                        Expect.isEmpty actions "refocusing the list cannot activate its selected row"
                testCase "Hub n creates a blank group or private Session according to the selected row"
                <| fun () ->
                    let state = workspace []

                    let group =
                        {
                            group_id = "group-1"
                            title = "Group"

                            archived = false
                            member_count = 0L
                            updated_at = 0L
                        }

                    for row, snapshot, expected in
                        [
                            HubRowId.Group group.group_id,
                            workspace [ group ],
                            ClientAction.Group(GroupAction.CreateGroup)
                            HubRowId.NewGroup, state, ClientAction.Group(GroupAction.CreateGroup)
                            HubRowId.Session "root", state, ClientAction.NewSession ""
                        ] do
                        snapshot
                        |> PanelRouter.update (
                            ClientPanel.updateSessions (fun browser -> { browser with focusedRow = Some row })
                        )
                        |> expectAction "n" (main PanelKind.Hub) expected
                testCase "Hub n opens a blank group while Groups are loading"
                <| fun () ->
                    let loading =
                        sessions ()
                        |> PanelRouter.update (
                            ClientPanel.updateSessions (fun browser ->
                                { browser with
                                    hubStart = HubStart.Groups
                                })
                        )

                    let screen, _ = frame 110 40 ignore loading
                    Expect.stringContains screen "Loading groups" "the Groups placeholder is visible"

                    expectAction "n" (main PanelKind.Hub) (ClientAction.Group(GroupAction.CreateGroup)) loading
                testCase "Hub focused pagination shows loading while another page is requested"
                <| fun () ->
                    let pending =
                        sessions ()
                        |> PanelRouter.update (
                            ClientPanel.updateSessions (fun browser ->
                                { browser with
                                    focusedRow = Some(HubRowId.MoreSessions "older")
                                })
                        )
                        |> apply (ClientAction.SearchSessions(Some "older"))

                    Expect.isSome (PanelRouter.activeRequest pending pending.panel.Value) "the next page is in flight"
                    let screen, _ = frame 110 40 ignore pending
                    Expect.stringContains screen "Loading more sessions" "the selected pagination row reports loading"
                    Expect.isFalse (screen.Contains "Selected Session is unavailable") "pagination is still valid"
            ]


let tests =
    testList "session list panel" (existingTests @ [ PanelInteraction.tests ])
