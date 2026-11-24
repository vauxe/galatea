namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SessionsPanel =
    let private renderSessionList
        (frame: PanelRenderFrame)
        (displayedValues: SessionListRow list)
        focusedIndex
        sessionListHeight
        focusedSessionId
        =
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        let rowsArray = List.toArray displayedValues

        let sessionList =
            if displayedValues.IsEmpty then
                let emptyMessage =
                    if panel.request.IsSome then
                        "Loading Sessions…"
                    elif panel.notice.IsSome then
                        "Session search failed. Check the error above and search again."
                    else
                        "No matching Sessions."

                (text emptyMessage).FixedHeight(sessionListHeight)
            else
                Ui.listBox
                    { Items = displayedValues |> List.map (fun row -> safeDisplay row.label)
                      ValueColumns = []
                      SectionHeaders = Set.empty
                      Dividers = Set.empty
                      ActivateOnClick = true
                      ActiveWhenUnfocused = false
                      ViewKey = Some(panel.listViewKey PanelListSlot.Main)
                      Selected = focusedIndex
                      OnFocus =
                        fun index ->
                            if index >= 0 && index < rowsArray.Length && rowsArray[index].id <> "" then
                                changePage (PanelAction.SetFocusedSession(Some rowsArray[index].id))
                      OnActivate =
                        fun index ->
                            if index >= 0 && index < rowsArray.Length then
                                let choice = rowsArray[index]
                                dispatch (ClientAction.OpenBrowserSession(Some choice.id, focusedSessionId)) }
                |> Ui.key
                    { panel = panel.name
                      slot = PanelListSlot.Main }
                        .terminalKey
                |> Ui.fixedHeight sessionListHeight
                |> Ui.bind (TerminalKeys.configureControl)
                |> Ui.bind (fun bindings ->
                    bindings.Bind(
                        KeyPress.Of Key.Right,
                        (fun () -> dispatch (ClientAction.OpenBrowserSession(None, focusedSessionId)))
                    ))

        sessionList

    let private attentionDestination (state: ClientSnapshot) (sessionRows: SessionListEntry list) (id: string) =
        let snapshot = state.sessions.TryFind id
        let listed = sessionRows |> List.tryFind (fun entry -> entry.snapshot.session = id)

        let blocked = ClientState.blockedCalls id state |> List.tryHead |> Option.map _.call

        let needsAttention =
            blocked.IsSome
            || (snapshot
                |> Option.exists (fun selected -> selected.state = SessionRunState.Waiting))
            || (listed |> Option.exists (fun row -> row.priority = 0L))

        if needsAttention then
            Some(
                match blocked with
                | Some call -> SessionDestination.Call call
                | None -> SessionDestination.Panel PanelKind.Status
            )
        else
            None

    let private sessionActions
        (frame: PanelRenderFrame)
        (sessionRows: SessionListEntry list)
        (expandedSessions: Set<string>)
        (values: SessionListRow list)
        focusedSessionId
        cursor
        =
        let state = frame.state
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        let button = renderButton frame

        let footerButtons =
            [ match
                  focusedSessionId
                  |> Option.bind (fun id -> values |> List.tryFind (fun row -> row.id = id))
              with
              | Some selected when selected.hasChildren ->
                  yield
                      button
                          PanelButton.ToggleChildren
                          (if expandedSessions.Contains selected.id then
                               "Hide children"
                           else
                               "Show children")
                          (fun () -> changePage (PanelAction.ToggleExpandedSession selected.id))
              | _ -> ()

              match
                  focusedSessionId
                  |> Option.bind (fun id ->
                      attentionDestination state sessionRows id |> Option.map (fun dest -> id, dest))
              with
              | Some(id, destination) ->
                  yield
                      button PanelButton.OpenAttentionReason "View alert" (fun () ->
                          if
                              id
                              <> (ClientState.selectedSession state
                                  |> Option.map _.session
                                  |> Option.defaultValue "")
                          then
                              dispatch (ClientAction.VisitSession(id, destination))
                          else
                              match destination with
                              | SessionDestination.Call call -> dispatch (ClientAction.OpenCall call)
                              | SessionDestination.Panel panel -> dispatch (ClientAction.OpenPanel panel))
              | None -> ()

              match ClientState.selectedSession state with
              | Some { state = SessionRunState.Closed
                       parent = Some parent
                       session = child } ->
                  yield
                      button PanelButton.FollowUpParent "Follow up in parent" (fun () ->
                          renderDispatchMany
                              frame
                              [ ClientAction.SelectSession parent
                                ClientAction.AppendToComposer(parent, "Regarding child Session " + child + ": ") ])
              | _ -> ()

              for id in Option.toList focusedSessionId do
                  if values |> List.exists (fun row -> row.id = id) then
                      yield
                          button (PanelButton.Detail "delete") "Delete" (fun () ->
                              dispatch (ClientAction.Detail(DetailAction.ConfirmSessionDelete id)))

              for cursor in Option.toList cursor do
                  yield
                      button PanelButton.MoreSessions "Load more" (fun () ->
                          dispatch (ClientAction.SearchSessions(Some cursor))) ]

        footerButtons

    let view (frame: PanelRenderFrame) header (browser: SessionBrowserState) =
        let state = frame.state
        let panel = frame.panel
        let width = frame.width
        let height = frame.height
        let dispatch = renderDispatch frame

        let query = ClientState.sessionQueryText panel

        let sessionRows =
            panel.sessionPage
            |> Option.map _.entries
            |> Option.defaultValue []
            |> List.filter (fun entry -> ClientState.sessionSearchMatches query entry state)

        let expandedSessions = browser.expandedSessions

        let searchBox =
            renderPageEntryAccept frame "Search…" PanelField.SessionQuery "" (fun () ->
                dispatch (ClientAction.SearchSessions None))

        [ yield searchBox

          let values = SessionListPresentation.rows state sessionRows expandedSessions

          let valueIds = values |> List.map _.id |> Set.ofList

          let focusedSessionId =
              browser.focusedSessionId
              |> Option.orElseWith (fun () ->
                  ClientState.selectedSession state
                  |> Option.map _.session
                  |> Option.filter valueIds.Contains
                  |> Option.orElseWith (fun () -> values |> List.tryHead |> Option.map _.id))

          let footerButtons =
              sessionActions
                  frame
                  sessionRows
                  expandedSessions
                  values
                  focusedSessionId
                  (ClientState.sessionSearchCursor panel browser)

          let actions =
              match browser.deletion with
              | None -> buttons footerButtons
              | Some deletion ->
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

                  Ui.vertical
                      [ mutedNote frame (name + " · " + warning)
                        buttons
                            [ renderButton frame (PanelButton.Detail "confirm-delete") label (fun () ->
                                  dispatch (ClientAction.Detail DetailAction.DeleteSession))
                              renderButton frame (PanelButton.Detail "cancel-delete") "Cancel" (fun () ->
                                  dispatch (ClientAction.Detail DetailAction.CancelSessionDelete)) ] ]

          let hint = renderMenuHint frame "↑↓ chats · Enter search or open · Esc back"

          let usedRows =
              (searchBox :: actions :: hint :: header)
              |> List.sumBy (fun row -> UiMeasure.height row width)

          let sessionListHeight = max 1 (height - usedRows)

          let unavailable =
              match focusedSessionId with
              | Some id when not (Set.contains id valueIds) ->
                  [ { id = ""
                      label = "Selected Session is unavailable. Move to a Session to continue."
                      hasChildren = false } ]
              | _ -> []

          let displayedValues = unavailable @ values

          let focusedIndex =
              match focusedSessionId with
              | Some id when not (Set.contains id valueIds) -> 0
              | Some id ->
                  values
                  |> List.tryFindIndex (fun row -> row.id = id)
                  |> Option.map (fun index -> index + unavailable.Length)
                  |> Option.defaultValue 0
              | None -> 0

          yield renderSessionList frame displayedValues focusedIndex sessionListHeight focusedSessionId

          if browser.deletion.IsSome || not footerButtons.IsEmpty then
              yield actions

          yield hint ]
