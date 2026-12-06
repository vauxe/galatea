namespace Galatea.Agent

open System
open System.Collections.Generic
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

[<NoEquality; NoComparison>]
type internal HostBuiltInsPorts =
    {
        store: Store
        config: HostConfig
        runtime: HostRuntime
        worktrees: HostWorktrees
        catalog: ToolCatalog
        announcePost: GroupMessageRecord * GroupPostChange -> GroupMessageRecord
        applyChildWorktree:
            string -> string -> bool -> CancellationToken -> Task<Result<WorktreeRecord * string, string>>
        closeChild: (unit -> bool) -> SessionId -> Task<Result<WorktreeRecord option, string>>
        bindChild: (unit -> bool) -> SessionId -> ModelBindingRequest -> Result<Settings, string>
        wake: SessionId -> unit
        stopSession: SessionId -> unit
        prepareStopTask: TaskRecord -> bool -> (unit -> unit)
        belongsTo: SessionId -> Session -> bool
        onBranch: SessionId -> MessageId -> bool
        isOpen: SessionId -> bool
    }

module internal HostBuiltIns =
    module J = JsonOutput

    let todo arguments =
        let parseItem (item: JsonElement) =
            if item.ValueKind <> JsonValueKind.Object then
                None
            else
                let fields = item.EnumerateObject() |> Seq.truncate 3 |> List.ofSeq

                match fields with
                | [ _; _ ] ->
                    match
                        ToolArguments.text item "title",
                        ToolArguments.text item "status" |> Option.bind TodoStatus.parse
                    with
                    | Some title, Some status when
                        not (String.IsNullOrWhiteSpace title)
                        && Encoding.UTF8.GetByteCount title <= 200
                        && not (title |> Seq.exists (fun c -> Char.IsControl c || c = '\u2028' || c = '\u2029'))
                        ->
                        Some { title = title; status = status }
                    | _ -> None
                | _ -> None

        let parse (root: JsonElement) =
            match root.EnumerateObject() |> Seq.truncate 2 |> List.ofSeq with
            | [ field ] when field.NameEquals "items" && field.Value.ValueKind = JsonValueKind.Array ->
                let items = field.Value

                if items.GetArrayLength() > 12 then
                    Error "todo accepts at most 12 items."
                else
                    let parsed = items.EnumerateArray() |> Seq.choose parseItem |> List.ofSeq

                    if parsed.Length = items.GetArrayLength() then
                        Ok parsed
                    else
                        Error
                            "Each todo item requires only a nonblank single-line title of at most 200 UTF-8 bytes and a valid status."
            | _ -> Error "todo requires a single 'items' array."

        match ToolArguments.parse BuiltInTool.Todo parse arguments with
        | Ok items -> Outcome.Returned [ Part.TodoList items ]
        | Error reason -> Outcome.Failed reason

    let private rootBudgetSpent (ports: HostBuiltInsPorts) (current: Session) =
        ports.store.Session current.root |> Option.exists Loop.budgetSpent

    let private writableParent (ports: HostBuiltInsPorts) (parent: Session) =
        if parent.settings.mode = PermissionMode.Plan then
            Error "Plan mode is read-only and cannot spawn writable child Sessions."
        elif not (Workspace.isWritable parent.settings.workspace) then
            Error "The parent workspace is read-only."
        else
            match Workspace.worktreeRef parent.settings.workspace with
            | Some wt when not (ports.catalog.WorktreeWritable wt) -> Error "The parent worktree is no longer active."
            | _ -> Ok()

    let private mount (ports: HostBuiltInsPorts) (current: Session) childId request cancellation =
        task {
            match request with
            | SpawnWorkspace.None -> return Ok(Workspace.None, None)
            | SpawnWorkspace.ReadOnly ->
                match current.settings.workspace with
                | Workspace.Worktree(wt, _) -> return Ok(Workspace.Worktree(wt, WorkspaceAccess.ReadOnly), None)
                | other -> return Ok(Workspace.readOnlyDirectory (Workspace.directory other), None)
            | SpawnWorkspace.ReadOnlyWorktree id ->
                match ports.store.ReviewMount(current.id, id) with
                | Some reviewed when reviewed.workspace = current.settings.workspace ->
                    let! allowed = ports.config.canReadWorktree current reviewed.tree cancellation

                    if allowed then
                        return
                            Workspace.reviewMount "The requested worktree is unavailable." (Some reviewed.tree)
                            |> Result.map (fun workspace -> workspace, Some reviewed)
                    else
                        return Error "The requested worktree is unavailable."
                | _ -> return Error "The requested worktree is unavailable."
            | SpawnWorkspace.Worktree ->
                match writableParent ports current, current.settings.directory with
                | Ok(), Some path ->
                    let! acquired = ports.worktrees.Acquire(childId, path, cancellation)
                    return Result.map (fun wt -> Workspace.Worktree(wt, WorkspaceAccess.ReadWrite), None) acquired
                | Error reason, _ -> return Error reason
                | _, None -> return Error "The parent has no repository workspace."
        }

    let private spawnChildSession
        (ports: HostBuiltInsPorts)
        (parent: Session)
        origin
        childId
        (request: SpawnRequest)
        (resolved: Settings)
        workspace
        reviewed
        fork
        =
        let writable = request.workspace = SpawnWorkspace.Worktree

        let mode = PermissionMode.restrict parent.settings.mode resolved.mode

        if parent.closed then
            Error "The Session is closed."
        elif parent.parent.IsSome then
            Error "Only a Root Session can create a child."
        elif rootBudgetSpent ports parent then
            Error "The Session budget is spent."
        elif writable && mode = PermissionMode.Plan then
            Error "Plan mode is read-only and cannot spawn writable child Sessions."
        elif parent.settings <> request.parent then
            Error "The parent settings changed before delegation."
        else
            (if writable then writableParent ports parent else Ok())
            |> Result.bind (fun () ->
                let settings =
                    { resolved with
                        workspace = workspace
                        mode = mode
                    }

                let childBuiltIns = Set.difference HostTools.builtInNames BuiltInTool.rootOnly

                let names adapters =
                    Set.union childBuiltIns (adapters |> Map.keys |> Set.ofSeq)

                let tools =
                    Set.intersectMany
                        [
                            ports.catalog.Adapters parent |> names
                            ports.catalog.NewChildAdapters(settings) |> names
                            parent.settings.tools
                            resolved.tools
                            defaultArg request.tools parent.settings.tools
                        ]

                ports.store.CommitChildSession(
                    { settings with tools = tools },
                    parent.id,
                    origin,
                    request.prompt,
                    request.autoClose,
                    ports.config.clock (),
                    fork,
                    childId,
                    ?reviewedMount = reviewed
                )
                |> Result.map (fun child ->
                    ports.wake child.id
                    child))

    let private groupWaitError =
        "wait=true on agent_spawn or agent_send is unavailable during a Group turn; finish the Group turn or call group_post(wait=true)."

    let private yieldPrivateTurn (ports: HostBuiltInsPorts) id yieldTurn =
        ports.runtime.Run(fun () ->
            if not (ports.runtime.HasClientTurn id) then
                yieldTurn ())

    let private runAgent
        (ports: HostBuiltInsPorts)
        (current: Session)
        origin
        yieldTurn
        request
        (cancellation: CancellationToken)
        =
        let failed reason =
            ToolResult.ofOutcome (Outcome.Failed reason)

        task {
            let resolved =
                request
                |> Result.bind (fun request ->
                    if current.parent.IsSome then
                        Error "Only a Root Session can create a child."
                    else
                        ports.config.resolveSpawn request
                    |> Result.map (fun settings -> request, settings))

            match resolved with
            | Error reason -> return failed reason
            | Ok(request, _) when
                request.wait
                && ports.runtime.Run(fun () -> ports.runtime.HasGroupTurn current.id)
                ->
                return failed groupWaitError
            | Ok(request, resolved) when
                request.workspace = SpawnWorkspace.Worktree
                && resolved.mode = PermissionMode.Plan
                ->
                return failed "Plan mode is read-only and cannot spawn writable child Sessions."
            | Ok(request, resolved) ->
                let childId = SessionId(StoreSql.newId ())
                let! mounted = mount ports current childId request.workspace cancellation

                match mounted with
                | Error reason -> return failed reason
                | Ok(workspace, reviewed) ->
                    let start () =
                        ports.store.WithChildFork(
                            current.id,
                            origin,
                            request.context,
                            cancellation,
                            fun fork ->
                                ports.runtime.Run(fun () ->
                                    if cancellation.IsCancellationRequested then
                                        Error "The spawn request was cancelled."
                                    else
                                        match ports.store.Session current.id with
                                        | None -> Error "The Session is closed."
                                        | Some parent ->
                                            spawnChildSession
                                                ports
                                                parent
                                                origin
                                                childId
                                                request
                                                resolved
                                                workspace
                                                reviewed
                                                fork)
                        )

                    let discard () =
                        match Workspace.ownedWorktree workspace with
                        | Some wt -> ports.config.discardWorktree wt
                        | None -> Task.FromResult(Ok())

                    let! started =
                        task {
                            try
                                return start ()
                            // boundary: Keep the original operation failure and attach the cleanup failure.
                            with failure ->
                                try
                                    match! discard () with
                                    | Ok() -> ()
                                    | Error reason -> failure.Data["Worktree cleanup"] <- reason
                                // boundary: Await cleanup before rethrowing the original launch failure.
                                with cleanup ->
                                    failure.Data["Worktree cleanup"] <- cleanup

                                ExceptionDispatchInfo.Throw failure
                                return Unchecked.defaultof<_>
                        }

                    match started with
                    | Error reason ->
                        match! discard () with
                        | Ok() -> return failed reason
                        | Error cleanup -> return failed (reason + " " + cleanup)
                    | Ok child ->
                        let (SessionId sid) = child.id
                        let wt = Workspace.worktreeRef workspace

                        if request.wait then
                            yieldPrivateTurn ports current.id yieldTurn

                        let text =
                            J.objectText
                                [
                                    "auto_close", J.boolean child.autoClose
                                    "base_commit", J.optional J.text (wt |> Option.map _.baseCommit)
                                    "session_id", J.text sid
                                    "worktree_id", J.optional J.text (wt |> Option.map _.id)
                                ]

                        return ToolResult.ofOutcome (Outcome.Returned [ Part.Text text ])
        }

    let private sendToAgent (ports: HostBuiltInsPorts) (current: Session) origin arguments yieldTurn =
        fun (cancellation: CancellationToken) ->
            let parse root =
                ToolArguments.requiredText BuiltInTool.AgentSend root "session"
                |> Result.bind (fun target ->
                    ToolArguments.requiredText BuiltInTool.AgentSend root "message"
                    |> Result.bind (fun message ->
                        match ToolArguments.optionalBool root "wait" false with
                        | Some wait -> Ok(SessionId target, message, wait)
                        | None -> Error "agent_send wait must be a boolean."))

            match ToolArguments.parse BuiltInTool.AgentSend parse arguments with
            | Error reason -> Task.FromResult(Outcome.Failed reason)
            | Ok(target, message, wait) ->
                ports.runtime.Run(fun () ->
                    cancellation.ThrowIfCancellationRequested()

                    match ports.store.Session target with
                    | _ when wait && ports.runtime.HasGroupTurn current.id -> Outcome.Failed groupWaitError
                    | Some child when
                        child.parent = Some current.id
                        && Workspace.isWritable child.settings.workspace
                        && (ports.store.Session current.id
                            |> Option.exists (fun parent -> parent.settings.mode = PermissionMode.Plan))
                        ->
                        Outcome.Failed "Plan mode cannot send work to a writable child Session."
                    | Some child when child.parent = Some current.id && rootBudgetSpent ports current ->
                        Outcome.Failed "The Session budget is spent."
                    | Some child when
                        child.parent = Some current.id
                        && not child.closed
                        && ports.onBranch current.id origin
                        ->
                        ports.store.QueueFromAgent(child.id, origin, current.id, message, ports.config.clock ())
                        |> ignore

                        ports.wake child.id

                        if wait then
                            yieldPrivateTurn ports current.id yieldTurn

                        Outcome.Returned [ Part.Text "Sent." ]
                    | _ -> Outcome.Failed "No open child Session has that ID.")
                |> Task.FromResult

    type private ChildAction =
        | Stop
        | Close
        | Bind of ModelBindingRequest
        | Apply of reclaim: bool

    let private manageArguments arguments =
        let parse (root: JsonElement) =
            let fields = root.EnumerateObject() |> Seq.map _.Name |> List.ofSeq
            let field = ToolArguments.text root
            let bindingFields = fields |> List.filter (fun f -> f <> "action" && f <> "session")

            let action =
                match field "action", bindingFields with
                | Some "stop", [] -> Some Stop
                | Some "close", [] -> Some Close
                | Some "apply", ([] | [ "reclaim" ]) ->
                    ToolArguments.optionalBool root "reclaim" false |> Option.map Apply
                | Some "bind_model", _ :: _ when
                    bindingFields
                    |> List.forall (fun f ->
                        match f with
                        | "reasoning_effort" -> true
                        | "provider"
                        | "model" -> field f |> Option.exists (String.IsNullOrWhiteSpace >> not)
                        | _ -> false)
                    ->
                    HostTools.reasoningEffort BuiltInTool.AgentManage root
                    |> Result.toOption
                    |> Option.map (fun effort ->
                        Bind
                            {
                                provider = field "provider"
                                model = field "model"
                                effort = effort
                            })
                | _ -> None

            match field "session", action with
            | Some id, Some action when not (String.IsNullOrWhiteSpace id) && List.distinct fields = fields ->
                Ok(id, action)
            | _ -> Error "Invalid agent_manage arguments."

        ToolArguments.parse BuiltInTool.AgentManage parse arguments

    let private manageAgent
        (ports: HostBuiltInsPorts)
        (current: Session)
        origin
        arguments
        reviewedTarget
        (token: CancellationToken)
        =
        task {
            match manageArguments arguments with
            | Error reason -> return Outcome.Failed reason
            | Ok(sid, action) ->
                let child = SessionId sid

                let authorized () =
                    not token.IsCancellationRequested
                    && ports.onBranch current.id origin
                    && (ports.store.Session child
                        |> Option.exists (fun s -> (action = Close || not s.closed) && s.parent = Some current.id))

                let! result =
                    match action with
                    | Stop ->
                        ports.runtime.Close(fun () ->
                            if authorized () then
                                ports.stopSession child
                                Ok(J.objectText [ "session_id", J.text sid; "stopped", J.boolean true ])
                            else
                                Error "An open owned private child is required.")
                        |> Task.FromResult
                    | Bind request ->
                        ports.bindChild authorized child request
                        |> Result.map (fun s ->
                            J.objectText
                                [
                                    "model", J.text s.model
                                    "provider", J.optional J.text (ports.config.providerName s)
                                    "reasoning_effort", J.optional J.text s.effort
                                    "session_id", J.text sid
                                ])
                        |> Task.FromResult
                    | Apply reclaim ->
                        ports.runtime.Close(fun () ->
                            ports.runtime.Run(fun () ->
                                match ports.store.Session current.id, ports.store.Session child with
                                | Some parent, Some target when
                                    not token.IsCancellationRequested
                                    && ports.onBranch parent.id origin
                                    && target.parent = Some parent.id
                                    && target.closed
                                    ->
                                    match
                                        parent.settings.workspace, Workspace.ownedWorktree target.settings.workspace
                                    with
                                    | Workspace.Dir(dir, WorkspaceAccess.ReadWrite), Some wt when
                                        reviewedTarget = Target.Path dir
                                        && parent.settings.mode <> PermissionMode.Plan
                                        ->
                                        task {
                                            let! applied = ports.applyChildWorktree wt.id dir reclaim token

                                            return
                                                applied
                                                |> Result.map (fun (row, stat) ->
                                                    J.objectText
                                                        [
                                                            "applied", J.boolean true
                                                            "session_id", J.text sid
                                                            "stat", J.text stat
                                                            "target_dir", J.text dir
                                                            "worktree_id", J.text wt.id
                                                            "worktree_state", J.text (StoreWorktrees.key row.state)
                                                        ])
                                        }
                                    | _, None -> Task.FromResult(Error "The child must own a managed worktree.")
                                    | _ ->
                                        Task.FromResult(
                                            Error
                                                "Applying a worktree requires the approved writable directory workspace."
                                        )
                                | _ -> Task.FromResult(Error "A closed owned private child is required.")))
                    | Close ->
                        task {
                            let! closed = ports.closeChild authorized child

                            return
                                closed
                                |> Result.map (fun wt ->
                                    J.objectText
                                        [
                                            "closed", J.boolean true
                                            "diff_summary", J.optional J.text (wt |> Option.bind _.diffSummary)
                                            "session_id", J.text sid
                                            "worktree_id", J.optional J.text (wt |> Option.map _.id)
                                            "worktree_state",
                                            J.optional J.text (wt |> Option.map (_.state >> StoreWorktrees.key))
                                        ])
                        }

                return
                    match result with
                    | Ok json -> Outcome.Returned [ Part.Text json ]
                    | Error reason -> Outcome.Failed reason
        }

    let private stopFromTool (ports: HostBuiltInsPorts) (current: Session) arguments =
        fun _ ->
            match
                ToolArguments.parse
                    BuiltInTool.TaskStop
                    (fun root -> ToolArguments.requiredText BuiltInTool.TaskStop root "task")
                    arguments
            with
            | Error reason -> Task.FromResult(Outcome.Failed reason)
            | Ok target ->
                let stop =
                    ports.runtime.Close(fun () ->
                        ports.runtime.Run(fun () ->
                            ports.store.Task(TaskId target)
                            |> Option.filter (fun task ->
                                ports.store.Session task.session
                                |> Option.exists (fun owner -> not owner.closed && ports.belongsTo current.id owner))
                            |> Option.map (fun task -> ports.prepareStopTask task true)))

                match stop with
                | Some stop ->
                    stop ()
                    Task.FromResult(Outcome.Returned [ Part.Text "Stop requested." ])
                | None ->
                    Task.FromResult(Outcome.Failed "No task with that ID belongs to this Session or its descendants.")

    let private runGroup
        (ports: HostBuiltInsPorts)
        (current: Session)
        origin
        name
        arguments
        yieldTurn
        (token: CancellationToken)
        =
        let failed = Outcome.Failed >> ToolResult.ofOutcome

        let success text =
            ToolResult.ofOutcome (Outcome.Returned [ Part.Text text ])

        let active () =
            ports.isOpen current.id
            && ports.onBranch current.id origin
            && not token.IsCancellationRequested
            && (match ports.runtime.FindGroupTurn current.id with
                | true, { wake = wake } -> ports.store.OwnsGroupWake wake.inputId
                | _ -> true)

        task {
            let caller =
                ports.runtime.Run(fun () ->
                    if active () then
                        ports.store.GroupMember current.id
                    else
                        None)

            match caller, GroupToolArguments.parse name arguments with
            | None, _ -> return failed "An open, unmuted Group member is required."
            | _, Error reason -> return failed reason
            | Some m, Ok call ->
                let group = m.groupId

                match call with
                | GroupCall.Post(message, handles, order, wait) ->
                    let result =
                        ports.runtime.Run(fun () ->
                            if not (active ()) then
                                Error "The calling turn is no longer active."
                            else
                                ports.store.PostGroupMessage(
                                    group,
                                    Some current.id,
                                    message,
                                    GroupDispatch.Handles(handles, order),
                                    ports.config.clock (),
                                    ?maxAutoHops = ports.config.maxGroupAutoHops
                                )
                                |> Result.map (fun ((post, _) as result) ->
                                    match ports.runtime.FindGroupTurn current.id with
                                    | true, active when active.wake.groupId = group ->
                                        let waitRequested =
                                            (wait)
                                            || (match active.post with
                                                | GroupTurnPost.WaitRequested _ -> true
                                                | _ -> false)

                                        let state =
                                            if waitRequested then
                                                GroupTurnPost.WaitRequested post.seq
                                            else
                                                GroupTurnPost.Published post.seq

                                        ports.runtime.SetGroupTurn current.id { active with post = state }
                                    | _ -> ()

                                    result))

                    match result with
                    | Error reason -> return failed reason
                    | Ok result ->
                        let post = ports.announcePost result

                        if wait then
                            yieldTurn ()

                        return success $"Posted [#%d{post.seq}]."
                | GroupCall.Read(after, seqs, limit) ->
                    return
                        ports.runtime.Run(fun () ->
                            if
                                not (active ())
                                || ports.store.GroupMember current.id
                                   |> Option.forall (fun actual -> actual.groupId <> group)
                            then
                                failed "The Group member is unavailable."
                            else
                                ports.store.ReadGroupHistory(group, after, seqs, limit)
                                |> List.map (fun post -> $"[#%d{post.seq}] @%s{post.handle}: %s{post.content}")
                                |> String.concat "\n"
                                |> success)
        }

    let search
        (runtime: HostRuntime)
        (store: Store)
        (catalog: ToolCatalog)
        threshold
        session
        origin
        arguments
        checkCancellation
        =
        match ToolSearch.parse arguments with
        | Error reason -> Outcome.Failed reason
        | Ok criteria ->
            checkCancellation ()

            match store.Session session with
            | None -> Outcome.Cancelled
            | Some current ->
                match ToolSearch.deferred threshold (catalog.Adapters current) current.settings with
                | None -> Outcome.Denied ToolSearch.unavailable
                | Some selected ->
                    let loaded, total, missing = ToolSearch.matches checkCancellation selected criteria

                    let commit =
                        runtime.Run(fun () ->
                            checkCancellation ()

                            if
                                (store.Session session |> Option.exists (fun s -> not s.closed))
                                && store.IsOnBranch(session, origin)
                            then
                                store.ActivateTools(session, loaded |> List.map _.spec.name)
                                |> Result.map (fun activated ->
                                    if activated <> current.activatedTools then
                                        runtime.Update(HostState.invalidateReportedInput session))
                                |> Some
                            else
                                None)

                    match commit with
                    | None -> Outcome.Cancelled
                    | Some(Error reason) -> Outcome.Failed reason
                    | Some(Ok()) ->
                        let row (adapter: ToolAdapter) =
                            J.fields
                                [
                                    "already_loaded", J.boolean (current.activatedTools.Contains adapter.spec.name)
                                    "description", J.text adapter.spec.description
                                    "name", J.text adapter.spec.name
                                    "server", J.text (ToolSearch.server adapter)
                                ]

                        let result =
                            J.objectText
                                [
                                    "loaded", J.items row loaded
                                    "not_found", J.items J.text missing
                                    "total_matches", J.number (int64 total)
                                    "truncated", J.boolean (total > loaded.Length)
                                ]

                        Outcome.Returned [ Part.Text result ]

    let runTool
        (ports: HostBuiltInsPorts)
        (current: Session)
        origin
        (task: TaskRecord)
        adapter
        reviewedTarget
        yieldTurn
        : (string -> unit) -> CancellationToken -> Task<ToolResult> =
        match task.name with
        | name when current.parent.IsSome && BuiltInTool.delegation.Contains name ->
            fun _ _ ->
                Task.FromResult(ToolResult.ofOutcome (Outcome.Denied "Only a Root Session can delegate to children."))
        | BuiltInTool.GroupPost
        | BuiltInTool.GroupRead -> fun _ -> runGroup ports current origin task.name task.arguments yieldTurn
        | BuiltInTool.AgentSpawn ->
            fun _ -> runAgent ports current origin yieldTurn (HostTools.agentArguments current.settings task.arguments)
        | BuiltInTool.AgentManage ->
            fun _ token ->
                manageAgent ports current origin task.arguments reviewedTarget token
                |> ToolResult.fromTask
        | BuiltInTool.AgentSend ->
            fun _ token ->
                sendToAgent ports current origin task.arguments yieldTurn token
                |> ToolResult.fromTask
        | BuiltInTool.TaskStop -> fun _ token -> stopFromTool ports current task.arguments token |> ToolResult.fromTask
        | BuiltInTool.ToolSearch ->
            fun _ token ->
                search
                    ports.runtime
                    ports.store
                    ports.catalog
                    ports.config.deferredMcpThreshold
                    current.id
                    origin
                    task.arguments
                    token.ThrowIfCancellationRequested
                |> ToolResult.ofOutcome
                |> Task.FromResult
        | BuiltInTool.SessionQuery ->
            fun _ cancellation ->
                Task.FromResult(
                    HostHistory.run ports.store ports.config current task.arguments cancellation
                    |> ToolResult.ofOutcome
                )
        | _ ->
            match adapter with
            | None ->
                fun _ _ -> Task.FromResult(ToolResult.ofOutcome (Outcome.Failed "This tool is no longer available."))
            | Some adapter ->
                fun write cancellation ->
                    let commitObservation commit =
                        ports.runtime.Run(fun () ->
                            if ports.onBranch current.id origin then
                                commit ())

                    let workspace = ports.catalog.EffectiveWorkspace current.settings.workspace

                    let effective =
                        { current with
                            settings =
                                { current.settings with
                                    workspace = workspace
                                }
                        }

                    let context =
                        HostTools.context
                            ports.config
                            effective
                            task
                            (ports.store.SessionDirectory current.id)
                            write
                            commitObservation
                            (match reviewedTarget with
                             | Target.Path path -> Some path
                             | _ -> None)
                            yieldTurn

                    if not (Workspace.isWritable workspace) && adapter.kind = ToolKind.Edit then
                        Task.FromResult(ToolResult.ofOutcome (Outcome.Denied "The workspace is read-only."))
                    elif
                        not (Workspace.isWritable workspace)
                        && (match reviewedTarget with
                            | Target.Command((CommandScope.NetworkSandbox | CommandScope.Unsandboxed), _) -> true
                            | _ -> false)
                    then
                        Task.FromResult(
                            ToolResult.ofOutcome (Outcome.Denied "Read-only workspaces require an offline sandbox.")
                        )
                    elif HostTools.hostScopeDisabled ports.config reviewedTarget then
                        Task.FromResult(ToolResult.ofOutcome (Outcome.Denied HostTools.hostScopeDisabledReason))
                    else
                        adapter.run context task.arguments cancellation
