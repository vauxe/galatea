namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal WorkspacePanel =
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
        |> List.filter (fun entry -> ClientState.sessionSearchMatches query entry state)

    let canOpenSession id state panel (browser: SessionBrowserState) =
        let entries = sessionEntries (ClientState.sessionQueryText panel) state panel

        browser.deletion.IsNone
        && (SessionListPresentation.rows state entries browser.expandedSessions
            |> List.exists (fun row -> row.id = id))

    let view (frame: PanelRenderFrame) (browser: SessionBrowserState) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let query = ClientState.sessionQueryText panel
        let canAct = browser.deletion.IsNone
        let rooms = state.roomSummaries
        let matching = ClientChannels.matchingRooms query rooms

        let newRoom template label =
            Some(WorkspaceRowId.NewRoom template), label

        let cursor = ClientState.sessionSearchCursor panel browser

        let sessionRows = sessionEntries query state panel
        let values = SessionListPresentation.rows state sessionRows browser.expandedSessions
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

        let rows, selected =
            match focused with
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
                              renderButton frame PanelButton.Delete "Delete…" (fun () ->
                                  delete (WorkspaceRowId.Session id))

                          if (attentionDestination state sessionRows id).IsSome then
                              yield
                                  renderButton frame PanelButton.VisitAttention "Inspect attention" (fun () ->
                                      attention id)

                      | _ -> ()

                      for action in Option.toList (follow (rowAt selected)) do
                          yield renderButton frame PanelButton.FollowUp "Follow up" action ]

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

                  yield
                      buttons
                          [ renderButton frame PanelButton.ConfirmDelete label (fun () ->
                                dispatch (ClientAction.Detail DetailAction.DeleteSession))
                            renderButton frame PanelButton.CancelDelete "Cancel" (fun () ->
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
                      ViewKey = Some(panel.listViewKey PanelListSlot.Main)
                      Selected = selected
                      OnFocus = fun index -> renderChangePage frame (PanelAction.SetWorkspaceRow(rowAt index))
                      OnActivate = fun index -> rowAt index |> Option.iter (activate >> dispatch) }
                |> Ui.pointerRows (rows |> List.map (fst >> Option.map (sprintf "%A")))
                |> Ui.key (PanelControlKey.list panel.name PanelListSlot.Main)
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
                        dispatch (ClientAction.FocusPanelFilter PanelField.WorkspaceQuery)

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
                yield Ui.vertical confirmation |> Ui.key (panel.name.key + ":actions")
            else
                yield actionBar

            yield
                renderMenuHint
                    frame
                    (if browser.deletion.IsSome then
                         "Tab switch · Enter confirm focused · Esc cancel"
                     else
                         "↑↓ select · Enter open · ←→ children · d delete · / search")
        }
