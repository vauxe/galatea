namespace Galatea.Tui

open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SessionsPanel =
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

    let view (frame: PanelRenderFrame) (browser: SessionBrowserState) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let query = ClientState.sessionQueryText panel

        let sessionRows =
            panel.sessionPage
            |> Option.map _.entries
            |> Option.defaultValue []
            |> List.filter (fun entry -> ClientState.sessionSearchMatches query entry state)

        let values = SessionListPresentation.rows state sessionRows browser.expandedSessions
        let valueIds = values |> List.map _.id |> Set.ofList

        let focused =
            browser.focusedSessionId
            |> Option.orElseWith (fun () ->
                ClientState.selectedSession state
                |> Option.map _.session
                |> Option.filter valueIds.Contains
                |> Option.orElseWith (fun () -> values |> List.tryHead |> Option.map _.id))

        let unavailable =
            match focused with
            | Some id when not (valueIds.Contains id) ->
                [ { id = ""
                    label = "Selected Session is unavailable. Move to a Session to continue."
                    hasChildren = false } ]
            | _ -> []

        let rows = unavailable @ values

        let selected =
            rows
            |> List.tryFindIndex (fun row -> Some row.id = focused)
            |> Option.defaultValue 0

        let cursor = ClientState.sessionSearchCursor panel browser

        let canAct = browser.deletion.IsNone

        let delete (row: SessionListRow) =
            dispatch (ClientAction.Detail(DetailAction.ConfirmSessionDelete row.id))

        let visit (row: SessionListRow) destination =
            dispatch (ClientAction.VisitSession(row.id, destination))

        let followUp =
            match ClientState.selectedSession state with
            | Some { state = SessionRunState.Closed
                     parent = Some parent
                     session = child } when canAct ->
                Some(fun () ->
                    renderDispatchMany
                        frame
                        [ ClientAction.SelectSession parent
                          ClientAction.AppendToComposer(parent, "Regarding child Session " + child + ": ") ])
            | _ -> None

        let toggleTree (row: SessionListRow) =
            renderChangePage frame (PanelAction.ToggleExpandedSession row.id)

        let more cursor () =
            dispatch (ClientAction.SearchSessions(Some cursor))

        let controls =
            [ if canAct then
                  match List.tryItem selected rows with
                  | Some row when row.id <> "" ->
                      yield renderButton frame PanelButton.Delete "Delete…" (fun () -> delete row)

                      for destination in Option.toList (attentionDestination state sessionRows row.id) do
                          yield
                              renderButton frame PanelButton.VisitAttention "Inspect attention" (fun () ->
                                  visit row destination)
                  | _ -> ()

                  for follow in Option.toList followUp do
                      yield renderButton frame PanelButton.FollowUp "Follow up" follow

                  for cursor in Option.toList cursor do
                      yield renderButton frame PanelButton.MoreResults "More" (more cursor) ]

        let actionBar = renderActions frame controls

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

        let list =
            if rows.IsEmpty then
                mutedNote
                    frame
                    (if panel.request.IsSome then
                         "Loading Sessions…"
                     elif panel.notice.IsSome then
                         "Session search failed. Check the error above and search again."
                     else
                         "No matching Sessions.")
                |> Ui.focusable
            else
                Ui.listBox
                    { Items = rows |> List.map (fun row -> safeDisplay row.label)
                      ValueColumns = []
                      SectionHeaders = Set.empty
                      Dividers = Set.empty
                      ActivateOnClick = canAct
                      ActiveWhenUnfocused = false
                      ViewKey = Some(panel.listViewKey PanelListSlot.Main)
                      Selected = selected
                      OnFocus =
                        fun index ->
                            rows
                            |> List.tryItem index
                            |> Option.filter (fun row -> row.id <> "")
                            |> Option.iter (fun row ->
                                renderChangePage frame (PanelAction.SetFocusedSession(Some row.id)))
                      OnActivate =
                        fun index ->
                            rows
                            |> List.tryItem index
                            |> Option.filter (fun row -> row.id <> "")
                            |> Option.iter (fun row -> dispatch (ClientAction.OpenBrowserSession(Some row.id, focused))) }
                |> Ui.pointerRows (rows |> List.map (fun row -> Some row.id))

        PanelContent.build {

            yield
                list
                |> Ui.key (PanelControlKey.list panel.name PanelListSlot.Main)
                |> Ui.fixedHeight listHeight
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureControl bindings

                    let current () =
                        bindings.SelectedListIndex()
                        |> Option.bind (fun index -> List.tryItem index rows)
                        |> Option.filter (fun row -> row.id <> "")

                    let withRow action () =
                        if browser.deletion.IsNone then
                            current () |> Option.iter action

                    let children expanded =
                        withRow (fun row ->
                            if row.hasChildren && browser.expandedSessions.Contains row.id <> expanded then
                                toggleTree row)

                    bindings.Bind(KeyPress.Of Key.Left, children false)
                    bindings.Bind(KeyPress.Of Key.Right, children true)

                    bindings.ListClick <-
                        Some(fun index args ->
                            let row = rows[index]
                            let marker = row.label.IndexOfAny([| '▾'; '▸' |])

                            if
                                canAct
                                && row.hasChildren
                                && args.LocalColumn = 2 + TextWidth.measure (row.label.Substring(0, marker))
                            then
                                toggleTree row
                                true
                            else
                                false)

                    bindings.Bind("D", withRow delete)

                    bindings.Bind(
                        "A",
                        withRow (fun row -> attentionDestination state sessionRows row.id |> Option.iter (visit row))
                    )

                    for follow in Option.toList followUp do
                        bindings.Bind("F", follow)

                    bindListFilter frame PanelField.SessionQuery bindings

                    if canAct then
                        for cursor in Option.toList cursor do
                            bindings.Bind("M", more cursor))

            if not confirmation.IsEmpty then
                yield Ui.vertical confirmation |> Ui.key (panel.name.key + ":actions")
            elif not controls.IsEmpty then
                yield actionBar

            yield
                renderMenuHint
                    frame
                    (if browser.deletion.IsSome then
                         "Tab switch · Enter confirm focused · Esc cancel"
                     else
                         "↑↓ select · Enter open · ←→ children · d delete · / search · Esc close"
                         + (if cursor.IsSome then " · m more" else ""))
        }
