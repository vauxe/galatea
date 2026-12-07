namespace Galatea.Tui

open System.Collections.Immutable
open System
open System.Collections.Generic
open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

type SessionListRow =
    {
        id: string
        label: string
        ranges: (int * int * ListRangeStyle) list
        hasChildren: bool
    }

    override this.ToString() = this.label

module HubRows =
    let rows (palette: TerminalPalette) width (entries: SessionListEntry list) (expanded: Set<string>) =
        let known = entries |> List.map _.snapshot.session |> Set.ofList
        let childrenByParent = entries |> List.groupBy _.snapshot.parent |> Map.ofList

        let children parent =
            childrenByParent.TryFind(Some parent) |> Option.defaultValue []

        let rec visibleChildren ancestors guides parent =
            let ancestors = Set.add parent ancestors

            let siblings =
                children parent
                |> List.filter (fun item -> not (ancestors.Contains item.snapshot.session))

            siblings
            |> List.mapi (fun index item -> item, index = siblings.Length - 1)
            |> List.collect (fun (item, isLast) ->
                let id = item.snapshot.session

                if Set.contains id expanded then
                    (item, guides, isLast)
                    :: visibleChildren ancestors (guides + (if isLast then "   " else "│  ")) id
                else
                    [ item, guides, isLast ])

        entries
        |> List.filter (fun item ->
            let parent = item.snapshot.parent |> Option.defaultValue ""
            parent = "" || not (Set.contains parent known))
        |> List.collect (fun item ->
            let id = item.snapshot.session

            if Set.contains id expanded then
                (item, "", false) :: visibleChildren Set.empty "" id
            else
                [ item, "", false ])
        |> List.map (fun (item, guides, isLast) ->
            let id = item.snapshot.session
            let child = item.snapshot.parent.IsSome

            let childCount = children id |> List.length

            let marker =
                if childCount > 0 then
                    if Set.contains id expanded then "▾ " else "▸ "
                elif child then
                    ""
                else
                    "  "

            let branch = if isLast then "╰─" else "├─"

            let prefix =
                if child then
                    " " + guides + branch + " " + marker
                else
                    marker

            let muted = Some palette.Muted
            let activity = ClientChrome.singleLine item.activity

            let activityColor =
                match item.snapshot.state with
                | SessionRunState.Running -> Some palette.Accent
                | SessionRunState.Waiting -> Some palette.Attention
                | _ -> muted

            let workspace, path, detail =
                match item.snapshot.workspace with
                | WorkspaceSnapshot.Worktree(_, _, _, _, state, diff, access) ->
                    Some($"Worktree · {access.key} · {state.key}"), None, diff |> Option.map ClientChrome.singleLine
                | other -> None, WorkspaceSnapshot.directory other, None

            let title = SessionDisplay.listed item |> safeDisplay

            let excerpt =
                if
                    item.snapshot.title.IsSome
                    && not (String.IsNullOrWhiteSpace item.snapshot.preview)
                then
                    Some(SessionDisplay.name None item.snapshot.preview |> safeDisplay)
                else
                    None

            let separator = " · "
            let separatorWidth = TextWidth.measure separator

            let metadata =
                [
                    let location =
                        path
                        |> Option.map (ClientChrome.directory Int32.MaxValue)
                        |> Option.defaultValue "no workspace"

                    defaultArg workspace location, (if workspace.IsSome then Some palette.Accent else muted)

                    for text in Option.toList detail @ Option.toList excerpt do
                        text, muted
                ]

            let available =
                max 0 (width - 2 - TextWidth.measure (prefix + separator + activity))

            let metadataWidth =
                metadata
                |> List.sumBy (fun (text, _) -> separatorWidth + TextWidth.measure text)

            let title =
                ClientChrome.abbreviate (max (available / 2) (available - metadataWidth)) title

            let mutable remaining = available - TextWidth.measure title
            let mutable demand = metadataWidth

            let label, ranges =
                styledLabel
                    [
                        if child then
                            " ", None

                            for index in 0 .. guides.Length / 3 - 1 do
                                if guides[index * 3] = '│' then
                                    let color = palette.IndentGuides[index % palette.IndentGuides.Length]
                                    "│", (if color = Default then None else Some color)
                                    "  ", None
                                else
                                    "   ", None

                            branch,
                            (if palette.TreeGuide = Default then
                                 None
                             else
                                 Some palette.TreeGuide)

                            " ", None

                        marker, None
                        title, None
                        separator, muted
                        activity, activityColor

                        for index, (text, color) in List.indexed metadata do
                            demand <- demand - separatorWidth - TextWidth.measure text
                            let slots = min (remaining / (separatorWidth + 1)) (metadata.Length - index)

                            if slots > 0 then
                                let share = max (remaining / slots) (remaining - demand) - separatorWidth

                                let text =
                                    match path, index with
                                    | Some directory, 0 -> ClientChrome.directory share directory
                                    | _ -> ClientChrome.abbreviate share text

                                remaining <- remaining - separatorWidth - TextWidth.measure text
                                separator + text, color
                    ]

            {
                id = id
                label = label
                ranges = ranges
                hasChildren = childCount > 0
            })

