namespace Galatea.Tui

open System.Collections.Immutable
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

    let private formatContextTokens tokens =
        if tokens < 1000L then
            string<int64> tokens
        elif tokens < 1_000_000L then
            (float tokens / 1000.).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        else
            ClientChrome.formatTokens tokens

    let private draftContext (settings: SettingsSnapshot) workdir name slug (state: ClientSnapshot) =
        settings.config.providers
        |> Option.bind (Map.tryFind name)
        |> Option.bind (fun dto ->
            ProviderKind.tryParse dto.kind
            |> Result.toOption
            |> Option.map (fun kind ->
                let defaults =
                    settings.config.model |> Option.filter (fun model -> model.provider = name)

                let window =
                    settings.project
                    |> Option.filter (fun model ->
                        model.workdir = workdir && model.provider = name && model.model = slug)
                    |> Option.bind _.context_window
                    |> Option.orElseWith (fun () ->
                        settings.saved
                        |> Option.filter (fun model -> model.provider = name && model.model = slug)
                        |> Option.map _.context_window)
                    |> Option.orElseWith (fun () -> defaults |> Option.bind _.context_window)
                    |> Option.orElseWith (fun () ->
                        state.modelCapabilities.TryFind name
                        |> Option.bind (fun (owner, models) -> if owner = dto then models.TryFind slug else None)
                        |> Option.bind _.context_window)
                    |> Option.defaultWith (fun () ->
                        ModelWindows.officialDefault kind (defaultArg dto.base_url kind.defaultBaseUrl) slug)

                let reserved =
                    defaults
                    |> Option.bind _.max_tokens
                    |> Option.defaultValue ModelWindows.defaultOutput

                {
                    estimated_tokens = None
                    window_tokens = max 0L (window - reserved)
                }))

    let sections palette (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let session = ClientState.selectedSession state
        let settings = state.conversationDefaults
        let defaults = settings |> Option.bind _.saved

        let draftProvider, draftModel, _ =
            ClientState.draftDefaults state conversation.workdir

        let selectedProvider =
            session |> Option.bind _.binding.provider |> Option.orElse conversation.provider

        let provider =
            if session.IsNone then
                selectedProvider |> Option.orElse draftProvider
            else
                selectedProvider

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
                (if conversation.workdir = "" then
                     attention "Unavailable"
                 else
                     plain conversation.workdir)
                for branch in ClientState.gitBranch state |> Option.toList do
                    "Git branch", emphasized branch
                "Connection",
                (if state.connected then
                     emphasized "connected"
                 else
                     attention "disconnected")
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

        let model, effort, context =
            match session with
            | Some snapshot -> Some snapshot.binding.model, snapshot.binding.reasoning_effort, Some snapshot.context
            | None ->
                let model = conversation.model |> Option.orElse draftModel

                let context =
                    match settings, provider, model with
                    | Some settings, Some name, Some slug when conversation.session.IsNone ->
                        draftContext settings conversation.workdir name slug state
                    | _ -> None

                model, conversation.effort, context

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
                 | ReasoningSupport.Supported(levels, _), Some value when not (List.contains value levels) ->
                     attention (value + " (unsupported)")
                 | _, Some value -> effortValue value value
                 | ReasoningSupport.Supported(_, preferred), None -> effortValue preferred (preferred + " (default)")
                 | ReasoningSupport.Unknown, None -> plain "Unset")

                for name in Option.toList provider do
                    "Provider", plain name

                for settings in
                    (defaults
                     |> Option.filter (fun saved ->
                         selectedProvider.IsNone && (provider.IsNone || provider = Some saved.provider))
                     |> Option.toList) do
                    if provider.IsNone then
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
                    let window = formatContextTokens value.window_tokens

                    let usage =
                        match value.estimated_tokens with
                        | Some estimate -> formatContextTokens estimate + " / " + window
                        | None -> window

                    "Context window", plain (usage + " tokens")
            ]

        let usageRows =
            [
                for snapshot in Option.toList session do
                    let root = ClientState.budgetOwner snapshot state
                    let limit = root |> Option.bind _.budget_limit

                    if snapshot.parent.IsSome && (snapshot.tokens_charged > 0L || limit.IsSome) then
                        "Child charged tokens", plain (string<int64> snapshot.tokens_charged)

                    for owner in Option.toList root do
                        if owner.tokens_charged > 0L || limit.IsSome then
                            let label =
                                if snapshot.parent.IsSome then
                                    "Root charged tokens"
                                else
                                    "Charged tokens"

                            label, plain (string<int64> owner.tokens_charged)

                        for budget in Option.toList limit do
                            let remaining = max 0L (budget - owner.tokens_charged)
                            "Budget", plain ($"{budget} tokens ({remaining} left)")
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

    let private menu (context: PanelRenderContext<StatusMsg>) (local: StatusPanelState) slot rows =
        let labels, columns, actions =
            rows
            |> List.map (fun (key, (label, value), message) ->
                let label, column = formatMenuRow context.width label value
                label, column, (key, message))
            |> List.unzip3

        let actions = List.toArray actions

        let selected =
            local.selected.TryFind slot
            |> Option.bind (fun key -> actions |> Array.tryFindIndex (fst >> (=) key))
            |> Option.defaultValue 0

        Ui.listBox
            {
                Items = labels |> ImmutableArray.CreateRange
                StyledRanges = Map.empty
                ValueColumns = columns |> ImmutableArray.CreateRange
                SectionHeaders = Set.empty
                Dividers = Set.empty
                ActivateOnClick = true
                ActiveWhenUnfocused = false
                ViewKey = None
                Selected = selected
                OnFocus = fun index -> context.dispatch (StatusMsg.Select(slot, fst actions[index]))
                OnActivate = fun index -> context.dispatch (snd actions[index])
            }
        |> Ui.pointerRows (actions |> Array.map (fst >> Some) |> Array.toList)
        |> Ui.key (context.scope.key (StatusPanelState.listKey slot))
        |> Ui.bind TerminalKeys.configureControl
        |> Ui.fixedHeight (max 1 (min 10 (min actions.Length (context.height - 6))))

    let private host (context: PanelRenderContext<StatusMsg>) (local: StatusPanelState) (status: HostStatusSnapshot) =
        let rows =
            [
                for session in status.sessions do
                    session.session,
                    (SessionDisplay.name session.title session.selector,
                     plain (
                         $"{session.state.key} · {session.turn_steps} turn steps · {session.consecutive_tool_failures} consecutive tool failures"
                     )),
                    StatusMsg.VisitSession session.session

                    for task in session.tasks do
                        let elapsed =
                            task.elapsed_ms
                            |> Option.map ((fun value1 -> $" · {value1} ms"))
                            |> Option.defaultValue ""

                        session.session + ":" + task.task_id,
                        ("  " + task.name, plain (task.state.key + elapsed)),
                        StatusMsg.VisitTask(session.session, "task/" + task.task_id)
            ]

        [
            yield sectionHeader context.palette context.width "Host"
            yield
                kvGrid
                    context.palette
                    context.width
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
            yield sectionHeader context.palette context.width "Active sessions and unfinished tasks"
            if status.cursor.IsSome && local.request.IsSome then
                yield
                    Ui.spans
                        Wrap
                        [
                            [ TerminalTheme.secondary context.palette "Loading more sessions and tasks…" ]
                        ]
            if rows.IsEmpty then
                yield Ui.spans Wrap [ [ TerminalTheme.secondary context.palette "No active sessions." ] ]
            else
                yield menu context local StatusList.Sessions rows
        ]

    let view (context: PanelRenderContext<StatusMsg>) (state: ClientSnapshot) (local: StatusPanelState) =
        let button key label message =
            Ui.button label (fun () -> context.dispatch message)
            |> Ui.key (context.scope.key key)
            |> Ui.bind TerminalKeys.configureControl

        let conversation = ClientState.conversation state
        let selectedSession = ClientState.selectedSession state

        let copy key label value = button key label (StatusMsg.Copy value)

        let actions =
            [
                for parent in selectedSession |> Option.bind _.parent |> Option.toList do
                    yield button "open-parent" "Open parent" (StatusMsg.VisitSession parent)
                if not state.connected then
                    yield button "reconnect" "Reconnect" StatusMsg.Reconnect
                if conversation.workdir <> "" then
                    yield copy "copy-path" "Copy full path" conversation.workdir
                for id in Option.toList conversation.session do
                    yield copy "copy-session-id" "Copy session ID" id
                for id in
                    selectedSession
                    |> Option.map _.binding.model
                    |> Option.orElse conversation.model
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

                    yield
                        Ui.spans
                            Wrap
                            [
                                [
                                    Ui.span (safeDisplay detail) (TerminalTheme.foreground context.palette.Attention)
                                ]
                            ]

                    if not loading then
                        yield button "refresh-metadata" "Refresh Session details" StatusMsg.RefreshSessionMetadata

                if not actions.IsEmpty then
                    yield Ui.flow actions

                for heading, rows in sections context.palette state do
                    yield sectionHeader context.palette context.width heading
                    yield kvGrid context.palette context.width rows

                if state.connected then
                    match local.snapshot with
                    | Some status -> yield! host context local status
                    | None ->
                        yield sectionHeader context.palette context.width "Host"

                        yield
                            Ui.text (
                                if local.request.IsSome then
                                    "Loading host status…"
                                else
                                    "Host status unavailable."
                            )

                if not blocked.IsEmpty then
                    yield sectionHeader context.palette context.width "Blocked calls"

                    yield
                        blocked
                        |> List.map (fun call ->
                            call.call, (call.target.name, emphasized call.call), StatusMsg.OpenCall call.call)
                        |> menu context local StatusList.BlockedCalls
            ]

        {
            surface = StatusPanelState.surface
            header = PanelHeader.Title("Status", if state.connected then "connected" else "offline")
            body = body
            pinnedActions = []
            readers = Map.empty
            hint = "↑↓ select · Enter open"
            bindShortcuts = ignore
        }
