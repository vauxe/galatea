namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SessionsPanel =
    let renderSessionDetails (frame: PanelRenderFrame) (focusedSessionId: string option) (valueIds: Set<string>) =
        let state = frame.state
        let panel = frame.panel
        let width = frame.width

        let sessionRows =
            panel.sessionPage |> Option.map _.entries |> Option.defaultValue []


        focusedSessionId
        |> Option.filter valueIds.Contains
        |> Option.bind (fun id ->
            sessionRows
            |> List.tryFind (fun entry -> entry.snapshot.session = id)
            |> Option.map (fun row ->
                let snapshot = state.sessions.TryFind id

                let binding = row.snapshot.binding

                let title =
                    snapshot
                    |> Option.bind _.title
                    |> Option.defaultValue (SessionDisplay.listed row)

                let directory =
                    snapshot
                    |> Option.map (fun session -> session.binding.workdir)
                    |> Option.defaultValue (binding.workdir)

                let activity =
                    row.activity
                    |> fun value ->
                        if value <> "" then
                            value
                        else
                            snapshot
                            |> Option.map (fun session -> session.state.key)
                            |> Option.defaultValue "Activity unavailable"

                let parent =
                    snapshot
                    |> Option.bind _.parent
                    |> Option.defaultValue ((row.snapshot.parent |> Option.defaultValue ""))

                let compactId (raw: string) =
                    if raw.Length > 28 then
                        raw.Substring(0, 14) + "…" + raw.Substring(raw.Length - 8)
                    else
                        raw

                let parent =
                    if parent = "" then
                        "None (top-level Session)"
                    else
                        compactId parent

                let preview =
                    snapshot
                    |> Option.map _.preview
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    |> Option.defaultValue (row.snapshot.preview)
                    |> fun value -> Regex.Replace(value, @"\s+", " ").Trim()

                let pairs =
                    [ "ID", compactId id
                      "Directory", directory
                      "Activity", activity
                      "Parent", parent
                      if preview <> "" then
                          let columns = if width >= 100 then 120 else max 12 (width - 12)

                          let excerpt = ClientChrome.abbreviateWithSymbols false columns preview

                          "Excerpt", excerpt ]

                let card =
                    Ui.vertical
                        [ renderSectionHeader frame ("Selected Session · " + title)
                          renderKvGrid frame pairs ]

                card, 1 + pairs.Length))

    let renderSessionList
        (frame: PanelRenderFrame)
        (displayedValues: SessionListRow list)
        focusedIndex
        sessionListHeight
        focusedSessionId
        =
        let current = frame.actions.current

        let panel = frame.panel
        let dispatch = renderDispatch frame
        let pageModel = renderPageModel frame
        let changePage = renderChangePage frame

        let rowsArray = List.toArray displayedValues

        let openSession id =
            let latest = current ()
            let model = pageModel ()
            let currentFocus = model.focusedSessionId |> Option.orElse focusedSessionId

            if
                id <> ""
                && (latest.panel
                    |> Option.bind _.sessionPage
                    |> Option.exists (fun page ->
                        page.entries |> List.exists (fun entry -> entry.snapshot.session = id)))
                && currentFocus = Some id
            then
                dispatch (ClientAction.SelectSession id)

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
                    { Items = displayedValues |> List.map _.label
                      ValueColumns = []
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
                                openSession choice.id }
                |> Ui.key
                    { panel = panel.name
                      slot = PanelListSlot.Main }
                        .terminalKey
                |> Ui.fixedHeight sessionListHeight
                |> Ui.bind (TerminalKeys.configureControl)
                |> Ui.bind (fun bindings ->
                    bindings.Bind(
                        KeyPress.Of Key.Right,
                        (fun () ->
                            let model = pageModel ()
                            let focused = model.focusedSessionId |> Option.orElse focusedSessionId
                            focused |> Option.iter openSession)
                    ))

        sessionList

    let private attentionDestination (state: ClientSnapshot) (sessionRows: SessionListEntry list) (id: string) =
        let snapshot = state.sessions.TryFind id
        let listed = sessionRows |> List.tryFind (fun entry -> entry.snapshot.session = id)

        let blocked =
            snapshot
            |> Option.bind (fun selected -> selected.blocked_calls |> List.tryHead)
            |> Option.orElseWith (fun () ->
                state.calls
                |> Map.toSeq
                |> Seq.map snd
                |> Seq.tryFind (fun call -> call.session = id && call.state = CallRunState.Blocked)
                |> Option.map _.call)

        let waiting =
            snapshot
            |> Option.bind _.goal
            |> Option.exists (fun goal -> goal.state = GoalRunState.Waiting)

        let needsAttention =
            blocked.IsSome
            || waiting
            || (snapshot
                |> Option.exists (fun selected ->
                    selected.state = SessionRunState.Paused
                    || selected.state = SessionRunState.Stopped))
            || (listed |> Option.exists (fun row -> row.priority = 0L))

        if needsAttention then
            Some(
                match blocked with
                | Some call -> ClientAction.OpenCall call
                | None when waiting -> ClientAction.OpenPanel PanelKind.Goal
                | None -> ClientAction.OpenPanel PanelKind.Status
            )
        else
            None

    let renderSessionFooter
        (frame: PanelRenderFrame)
        (values: SessionListRow list)
        focusedSessionId
        (followUpParent: SessionSnapshot option)
        cursor
        fetch
        =
        let current = frame.actions.current

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        let sessionRows =
            panel.sessionPage |> Option.map _.entries |> Option.defaultValue []

        let expandedSessions = panel.view.expandedSessions
        let button = renderButton frame

        let footerButtons =
            [ match
                  focusedSessionId
                  |> Option.bind (fun id -> values |> List.tryFind (fun row -> row.id = id))
              with
              | Some selected when selected.hasChildren ->
                  yield
                      button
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
                      button "Open attention reason" (fun () ->
                          if
                              id
                              <> (ClientState.selectedSession (current ())
                                  |> Option.map _.session
                                  |> Option.defaultValue "")
                          then
                              dispatch (ClientAction.VisitSession(id, destination))
                          else
                              dispatch destination)
              | None -> ()

              match
                  followUpParent
                  |> Option.bind (fun selected -> selected.parent |> Option.map (fun parent -> selected, parent))
              with
              | Some(selected, parent) ->
                  yield
                      button "Follow up in parent" (fun () ->
                          dispatch (ClientAction.SelectSession parent)

                          dispatch (
                              ClientAction.AppendToComposer(
                                  parent,
                                  "Regarding child Session " + selected.session + ": "
                              )
                          ))
              | None -> ()

              if cursor <> "" then
                  yield button "More sessions" (fun () -> fetch (Some cursor)) ]

        if not footerButtons.IsEmpty then
            rows.Add(buttons footerButtons)

        rows.Add(renderMenuHint frame "Up/Down select · Enter open · Esc back")

    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let width = frame.width
        let height = frame.height
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let pageModel = renderPageModel frame
        let changePage = renderChangePage frame

        let sessionRows =
            panel.sessionPage |> Option.map _.entries |> Option.defaultValue []

        let expandedSessions = panel.view.expandedSessions
        let sessionQuery = ClientEditors.pageText panel PanelField.SessionQuery "" state

        let directoryFilter =
            ClientEditors.pageText panel PanelField.DirectoryFilter "" state

        let stateFilter = panel.view.stateFilter
        let button = renderButton frame
        let sessionPage = panel.sessionPage

        let fetch (cursor: string option) =
            dispatch (
                ClientAction.QuerySessions
                    { renderSessionQuery frame () with
                        cursor = cursor }
            )

        let searchBox =
            renderPageEntryAccept frame "Search" PanelField.SessionQuery sessionQuery (fun () -> fetch None)

        let directoryBox =
            renderPageEntryAccept frame "Directory (exact)" PanelField.DirectoryFilter directoryFilter (fun () ->
                fetch None)

        if width >= 52 then
            rows.Add(
                Ui.horizontal
                    [ searchBox |> Ui.fillWidth
                      Ui.text " " |> Ui.fixedWidth 2
                      directoryBox |> Ui.fillWidth ]
            )
        else
            rows.Add(searchBox)
            rows.Add(directoryBox)

        rows.Add(
            buttons
                [ button
                      (if panel.view.attentionOnly then
                           "Attention only: on"
                       else
                           "Attention only: off")
                      (fun () ->
                          changePage (PanelAction.SetAttentionOnly(not (pageModel ()).attentionOnly))
                          dispatch (ClientAction.QuerySessions(renderSessionQuery frame ())))
                  button ("State: " + (stateFilter |> Option.map _.key |> Option.defaultValue "all")) (fun () ->
                      let choices =
                          [ None
                            Some SessionRunState.Blocked
                            Some SessionRunState.Running
                            Some SessionRunState.Runnable
                            Some SessionRunState.Paused
                            Some SessionRunState.Stopped
                            Some SessionRunState.Waiting
                            Some SessionRunState.Idle
                            Some SessionRunState.Ended ]

                      let index = choices |> List.findIndex ((=) (pageModel ()).stateFilter)
                      changePage (PanelAction.SetStateFilter choices[(index + 1) % choices.Length]))
                  button "New session" (fun () -> dispatch (ClientAction.NewSession(Guid.NewGuid().ToString("N")))) ]
        )

        // The retained set records disclosures the user has opened.
        let values =
            SessionListPresentation.rowsWithSymbols false state sessionRows expandedSessions
            |> List.map (fun row ->
                { row with
                    label = safeDisplay row.label })

        let valueIds = values |> List.map _.id |> Set.ofList

        let focusedSessionId =
            panel.view.focusedSessionId
            |> Option.orElseWith (fun () ->
                ClientState.selectedSession state
                |> Option.map _.session
                |> Option.filter valueIds.Contains
                |> Option.orElseWith (fun () -> values |> List.tryHead |> Option.map _.id))

        let selectedRow =
            focusedSessionId
            |> Option.bind (fun id -> values |> List.tryFind (fun row -> row.id = id))

        let showChildren = selectedRow |> Option.exists _.hasChildren

        let followUpParent =
            ClientState.selectedSession state
            |> Option.filter (fun selected -> selected.parent.IsSome && selected.state = SessionRunState.Ended)

        let cursor = sessionPage |> Option.bind _.cursor |> Option.defaultValue ""

        let selectedDetails = renderSessionDetails frame focusedSessionId valueIds

        let needsAttention =
            focusedSessionId
            |> Option.exists (fun id -> (attentionDestination state sessionRows id).IsSome)

        let hasFooterButtons =
            showChildren || needsAttention || followUpParent.IsSome || cursor <> ""

        let footerRows = (if hasFooterButtons then 1 else 0) + 1

        let usedRows = rows |> Seq.sumBy (fun r -> UiMeasure.height r width)
        let availableRows = defaultArg height 18 - usedRows - footerRows

        let detailRows =
            match selectedDetails with
            | Some(_, count) when width < 100 && availableRows - count >= 4 -> count
            | _ -> 0

        let sessionListHeight = max 1 (availableRows - detailRows)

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


        let sessionList =
            renderSessionList frame displayedValues focusedIndex sessionListHeight focusedSessionId

        match selectedDetails with
        | Some(details, _) when width >= 100 ->
            let listWidth = max 44 (width / 2)

            rows.Add(
                Ui.horizontal
                    [ sessionList |> Ui.fixedWidth listWidth
                      details
                      |> Ui.scroll
                      |> Ui.key (PanelControlKey.scroll panel.name "session-details")
                      |> Ui.fillWidth ]
                |> Ui.fixedHeight sessionListHeight
            )
        | Some(details, _) when detailRows > 0 ->
            rows.Add(sessionList)
            rows.Add(details.FixedHeight detailRows)
        | _ -> rows.Add sessionList

        renderSessionFooter frame values focusedSessionId followUpParent cursor fetch
