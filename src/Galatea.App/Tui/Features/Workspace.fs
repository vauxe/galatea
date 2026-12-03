namespace Galatea.Tui

open System
open System.Collections.Generic
open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

type SessionListRow =
    { id: string
      label: string
      hasChildren: bool }

    override this.ToString() = this.label

module WorkspaceRows =
    let rows (state: ClientSnapshot) (loaded: SessionListEntry list) (expanded: Set<string>) =
        let latestItems =
            state.conversations
            |> Map.fold
                (fun activity _ conversation ->
                    match conversation.session with
                    | None -> activity
                    | Some session ->
                        let latest =
                            conversation.items
                            |> Map.fold
                                (fun latest _ item -> max latest (item.recordPosition |> Option.defaultValue 0L))
                                0L

                        activity
                        |> Map.change session (fun prior -> Some(max latest (Option.defaultValue 0L prior))))
                Map.empty

        let liveEntry (item: SessionListEntry) =
            let id = item.snapshot.session

            match state.sessions |> Map.tryFind id with
            | None -> item
            | Some snapshot ->
                let sessionCalls = ClientState.activeCalls id state

                let active =
                    sessionCalls
                    |> Seq.filter (fun call -> call.state = CallRunState.Blocked || call.state = CallRunState.Running)
                    |> Seq.sortBy (fun call -> (if call.state = CallRunState.Blocked then 0 else 1), -call.sequence)
                    |> Seq.tryHead

                let priority, activity =
                    match active with
                    | Some call when call.state = CallRunState.Blocked -> 0L, "Needs resolution: " + call.target.name
                    | _ when snapshot.state = SessionRunState.Waiting -> 0L, "Waiting for you"
                    | _ when snapshot.state = SessionRunState.Closed -> 2L, "Closed"
                    | Some call -> 1L, "Running " + call.target.name
                    | _ when snapshot.state = SessionRunState.Running -> 1L, "Running"
                    | _ -> 2L, "Idle"

                let lastActivity =
                    sessionCalls
                    |> List.fold
                        (fun latest call -> max latest call.sequence)
                        (max (item.last_activity) (latestItems.TryFind id |> Option.defaultValue 0L))

                { snapshot = snapshot
                  priority = priority
                  activity = activity
                  last_activity = lastActivity }

        // Keep the accepted page's order stable while live updates revise row labels.
        let entries = loaded

        let order (item: SessionListEntry) =
            item.priority, -(item.last_activity), item.snapshot.session

        let known = entries |> List.map _.snapshot.session |> Set.ofList

        let childrenByParent =
            entries
            |> List.groupBy (fun entry -> entry.snapshot.parent |> Option.defaultValue "")
            |> Map.ofList
            |> Map.map (fun _ children -> List.sortBy order children)

        let children parent =
            childrenByParent.TryFind parent |> Option.defaultValue []

        let familyOrders = Dictionary<string, int64 * int64 * string>()

        let visiting = HashSet<string>(StringComparer.Ordinal)

        let rec groupOrder (item: SessionListEntry) =
            let id = item.snapshot.session

            match familyOrders.TryGetValue id with
            | true, value -> value
            | _ when not (visiting.Add id) -> item.priority, -(item.last_activity), id
            | _ ->
                let priority, activity =
                    children id
                    |> List.fold
                        (fun (priority, activity) child ->
                            let childPriority, childActivity, _ = groupOrder child
                            min priority childPriority, min activity childActivity)
                        (item.priority, -(item.last_activity))

                let value = priority, activity, id
                visiting.Remove id |> ignore
                familyOrders.Add(id, value)
                value

        let rec visibleChildren ancestors parent =
            let ancestors = Set.add parent ancestors

            let siblings =
                children parent
                |> List.filter (fun item -> not (ancestors.Contains item.snapshot.session))

            siblings
            |> List.mapi (fun index item -> item, index = siblings.Length - 1)
            |> List.collect (fun (item, isLast) ->
                let id = item.snapshot.session

                if Set.contains id expanded then
                    (item, isLast) :: visibleChildren ancestors id
                else
                    [ item, isLast ])

        entries
        |> List.filter (fun item ->
            let parent = item.snapshot.parent |> Option.defaultValue ""
            parent = "" || not (Set.contains parent known))
        |> List.sortBy groupOrder
        |> List.collect (fun item ->
            let id = item.snapshot.session

            if Set.contains id expanded then
                (item, false) :: visibleChildren Set.empty id
            else
                [ item, false ])
        |> List.map (fun (item, isLast) -> liveEntry item, isLast)
        |> List.map (fun (item, isLast) ->
            let id = item.snapshot.session
            let parent = item.snapshot.parent |> Option.defaultValue ""

            let binding = item.snapshot.binding

            let childCount = children id |> List.length

            let marker = if Set.contains id expanded then "▾" else "▸"

            let branch = (if isLast then "╰─ " else "├─ ")

            let prefix =
                if parent <> "" then
                    if childCount > 0 then
                        " " + branch + marker + " "
                    else
                        " " + branch
                elif childCount > 0 then
                    marker + " "
                else
                    "  "

            let title = SessionDisplay.listed item |> ClientChrome.abbreviate 36

            let excerpt =
                if
                    item.snapshot.title.IsSome
                    && not (String.IsNullOrWhiteSpace item.snapshot.preview)
                then
                    " · "
                    + ClientChrome.abbreviate 40 (SessionDisplay.name None item.snapshot.preview)
                else
                    ""

            { id = id
              label =
                prefix
                + title
                + " · "
                + item.activity
                + " · "
                + ClientChrome.directory 32 binding.workdir
                + excerpt
              hasChildren = childCount > 0 })

