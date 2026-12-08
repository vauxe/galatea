namespace Galatea.Tui

open System.Globalization
open Galatea.App.Common
open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

module internal StatusPanel =
    let internal duration milliseconds =
        let seconds = max 0L milliseconds / 1000L

        let days, hours, minutes, seconds =
            seconds / 86400L, seconds / 3600L % 24L, seconds / 60L % 60L, seconds % 60L

        if days > 0L then $"{days}d {hours}h {minutes}m"
        elif hours > 0L then $"{hours}h {minutes}m {seconds}s"
        elif minutes > 0L then $"{minutes}m {seconds}s"
        else $"{seconds}s"

    let internal storage bytes =
        if bytes < 1024L then
            $"{bytes} B"
        else
            let amount, unit =
                if bytes >= 1_073_741_824L then
                    float bytes / 1_073_741_824., "GiB"
                elif bytes >= 1_048_576L then
                    float bytes / 1_048_576., "MiB"
                else
                    float bytes / 1024., "KiB"

            amount.ToString("0.#", CultureInfo.InvariantCulture) + " " + unit

    let private draftContext (settings: SettingsSnapshot) workdir name slug (state: ClientSnapshot) =
        settings.config.providers
        |> Option.bind (Map.tryFind name)
        |> Option.map (fun dto ->
            let kind = dto.kind

            let defaults =
                settings.config.model |> Option.filter (fun model -> model.provider = name)

            let window =
                ClientState.projectDefaults state workdir
                |> Option.filter (fun model -> model.provider = name && model.model = slug)
                |> Option.bind _.context_window
                |> Option.orElseWith (fun () ->
                    settings.saved
                    |> Option.filter (fun model -> model.provider = name && model.model = slug)
                    |> Option.map _.context_window)
                |> Option.orElseWith (fun () -> defaults |> Option.bind _.context_window)
                |> Option.orElseWith (fun () ->
                    ClientState.availableModel name dto slug state |> Option.bind _.context_window)
                |> Option.defaultWith (fun () ->
                    ModelWindows.officialDefault kind (defaultArg dto.base_url kind.defaultBaseUrl) slug)

            let reserved =
                defaults
                |> Option.bind _.max_tokens
                |> Option.defaultValue ModelWindows.defaultOutput

            {
                estimated_tokens = None
                window_tokens = max 0L (window - reserved)
            })

    let sections palette (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let session = ClientState.selectedSession state
        let settings = state.conversationDefaults
        let defaults = settings |> Option.bind _.saved

        let provider, model, effort = ClientState.conversationBinding state conversation

        let provider, model, effort =
            match session with
            | Some snapshot ->
                snapshot.binding.provider |> Option.orElse provider,
                Some snapshot.binding.model,
                snapshot.binding.reasoning_effort
            | None -> provider, model, effort

        let sessionRows =
            [
                match session, conversation.session with
                | Some snapshot, _ ->
                    for title in Option.toList snapshot.title do
                        "Title", emphasized title

                    "Session", emphasized snapshot.session

                    for parent in Option.toList snapshot.parent do
                        "Parent", plain parent

                    "Workspace",
                    plain (
                        match snapshot.workspace with
                        | WorkspaceSnapshot.None -> "none"
                        | WorkspaceSnapshot.Dir(_, SnapshotAccess.ReadOnly) -> "dir ro"
                        | WorkspaceSnapshot.Dir _ -> "dir rw"
                        | WorkspaceSnapshot.Worktree(_, _, _, _, state, _, access) ->
                            "Worktree · " + access.key + " · " + state.key
                    )

                    match snapshot.workspace with
                    | WorkspaceSnapshot.Worktree(_, id, _, commit, _, diff, _) ->
                        "Worktree ID", plain id
                        "Base commit", plain commit

                        for summary in Option.toList diff do
                            "Diff summary", plain summary
                    | _ -> ()

                    for profile in Option.toList snapshot.profile do
                        "Profile", emphasized profile
                | None, Some id -> "Session", emphasized id
                | None, None -> ()
                "Directory",
                (if (conversation.Workdir(state.sessions)) = "" then
                     attention "Unavailable"
                 else
                     plain (conversation.Workdir(state.sessions)))
                for branch in ClientState.gitBranch state |> Option.toList do
                    "Git branch", emphasized branch
                for _, label, _ in ClientChrome.historyProgress state |> Option.toList do
                    "History", attention label
                if
                    conversation.shellRunning.IsSome
                    || (session
                        |> Option.exists (fun snapshot -> snapshot.state <> SessionRunState.Idle))
                then
                    let label =
                        if state.connected then
                            "Execution"
                        else
                            "Last known execution"

                    label, emphasized (ClientChrome.execution state)

                for activity in ClientChrome.activity state |> Option.toList do
                    "Activity", plain activity.description

                if not state.attention.IsEmpty then
                    "Alerts", attention (string<int> state.attention.Count)
            ]

        let context =
            match session with
            | Some snapshot -> Some snapshot.context
            | None ->
                match settings, provider, model with
                | Some settings, Some name, Some slug when conversation.session.IsNone ->
                    draftContext settings (conversation.Workdir(state.sessions)) name slug state
                | _ -> None

        let effortValue tier label =
            panelValue (PanelTone.Styled(TerminalTheme.reasoningEffortStyle palette tier)) label

        let modelRows =
            [
                let modelLabel =
                    if state.connected || session.IsNone then
                        "Model"
                    else
                        "Last known model"

                modelLabel, emphasized (defaultArg model "Default")

                "Reasoning effort",
                (match ClientState.reasoningSupport state.conversationDefaults provider model state, effort with
                 | ReasoningSupport.Unsupported, Some value when not (System.String.IsNullOrWhiteSpace value) ->
                     attention (value + " (unsupported)")
                 | ReasoningSupport.Unsupported, _ -> plain "Not supported"
                 | ReasoningSupport.Supported(levels, _), Some value when
                     not (List.contains value levels && ModelReasoning.isEffort value)
                     ->
                     attention (value + " (unsupported)")
                 | _, Some value -> effortValue value value
                 | ReasoningSupport.Supported(_, "default"), None -> plain "Default"
                 | ReasoningSupport.Supported(_, preferred), None -> effortValue preferred (preferred + " (default)")
                 | _, None -> plain "Unset")

                for name in Option.toList provider do
                    "Provider", plain name

                for settings in defaults |> Option.filter (fun _ -> provider.IsNone) |> Option.toList do
                    (if session.IsSome then "Default provider" else "Provider"), plain settings.provider

                    for key in Option.toList settings.key_env do
                        "API key env", plain key

                    for path in Option.toList settings.key_file do
                        "API key file", plain path

                    for path in Option.toList settings.auth_file do
                        "Auth file", plain path

                    if settings.base_url <> "" then
                        "Base URL", plain settings.base_url

                let effectiveProvider =
                    provider |> Option.orElse (defaults |> Option.map _.provider)

                for readiness in
                    effectiveProvider
                    |> Option.bind (fun name ->
                        state.conversationDefaults
                        |> Option.bind (fun settings -> settings.provider_readiness.TryFind name))
                    |> Option.toList do
                    "Credentials",
                    (if readiness.credential_present then
                         plain readiness.status
                     else
                         attention readiness.status)

                for value in Option.toList context do
                    let window = ClientChrome.formatTokens value.window_tokens

                    let usage =
                        match value.estimated_tokens with
                        | Some estimate -> ClientChrome.formatTokens estimate + " / " + window
                        | None -> window

                    "Context window", plain (usage + " tokens")
            ]

        let usageRows =
            [
                for snapshot in Option.toList session do
                    let root = ClientState.budgetOwner snapshot state
                    let limit = root |> Option.bind _.budget_limit

                    if snapshot.parent.IsSome && (snapshot.tokens_charged > 0L || limit.IsSome) then
                        "Child charged tokens", plain (ClientChrome.formatTokens snapshot.tokens_charged)

                    for owner in Option.toList root do
                        if owner.tokens_charged > 0L || limit.IsSome then
                            let label =
                                if snapshot.parent.IsSome then
                                    "Root charged tokens"
                                else
                                    "Charged tokens"

                            label, plain (ClientChrome.formatTokens owner.tokens_charged)

                        for budget in Option.toList limit do
                            let remaining = max 0L (budget - owner.tokens_charged)

                            "Budget",
                            plain (
                                $"{ClientChrome.formatTokens budget} tokens ({ClientChrome.formatTokens remaining} left)"
                            )
            ]

        let calls =
            [
                for snapshot in Option.toList session do
                    let running = ClientState.runningCalls snapshot state

                    if running > 0 then
                        "Running tasks", plain (string<int> running)

                    for records in Option.toList (state.records.TryFind snapshot.session) do
                        let latest =
                            records.tasks
                            |> Map.values
                            |> Seq.choose (fun task -> task.facts |> Option.map (fun facts -> task, facts))
                            |> Seq.sortByDescending (fun (task, _) -> task.started_at_ms, task.id)
                            |> Seq.distinctBy (fun (task, _) -> task.name)

                        for task, facts in latest do
                            for key, value in RecordProjection.factRows facts do
                                task.name + " · " + key, plain value
            ]

        [
            "Session", sessionRows
            "Model and context", modelRows
            (if state.connected then
                 "Usage and budget"
             else
                 "Last known usage and budget"),
            usageRows
            "Tasks", calls
        ]
        |> List.filter (fun (_, rows) -> not rows.IsEmpty)

    let private menu (frame: PanelRenderFrame) (local: StatusPanelState) slot rows =
        let labelWidth =
            rows |> Seq.map (fun (_, (label, _), _) -> label) |> menuLabelWidth frame.width

        let items, columns =
            rows
            |> List.map (fun (key, (label, value), message) ->
                let label, column = formatMenuRow frame.width labelWidth label value
                (key, label, fun () -> renderDispatch frame message), column)
            |> List.unzip

        PanelWidgets.list
            (frame.panel.ControlKey(StatusPanelState.listKey slot))
            (frame.height - 6)
            (local.selected.TryFind slot)
            (fun key -> send frame (PanelMsg.Status(StatusMsg.Select(slot, key))))
            Map.empty
            columns
            items

    let private host (frame: PanelRenderFrame) pending (local: StatusPanelState) (status: HostStatusSnapshot) =
        let rows =
            [
                for session in status.sessions do
                    session.session,
                    (SessionDisplay.name session.title session.selector,
                     plain (
                         session.state.key
                         + (if session.turn_steps > 0 then
                                $" · {session.turn_steps} turn steps"
                            else
                                "")
                         + (if session.consecutive_tool_failures > 0 then
                                $" · {session.consecutive_tool_failures} consecutive tool failures"
                            else
                                "")
                     )),
                    ClientAction.VisitSession(session.session, SessionDestination.Panel PanelKind.Status)

                    for task in session.tasks do
                        let elapsed =
                            task.elapsed_ms
                            |> Option.map (fun ms -> if ms < 1000L then " · <1s" else " · " + duration ms)
                            |> Option.defaultValue ""

                        session.session + ":" + task.task_id,
                        ("  " + task.name, plain (task.state.key + elapsed)),
                        ClientAction.VisitSession(session.session, SessionDestination.Call(CallRef.Task task.task_id))
            ]

        [
            yield sectionHeader frame.palette frame.width "Host"
            yield
                kvGrid
                    frame.palette
                    frame.width
                    [
                        "PID", plain (string<int> status.pid)
                        "Uptime", plain (duration status.uptime_ms)
                        "Connected clients", plain (string<int> status.connected_clients)
                        "Database", plain (storage status.db_bytes)
                        "WAL", plain (storage status.wal_bytes)
                        "Session files",
                        plain (
                            status.sessions_dir_bytes
                            |> Option.map storage
                            |> Option.defaultValue "Unavailable"
                        )
                        "Leaf task slots",
                        plain (
                            $"{status.leaf_tasks_running} running · {status.leaf_tasks_pending} queued · {status.leaf_tasks_limit} limit"
                        )
                    ]
            yield sectionHeader frame.palette frame.width "Active sessions and unfinished tasks"
            if status.cursor.IsSome && pending then
                yield PanelWidgets.note frame.palette "Loading more sessions and tasks…"
            if rows.IsEmpty then
                yield PanelWidgets.note frame.palette "No active sessions."
            else
                yield menu frame local StatusList.Sessions rows
        ]

    let view (frame: PanelRenderFrame) (state: ClientSnapshot) pending (local: StatusPanelState) =
        let button key label message =
            Ui.button label (fun () -> renderDispatch frame message)
            |> Ui.key (frame.panel.ControlKey key)
            |> Ui.bind TerminalKeys.configureControl

        let conversation = ClientState.conversation state
        let selectedSession = ClientState.selectedSession state
        let _, model, _ = ClientState.conversationBinding state conversation

        let copy key label value =
            button key label (ClientAction.Copy value)

        let actions =
            [
                for parent in selectedSession |> Option.bind _.parent |> Option.toList do
                    yield
                        button
                            "open-parent"
                            "Open parent"
                            (ClientAction.VisitSession(parent, SessionDestination.Panel PanelKind.Status))
                if not state.connected then
                    yield button "reconnect" "Reconnect" ClientAction.Reconnect
                if (conversation.Workdir(state.sessions)) <> "" then
                    yield copy "copy-path" "Copy full path" (conversation.Workdir(state.sessions))
                for id in Option.toList conversation.session do
                    yield copy "copy-session-id" "Copy session ID" id
                for id in
                    selectedSession
                    |> Option.map _.binding.model
                    |> Option.orElse model
                    |> Option.toList do
                    yield copy "copy-model-id" "Copy model ID" id
            ]

        let blocked =
            selectedSession
            |> Option.map (fun snapshot -> ClientState.blockedCalls snapshot.session state)
            |> Option.defaultValue []

        let body =
            [
                if conversation.session.IsSome && selectedSession.IsNone then
                    let loading = ClientState.hasPendingMetadata (Some state.selected) state

                    let detail =
                        if loading then
                            "Session details are loading."
                        else
                            ClientState.metadataFailure state.selected state
                            |> Option.defaultValue "Session details are unavailable."

                    yield PanelWidgets.attentionNote frame.palette detail

                    if not loading then
                        yield
                            button
                                "refresh-metadata"
                                "Refresh Session details"
                                ClientAction.RefreshSelectedSessionMetadata

                if not actions.IsEmpty then
                    yield Ui.flow actions

                for heading, rows in sections frame.palette state do
                    yield sectionHeader frame.palette frame.width heading
                    yield kvGrid frame.palette frame.width rows

                if state.connected then
                    match local.snapshot with
                    | Some status -> yield! host frame pending local status
                    | None ->
                        yield sectionHeader frame.palette frame.width "Host"

                        yield
                            PanelWidgets.note
                                frame.palette
                                (if pending then
                                     "Loading host status…"
                                 else
                                     "Host status unavailable.")

                if not blocked.IsEmpty then
                    yield sectionHeader frame.palette frame.width "Blocked calls"

                    yield
                        blocked
                        |> List.map (fun call ->
                            call.call, (call.target.name, emphasized call.call), ClientAction.OpenCall call.reference)
                        |> menu frame local StatusList.BlockedCalls
            ]

        {
            surface = StatusPanelState.surface
            header = PanelHeader.Title("Status", if state.connected then "connected" else "offline")
            body = body
            pinnedActions = []
            readers = Map.empty
            hint =
                if
                    not blocked.IsEmpty
                    || (state.connected
                        && (local.snapshot |> Option.exists (fun s -> not s.sessions.IsEmpty)))
                then
                    "↑↓ scroll · Tab lists"
                elif not actions.IsEmpty then
                    "↑↓ scroll · Tab actions"
                else
                    "↑↓ scroll"
            bindShortcuts = ignore
        }