module internal Hub =
    let private rowKey =
        function
        | HubRowId.Group id -> "group:" + id
        | HubRowId.Session id -> "session:" + id
        | HubRowId.MoreSessions cursor -> "more:" + cursor
        | HubRowId.Presets -> "presets"
        | HubRowId.NewGroup -> "new-group"


    let private attentionDestination (state: ClientSnapshot) id =
        let snapshot = HubActions.session id state
        let listed = state.sessions.row id

        let blocked =
            ClientState.blockedCalls id state |> List.tryHead |> Option.map _.reference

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

    let private groupLabel (palette: TerminalPalette) (group: GroupSummary) =
        let metadata = $" · {group.member_count} members"

        styledLabel
            [
                group.title, None
                (if group.archived then
                     metadata + " · Archived"
                 else
                     metadata),
                Some palette.Muted
            ]

    let private sessionEntries query browser index =
        HubModel.rows index browser
        |> List.filter (fun entry -> HubActions.sessionSearchMatches query entry browser)

    let private view (frame: PanelRenderFrame) (browser: HubModel) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let query = browser.filter.Text.Trim()
        let canAct = browser.confirmation.IsNone
        let groups = ClientGroups.matchingGroups (HubModel.query browser).query state

        let newGroup = Some(HubRowId.NewGroup), "+ New group…", []
        let presets = Some HubRowId.Presets, "Create from preset…", []

        let cursor = HubModel.cursor panel.request.IsSome browser

        let sessionRows = sessionEntries query browser state.sessions

        let values =
            HubRows.rows frame.palette frame.width sessionRows browser.expandedSessions

        let sessions = values |> List.map (fun row -> row.id, row) |> Map.ofList

        let groupRows =
            match groups, state.groupListError with
            | [], _ when ClientGroups.groupListPending state -> [ None, "Loading groups…", [] ]
            | [], _ when not state.connected -> [ None, "Reconnect to load groups", [] ]
            | [], Some reason -> [ None, "Group search failed · " + reason, [] ]
            | [], None when query = "" -> [ newGroup; presets ]
            | _ ->
                [
                    for group in groups do
                        let label, ranges = groupLabel frame.palette group
                        Some(HubRowId.Group group.group_id), label, ranges
                    if groups.IsEmpty then
                        None, "No matching groups.", []
                    newGroup
                    presets
                ]

        let sessionItems =
            [
                for row in values do
                    yield Some(HubRowId.Session row.id), row.label, row.ranges
                if values.IsEmpty then
                    yield
                        None,
                        (if panel.request.IsSome then "Loading sessions…"
                         elif not state.connected then "Reconnect to load sessions."
                         elif panel.notice.IsSome then "Session search failed."
                         else "No matching sessions."),
                        []
                for token in Option.toList cursor do
                    yield Some(HubRowId.MoreSessions token), "More sessions…", []
            ]

        let rowId (id, _, _) = id
        let initialGroup = groupRows |> List.tryPick rowId

        let initialSession =
            ClientState.selectedSession state
            |> Option.filter (fun session -> sessions.ContainsKey session.session)
            |> Option.map (fun session -> HubRowId.Session session.session)
            |> Option.orElseWith (fun () -> sessionItems |> List.tryPick rowId)

        let initialRow =
            match browser.hubStart with
            | HubStart.Groups -> initialGroup
            | HubStart.Sessions -> initialSession
            | HubStart.Relevant when browser.attentionOnly -> initialSession
            | HubStart.Relevant -> initialSession |> Option.orElse initialGroup

        let groupSection =
            if browser.attentionOnly then
                []
            else
                (None, "Groups", []) :: groupRows

        let rows = groupSection @ ((None, "Sessions", []) :: sessionItems)
        let firstSession = groupSection.Length + 1

        let headings =
            if browser.attentionOnly then
                Set.singleton 0
            else
                set [ 0; groupSection.Length ]

        let find row =
            rows |> List.tryFindIndex (rowId >> (=) (Some row))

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
            | Some(HubRowId.MoreSessions token) when loadingMore = Some token ->
                rows @ [ None, "Loading more sessions…", [] ], rows.Length
            | Some((HubRowId.Session _ | HubRowId.MoreSessions _) as id) when (find id).IsNone ->
                let unavailable =
                    None, "Selected Session is unavailable. Move to a session to continue.", []

                List.insertAt firstSession unavailable rows, firstSession
            | _ ->
                let fallback =
                    if browser.hubStart = HubStart.Sessions then
                        firstSession
                    else
                        1

                let selected =
                    focused
                    |> Option.bind find
                    |> Option.orElseWith (fun () -> initialRow |> Option.bind find)

                rows, Option.defaultValue fallback selected

        let rowAt index =
            rows |> List.tryItem index |> Option.bind rowId

        let activate =
            function
            | HubRowId.Presets -> ClientAction.Group GroupAction.ListPresets
            | HubRowId.Group id -> ClientAction.Group(GroupAction.Open id)
            | HubRowId.Session id -> ClientAction.OpenBrowserSession id
            | HubRowId.NewGroup -> ClientAction.Group(GroupAction.CreateGroup)
            | HubRowId.MoreSessions token -> ClientAction.SearchSessions(Some token)

        let confirm make id = dispatch (ClientAction.Detail(make id))

        let delete =
            function
            | HubRowId.Session id -> dispatch (ClientAction.Detail(DetailAction.ConfirmSessionDelete id))
            | _ -> ()

        let attention id =
            attentionDestination state id
            |> Option.iter (fun destination -> dispatch (ClientAction.VisitSession(id, destination)))

        let followUp id =
            HubActions.session id state
            |> Option.bind (fun session ->
                match session.state, session.parent with
                | SessionRunState.Closed, Some parent ->
                    Some(fun () ->
                        renderDispatchMany
                            frame
                            [
                                ClientAction.SelectSession parent
                                ClientAction.AppendToComposer(parent, "Regarding child Session " + id + ": ")
                            ])
                | _ -> None)

        let fallbackFollow =
            if browser.focusedRow.IsNone && state.activeGroup.IsNone then
                ClientState.selectedSession state
                |> Option.bind (fun session -> followUp session.session)
            else
                None

        let follow =
            function
            | Some(HubRowId.Session id) -> followUp id |> Option.orElse fallbackFollow
            | None -> fallbackFollow
            | _ -> None

        let toggleTree id =
            renderChangePage frame (PanelAction.ToggleExpandedSession id)

        let actionBar =
            renderActions
                frame
                [
                    if canAct then
                        match rowAt selected with
                        | Some(HubRowId.Session id) ->
                            yield renderButton frame "detail:delete" "Delete…" (fun () -> delete (HubRowId.Session id))

                            if HubActions.canClose id state then
                                yield
                                    renderButton frame "detail:close" "Close…" (fun () ->
                                        confirm DetailAction.ConfirmSessionClose id)

                            if (HubActions.applyTarget id state).IsSome then
                                yield
                                    renderButton frame "detail:apply" "Apply to repo…" (fun () ->
                                        confirm DetailAction.ConfirmWorktreeApply id)

                            if (HubActions.reclaimable id state).IsSome then
                                yield
                                    renderButton frame "detail:reclaim" "Reclaim worktree…" (fun () ->
                                        dispatch (ClientAction.Detail(DetailAction.ConfirmWorktreeReclaim id)))

                            if (attentionDestination state id).IsSome then
                                yield renderButton frame "visit-attention" "Inspect attention" (fun () -> attention id)

                        | _ -> ()

                        for action in Option.toList (follow (rowAt selected)) do
                            yield renderButton frame "follow-up" "Follow up" action
                ]

        let confirmation =
            [
                for deletion in Option.toList browser.confirmation do
                    let id, label, warning =
                        match deletion with
                        | HubConfirmation.CloseSession id ->
                            id,
                            "Close session",
                            "Close this session and any open descendants, stopping active work and sealing or reclaiming owned worktrees? History is kept."
                        | HubConfirmation.ApplyWorktree(id, _, dir) ->
                            id, "Apply to repo", $"Apply sealed worktree changes to %s{dir}? Target repo must be clean."
                        | HubConfirmation.ReclaimWorktree(id, _) ->
                            id,
                            "Reclaim worktree",
                            "Remove the managed worktree checkout from disk? Session history is kept."
                        | HubConfirmation.DeleteSession(id, false) ->
                            id, "Delete session", "Permanently delete this session, its history, and its descendants?"
                        | HubConfirmation.DeleteSession(id, true) ->
                            id,
                            "Force delete",
                            "Stop this open session and permanently delete it, its history, and its descendants?"
                        | HubConfirmation.ForceSubtree id ->
                            id,
                            "Force delete subtree",
                            "Stop the active descendants and permanently delete this entire subtree?"

                    let name =
                        HubActions.session id state
                        |> Option.map (fun s -> SessionDisplay.name s.title s.preview)
                        |> Option.defaultValue id

                    yield mutedNote frame (name + " · " + warning)

                    if panel.request.IsSome then
                        let progress =
                            match deletion with
                            | HubConfirmation.CloseSession _ -> "Closing session…"
                            | HubConfirmation.ApplyWorktree _ -> "Applying worktree…"
                            | HubConfirmation.ReclaimWorktree _ -> "Reclaiming worktree…"
                            | HubConfirmation.DeleteSession _
                            | HubConfirmation.ForceSubtree _ -> "Deleting session…"

                        yield mutedNote frame progress
                    else
                        yield
                            buttons
                                [
                                    renderButton frame "detail:confirm-delete" label (fun () ->
                                        dispatch (ClientAction.Detail DetailAction.AcceptHubConfirmation))
                                    renderButton frame "detail:cancel-delete" "Cancel" (fun () ->
                                        dispatch (ClientAction.Detail DetailAction.CancelHubConfirmation))
                                ]
            ]

        let listHeight =
            max
                1
                (frame.height
                 - (actionBar.footer |> List.sumBy (fun value -> UiMeasure.height value frame.width)))

        PanelContent.build {
            yield
                Ui.listBox
                    {
                        Items =
                            rows
                            |> Seq.map (fun (_, label, _) -> safeDisplay label)
                            |> ImmutableArray.CreateRange
                        StyledRanges =
                            rows
                            |> List.indexed
                            |> List.choose (function
                                | index, (Some(HubRowId.Session _ | HubRowId.Group _), _, ranges) -> Some(index, ranges)
                                | _ -> None)
                            |> Map.ofList
                        ValueColumns = ImmutableArray.Empty
                        SectionHeaders = headings
                        Dividers = Set.empty
                        ActivateOnClick = canAct
                        ActiveWhenUnfocused = false
                        ViewKey = Some(panel.listViewKey PanelList.Hub)
                        Selected = selected
                        OnFocus = fun index -> renderChangePage frame (PanelAction.SetHubRow(rowAt index))
                        OnActivate =
                            fun index ->
                                if canAct then
                                    rowAt index |> Option.iter (activate >> dispatch)
                    }
                |> Ui.pointerRows (rows |> List.map (rowId >> Option.map rowKey))
                |> Ui.key (panel.listViewKey PanelList.Hub)
                |> Ui.fixedHeight listHeight
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureControl bindings

                    let withRow action () =
                        if canAct then
                            bindings.SelectedListIndex() |> Option.bind rowAt |> Option.iter action

                    let session action =
                        withRow (function
                            | HubRowId.Session id -> action id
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
                            | Some(HubRowId.Session id) when canAct && sessions[id].hasChildren ->
                                let label = sessions[id].label
                                let marker = label.AsSpan().IndexOfAny('▾', '▸')

                                if args.LocalColumn = 2 + TextWidth.measureSpan (label.AsSpan(0, marker)) then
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
                                    dispatch (ClientAction.Group(GroupAction.CreateGroup))
                                | _ -> dispatch (ClientAction.NewSession "")
                    )

                    bindings.Bind(
                        "R",
                        session (fun id -> dispatch (ClientAction.Detail(DetailAction.ConfirmWorktreeReclaim id)))
                    )

                    bindings.Bind("C", session (confirm DetailAction.ConfirmSessionClose))
                    bindings.Bind("M", session (confirm DetailAction.ConfirmWorktreeApply))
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
                        dispatch (ClientAction.FocusPanelFilter FormField.HubQuery)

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
                        footer = [ Ui.vertical confirmation |> Ui.key (panel.ControlKey "confirmation") ]
                    }
            else
                yield actionBar

            yield
                renderMenuHint
                    frame
                    (if browser.confirmation.IsSome && panel.request.IsSome then
                         ""
                     elif browser.confirmation.IsSome then
                         "Tab switch · Enter confirm focused"
                     else
                         "↑↓ select · Enter open · ←→ children · n new · d delete · / search")
        }

    let presentation frame width browser =
        let count =
            browser.page
            |> Option.map (snd >> _.ids >> List.length)
            |> Option.defaultValue 0

        let header =
            renderFilterHeading
                { frame with width = width }
                "Hub"
                (if frame.panel.request.IsSome then
                     None
                 else
                     Some($"{count} items"))
                None
                FormField.HubQuery
                "/ search"
                (fun () ->
                    renderDispatchMany
                        frame
                        [ ClientAction.SearchSessions None; ClientAction.FocusPanelList PanelList.Hub ])
                PanelList.Hub

        view frame browser
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.FilterBar header) "" ignore