module internal Workspace =
    let private attentionDestination (state: ClientSnapshot) (sessionRows: SessionListEntry list) id =
        let snapshot = state.sessions.TryFind id
        let listed = sessionRows |> List.tryFind (fun entry -> entry.snapshot.session = id)
        let blocked = ClientState.blockedCalls id state |> List.tryHead |> Option.map _.call

        if
            blocked.IsSome
            || (snapshot |> Option.exists (fun s -> s.state = SessionRunState.Waiting))
            || (listed |> Option.exists (fun row -> row.priority = 0L))
        then
            Some(
                blocked
                |> Option.map SessionDestination.Call
                |> Option.defaultValue (SessionDestination.Panel PanelKind.Status)
            )
        else
            None

    let private roomLabel (room: RoomSummary) =
        let mode =
            if room.mode = RoomMode.Banter then
                "Banter"
            else
                "Roundtable"

        let label = sprintf "%s · %s · %d members" room.title mode room.handles.Length
        if room.archived then label + " · Archived" else label

    let private sessionEntries query state (panel: ClientPanel) =
        panel.sessionPage
        |> Option.map _.entries
        |> Option.defaultValue []
        |> List.filter (fun entry -> WorkspaceActions.sessionSearchMatches query entry state)

    let private view (frame: PanelRenderFrame) (browser: WorkspaceModel) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let query = browser.filter.Text.Trim()
        let canAct = browser.deletion.IsNone
        let rooms = state.roomSummaries
        let matching = ClientChannels.matchingRooms query rooms

        let newRoom template label =
            Some(WorkspaceRowId.NewRoom template), label

        let cursor = WorkspaceModel.cursor panel.request.IsSome browser

        let sessionRows = sessionEntries query state panel
        let values = WorkspaceRows.rows state sessionRows browser.expandedSessions
        let sessions = values |> List.map (fun row -> row.id, row) |> Map.ofList

        let roomRows =
            if rooms.IsEmpty && ClientChannels.roomListPending state then
                [ None, "Loading rooms…" ]
            elif rooms.IsEmpty && not state.connected then
                [ None, "Reconnect to load rooms" ]
            elif rooms.IsEmpty && state.roomListError.IsSome then
                [ None, "Room search failed · " + state.roomListError.Value ]
            elif rooms.IsEmpty && query = "" then
                [ newRoom RoomTemplate.Roleplay "+ New: Roleplay Lounge (Banter)"
                  newRoom RoomTemplate.Roundtable "+ New: Tech Roundtable (Mention)"
                  newRoom RoomTemplate.Blank "+ Custom room…" ]
            else
                [ for room in matching do
                      Some(WorkspaceRowId.Room room.room_id), roomLabel room
                  if matching.IsEmpty then
                      None, "No matching rooms."
                  newRoom RoomTemplate.Blank "+ New room…" ]

        let sessionItems =
            [ for row in values do
                  yield Some(WorkspaceRowId.Session row.id), row.label
              if values.IsEmpty then
                  yield
                      None,
                      (if panel.request.IsSome then "Loading sessions…"
                       elif not state.connected then "Reconnect to load sessions."
                       elif panel.notice.IsSome then "Session search failed."
                       else "No matching sessions.")
              for token in Option.toList cursor do
                  yield Some(WorkspaceRowId.MoreSessions token), "More sessions…" ]

        let initialRoom = roomRows |> List.tryPick fst

        let initialSession =
            ClientState.selectedSession state
            |> Option.filter (fun session -> sessions.ContainsKey session.session)
            |> Option.map (fun session -> WorkspaceRowId.Session session.session)
            |> Option.orElseWith (fun () -> sessionItems |> List.tryPick fst)

        let initialRow =
            match browser.workspaceStart with
            | WorkspaceStart.Rooms -> initialRoom
            | WorkspaceStart.Sessions -> initialSession
            | WorkspaceStart.Relevant when browser.attentionOnly -> initialSession
            | WorkspaceStart.Relevant -> initialSession |> Option.orElse initialRoom

        let roomSection =
            if browser.attentionOnly then
                []
            else
                (None, "Rooms") :: roomRows

        let rows = roomSection @ ((None, "Sessions") :: sessionItems)
        let firstSession = roomSection.Length + 1

        let headings =
            if browser.attentionOnly then
                Set.singleton 0
            else
                set [ 0; roomSection.Length ]

        let find row =
            rows |> List.tryFindIndex (fst >> (=) (Some row))

        let focused = browser.focusedRow

        let loadingMore =
            panel.request
            |> Option.bind state.pending.TryFind
            |> Option.bind (fun pending ->
                match pending.request with
                | Request.Sessions(_, query) -> query.cursor
                | _ -> None)

        let rows, selected =
            match focused with
            | Some(WorkspaceRowId.MoreSessions token) when loadingMore = Some token ->
                rows @ [ None, "Loading more sessions…" ], rows.Length
            | Some((WorkspaceRowId.Session _ | WorkspaceRowId.MoreSessions _) as id) when (find id).IsNone ->
                let unavailable =
                    None, "Selected Session is unavailable. Move to a session to continue."

                List.insertAt firstSession unavailable rows, firstSession
            | _ ->
                let fallback =
                    if browser.workspaceStart = WorkspaceStart.Sessions then
                        firstSession
                    else
                        1

                let selected =
                    focused
                    |> Option.bind find
                    |> Option.orElseWith (fun () -> initialRow |> Option.bind find)

                rows, Option.defaultValue fallback selected

        let rowAt index =
            rows |> List.tryItem index |> Option.bind fst

        let activate =
            function
            | WorkspaceRowId.Room id -> ClientAction.Channel(ChannelAction.Open id)
            | WorkspaceRowId.Session id -> ClientAction.OpenBrowserSession id
            | WorkspaceRowId.NewRoom template -> ClientAction.Channel(ChannelAction.CreateTemplate template)
            | WorkspaceRowId.MoreSessions token -> ClientAction.SearchSessions(Some token)

        let delete =
            function
            | WorkspaceRowId.Session id -> dispatch (ClientAction.Detail(DetailAction.ConfirmSessionDelete id))
            | _ -> ()

        let attention id =
            attentionDestination state sessionRows id
            |> Option.iter (fun destination -> dispatch (ClientAction.VisitSession(id, destination)))

        let followUp id =
            state.sessions.TryFind id
            |> Option.orElseWith (fun () -> panel.sessionRows.TryFind id |> Option.map _.snapshot)
            |> Option.bind (fun session ->
                match session.state, session.parent with
                | SessionRunState.Closed, Some parent ->
                    Some(fun () ->
                        renderDispatchMany
                            frame
                            [ ClientAction.SelectSession parent
                              ClientAction.AppendToComposer(parent, "Regarding child Session " + id + ": ") ])
                | _ -> None)

        let fallbackFollow =
            if browser.focusedRow.IsNone && state.activeChannel.IsNone then
                ClientState.selectedSession state
                |> Option.bind (fun session -> followUp session.session)
            else
                None

        let follow =
            function
            | Some(WorkspaceRowId.Session id) -> followUp id |> Option.orElse fallbackFollow
            | None -> fallbackFollow
            | _ -> None

        let toggleTree id =
            renderChangePage frame (PanelAction.ToggleExpandedSession id)

        let actionBar =
            renderActions
                frame
                [ if canAct then
                      match rowAt selected with
                      | Some(WorkspaceRowId.Session id) ->
                          yield
                              renderButton frame "detail:delete" "Delete…" (fun () ->
                                  delete (WorkspaceRowId.Session id))

                          if (attentionDestination state sessionRows id).IsSome then
                              yield renderButton frame "visit-attention" "Inspect attention" (fun () -> attention id)

                      | _ -> ()

                      for action in Option.toList (follow (rowAt selected)) do
                          yield renderButton frame "follow-up" "Follow up" action ]

        let confirmation =
            [ for deletion in Option.toList browser.deletion do
                  let id, label, warning =
                      match deletion with
                      | SessionDeletion.Confirm(id, false) ->
                          id, "Delete session", "Permanently delete this session, its history, and its descendants?"
                      | SessionDeletion.Confirm(id, true) ->
                          id,
                          "Force delete",
                          "Stop this open session and permanently delete it, its history, and its descendants?"
                      | SessionDeletion.ForceSubtree id ->
                          id,
                          "Force delete subtree",
                          "Stop the active descendants and permanently delete this entire subtree?"

                  let name =
                      state.sessions.TryFind id
                      |> Option.orElseWith (fun () -> panel.sessionRows.TryFind id |> Option.map _.snapshot)
                      |> Option.map SessionDisplay.snapshot
                      |> Option.defaultValue id

                  yield mutedNote frame (name + " · " + warning)

                  if panel.request.IsSome then
                      yield mutedNote frame "Deleting session…"
                  else
                      yield
                          buttons
                              [ renderButton frame "detail:confirm-delete" label (fun () ->
                                    dispatch (ClientAction.Detail DetailAction.DeleteSession))
                                renderButton frame "detail:cancel-delete" "Cancel" (fun () ->
                                    dispatch (ClientAction.Detail DetailAction.CancelSessionDelete)) ] ]

        let listHeight =
            max
                1
                (frame.height
                 - (actionBar.footer |> List.sumBy (fun value -> UiMeasure.height value frame.width)))

        PanelContent.build {
            yield
                Ui.listBox
                    { Items = rows |> List.map (snd >> safeDisplay)
                      ValueColumns = []
                      SectionHeaders = headings
                      Dividers = Set.empty
                      ActivateOnClick = canAct
                      ActiveWhenUnfocused = false
                      ViewKey = Some(panel.listViewKey "")
                      Selected = selected
                      OnFocus = fun index -> renderChangePage frame (PanelAction.SetWorkspaceRow(rowAt index))
                      OnActivate =
                        fun index ->
                            if canAct then
                                rowAt index |> Option.iter (activate >> dispatch) }
                |> Ui.pointerRows (rows |> List.map (fst >> Option.map (sprintf "%A")))
                |> Ui.key (panel.listViewKey "")
                |> Ui.fixedHeight listHeight
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureControl bindings

                    let withRow action () =
                        if canAct then
                            bindings.SelectedListIndex() |> Option.bind rowAt |> Option.iter action

                    let session action =
                        withRow (function
                            | WorkspaceRowId.Session id -> action id
                            | _ -> ())

                    let children expanded =
                        session (fun id ->
                            if sessions[id].hasChildren && browser.expandedSessions.Contains id <> expanded then
                                toggleTree id)

                    bindings.Bind(KeyPress.Of Key.Left, children false)
                    bindings.Bind(KeyPress.Of Key.Right, children true)
                    TerminalKeys.bindAction bindings KeyActionId.SpaceForward (withRow (activate >> dispatch))

                    TerminalKeys.bindAction bindings KeyActionId.SpaceBack (fun () ->
                        dispatch (ClientAction.Navigate SpatialNavigation.Back))

                    bindings.ListClick <-
                        Some(fun index args ->
                            match rowAt index with
                            | Some(WorkspaceRowId.Session id) when canAct && sessions[id].hasChildren ->
                                let label = sessions[id].label
                                let marker = label.IndexOfAny([| '▾'; '▸' |])

                                if args.LocalColumn = 2 + TextWidth.measure (label.Substring(0, marker)) then
                                    toggleTree id
                                    true
                                else
                                    false
                            | _ -> false)

                    bindings.Bind(
                        "N",
                        fun () ->
                            if canAct then
                                match bindings.SelectedListIndex() with
                                | Some index when index < firstSession ->
                                    dispatch (ClientAction.Channel(ChannelAction.CreateTemplate RoomTemplate.Blank))
                                | _ -> dispatch (ClientAction.NewSession "")
                    )

                    bindings.Bind("D", withRow delete)
                    bindings.Bind("A", session attention)

                    bindings.Bind(
                        "F",
                        fun () ->
                            if canAct then
                                bindings.SelectedListIndex()
                                |> Option.bind rowAt
                                |> follow
                                |> Option.iter (fun action -> action ())
                    )

                    let up = bindings.TryFind(KeyPress.Of Key.Up)

                    let filter () =
                        dispatch (ClientAction.FocusPanelFilter FormField.WorkspaceQuery)

                    bindings.Bind("/", filter)

                    bindings.Bind(
                        KeyPress.Of Key.Up,
                        fun () ->
                            if bindings.SelectedListIndex() = Some 1 then
                                filter ()
                            else
                                up |> Option.iter (fun run -> run ())
                    )

                    for key in [ Key.Up; Key.Down ] do
                        for move in Option.toList (bindings.TryFind(KeyPress.Of key)) do
                            bindings.Bind(KeyPress.Of(key, Modifiers.Alt), move))

            if not confirmation.IsEmpty then
                yield
                    { PanelContent.empty with
                        footer = [ Ui.vertical confirmation |> Ui.key (panel.keyScope.key "confirmation") ] }
            else
                yield actionBar

            yield
                renderMenuHint
                    frame
                    (if browser.deletion.IsSome && panel.request.IsSome then
                         ""
                     elif browser.deletion.IsSome then
                         "Tab switch · Enter confirm focused · Esc cancel"
                     else
                         "↑↓ select · Enter open · ←→ children · n new · d delete · / search")
        }

    let presentation frame width browser =
        let count =
            browser.page
            |> Option.map (snd >> _.entries >> List.length)
            |> Option.defaultValue 0

        let header =
            renderFilterHeading
                { frame with width = width }
                "Workspace"
                (if frame.panel.request.IsSome then
                     None
                 else
                     Some(sprintf "%d items" count))
                None
                FormField.WorkspaceQuery
                "/ search"
                (fun () ->
                    renderDispatchMany frame [ ClientAction.SearchSessions None; ClientAction.FocusPanelList "" ])
                ""

        view frame browser
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.FilterBar header) "" ignore
