namespace Galatea.Tui

open System
open System.IO
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal SessionsPanel =
    let private renderSessionDetails
        (frame: PanelRenderFrame)
        (sessionRows: SessionListEntry list)
        (focusedSessionId: string option)
        (valueIds: Set<string>)
        =
        let state = frame.state
        let width = frame.width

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
                    if row.activity <> "" then
                        panelValue (sessionState row.snapshot.state).tone row.activity
                    else
                        snapshot
                        |> Option.map (fun session -> sessionState session.state)
                        |> Option.defaultValue (attention "Activity unavailable")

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
                        subdued "None (top-level Session)"
                    else
                        emphasized (compactId parent)

                let preview =
                    snapshot
                    |> Option.map _.preview
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    |> Option.defaultValue (row.snapshot.preview)
                    |> fun value -> Regex.Replace(value, @"\s+", " ").Trim()

                let pairs =
                    [ "ID", emphasized (compactId id)
                      "Directory", plain directory
                      "Activity", activity
                      "Parent", parent
                      if preview <> "" then
                          let columns = if width >= 100 then 120 else max 12 (width - 12)

                          let excerpt = ClientChrome.abbreviate columns preview

                          "Excerpt", plain excerpt ]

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

    let private renderSessionFooter
        (frame: PanelRenderFrame)
        (sessionRows: SessionListEntry list)
        (expandedSessions: Set<string>)
        (values: SessionListRow list)
        focusedSessionId
        (followUpParent: SessionSnapshot option)
        cursor
        fetch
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
                      button PanelButton.OpenAttentionReason "Open attention reason" (fun () ->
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

              match
                  followUpParent
                  |> Option.bind (fun selected -> selected.parent |> Option.map (fun parent -> selected, parent))
              with
              | Some(selected, parent) ->
                  yield
                      button PanelButton.FollowUpParent "Follow up in parent" (fun () ->
                          renderDispatchMany
                              frame
                              [ ClientAction.SelectSession parent
                                ClientAction.AppendToComposer(
                                    parent,
                                    "Regarding child Session " + selected.session + ": "
                                ) ])
              | None -> ()

              if cursor <> "" then
                  yield button PanelButton.MoreSessions "More sessions" (fun () -> fetch (Some cursor)) ]

        [ if not footerButtons.IsEmpty then
              yield (buttons footerButtons)

          yield (renderMenuHint frame "Up/Down select · Enter open · Esc back") ]

    let view (frame: PanelRenderFrame) header (browser: SessionBrowserState) =
        let state = frame.state
        let panel = frame.panel
        let width = frame.width
        let height = frame.height
        let dispatch = renderDispatch frame

        let sessionRows = browser.page |> Option.map _.entries |> Option.defaultValue []

        let expandedSessions = browser.expandedSessions
        let sessionQuery = ClientEditors.pageText panel PanelField.SessionQuery ""

        let directoryFilter = ClientEditors.pageText panel PanelField.DirectoryFilter ""

        let stateFilter = browser.stateFilter
        let button = renderButton frame
        let sessionPage = browser.page

        let fetch cursor =
            dispatch (ClientAction.SearchSessions cursor)

        let searchBox =
            renderPageEntryAccept frame "Search" PanelField.SessionQuery sessionQuery (fun () -> fetch None)

        let directoryBox =
            renderPageEntryAccept frame "Directory (exact)" PanelField.DirectoryFilter directoryFilter (fun () ->
                fetch None)

        let controls =
            [ if width >= 52 then
                  yield
                      (Ui.horizontal
                          [ searchBox |> Ui.fillWidth
                            Ui.text " " |> Ui.fixedWidth 2
                            directoryBox |> Ui.fillWidth ])
              else
                  yield (searchBox)
                  yield (directoryBox)

              yield
                  (buttons
                      [ button
                            PanelButton.ToggleAttention
                            (if browser.attentionOnly then
                                 "Attention only: on"
                             else
                                 "Attention only: off")
                            (fun () -> dispatch ClientAction.ToggleSessionAttention)
                        button
                            PanelButton.CycleSessionState
                            ("State: " + (stateFilter |> Option.map _.key |> Option.defaultValue "all"))
                            (fun () -> dispatch ClientAction.CycleSessionState)
                        button PanelButton.NewSession "New session" (fun () -> dispatch (ClientAction.NewSession(""))) ]) ]

        [ yield! controls

          // The retained set records disclosures the user has opened.
          let values = SessionListPresentation.rows state sessionRows expandedSessions


          let valueIds = values |> List.map _.id |> Set.ofList

          let focusedSessionId =
              browser.focusedSessionId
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
              |> Option.filter (fun selected -> selected.parent.IsSome && selected.state = SessionRunState.Closed)

          let cursor = sessionPage |> Option.bind _.cursor |> Option.defaultValue ""

          let selectedDetails =
              renderSessionDetails frame sessionRows focusedSessionId valueIds

          let needsAttention =
              focusedSessionId
              |> Option.exists (fun id -> (attentionDestination state sessionRows id).IsSome)

          let hasFooterButtons =
              showChildren || needsAttention || followUpParent.IsSome || cursor <> ""

          let footerRows = (if hasFooterButtons then 1 else 0) + 1

          let usedRows = (header @ controls) |> List.sumBy (fun r -> UiMeasure.height r width)
          let availableRows = height - usedRows - footerRows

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

              yield
                  (Ui.horizontal
                      [ sessionList |> Ui.fixedWidth listWidth
                        details
                        |> Ui.scroll
                        |> Ui.key (PanelControlKey.scroll panel.name PanelScroll.SessionDetails)
                        |> Ui.fillWidth ]
                   |> Ui.fixedHeight sessionListHeight)
          | Some(details, _) when detailRows > 0 ->
              yield (sessionList)
              yield (details.FixedHeight detailRows)
          | _ -> yield sessionList

          yield!
              renderSessionFooter frame sessionRows expandedSessions values focusedSessionId followUpParent cursor fetch ]
