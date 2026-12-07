namespace Galatea.Agent

open System
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

module internal HostBuiltIns =
    module J = JsonOutput

    [<NoEquality; NoComparison>]
    type Context =
        {
            runtime: SessionCoordinator
            store: Store
            config: HostConfig
            worktrees: HostWorktrees
            catalog: ToolCatalog
            wake: SessionId -> unit
            stopSession: SessionId -> unit
            closeChild: (unit -> bool) -> SessionId -> Task<Result<WorktreeRecord option, string>>
            applyWorktree: string * string * bool * CancellationToken -> Task<Result<WorktreeRecord * string, string>>
            prepareStopTask: TaskRecord -> unit -> unit
            announcePost: GroupMessageRecord * GroupPostChange -> GroupMessageRecord
        }

    type private ChildAction =
        | Stop
        | Close
        | Bind of ModelBindingRequest
        | Apply of reclaim: bool

    let private isOpen (host: Context) id =
        host.store.Session id |> Option.exists (fun current -> not current.closed)

    let private onBranch (host: Context) id origin =
        isOpen host id && host.store.IsOnBranch(id, origin)

    let private session (host: Context) id =
        host.store.Session id
        |> Option.defaultWith (fun () -> invalidArg (nameof id) "The Session does not exist.")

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

    let search
        (runtime: SessionCoordinator)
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
                                        runtime.InvalidateBinding session)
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

    let private bindChild host authorized child request =
        host.runtime.Run(fun () ->
            if
                not (authorized ())
                || not (isOpen host child)
                || not (host.store.UnfinishedTasks child).IsEmpty
                || not (host.runtime.IsIdle child)
            then
                Error "An idle owned child Session is required."
            else
                let previous = (session host child).settings

                host.config.resolveBindModel previous request
                |> Result.bind (fun resolved ->
                    let next =
                        { previous with
                            model = resolved.model
                            effort = resolved.effort
                            providerProfile = resolved.providerProfile
                        }

                    host.store.Bind(child, fun _ -> next)
                    |> Result.map (fun () ->
                        if previous <> next then
                            host.runtime.InvalidateBinding child

                        next)))
        |> Result.map (fun next ->
            host.config.publish (Event.SessionChanged child)
            next)

    let private rootBudgetSpent (store: Store) (current: Session) =
        store.Session current.root |> Option.exists Loop.budgetSpent

    let private writableParent (catalog: ToolCatalog) (parent: Session) =
        if parent.settings.mode = PermissionMode.Plan then
            Error "Plan mode is read-only and cannot spawn writable child Sessions."
        elif not (Workspace.isWritable parent.settings.workspace) then
            Error "The parent workspace is read-only."
        else
            match Workspace.worktreeRef parent.settings.workspace with
            | Some wt when not (catalog.WorktreeWritable wt) -> Error "The parent worktree is no longer active."
            | _ -> Ok()

    let private mount host (current: Session) childId request cancellation =
        task {
            match request with
            | SpawnWorkspace.None -> return Ok(Workspace.None, None)
            | SpawnWorkspace.ReadOnly ->
                match current.settings.workspace with
                | Workspace.Worktree(wt, _) -> return Ok(Workspace.Worktree(wt, WorkspaceAccess.ReadOnly), None)
                | other -> return Ok(Workspace.readOnlyDirectory (Workspace.directory other), None)
            | SpawnWorkspace.ReadOnlyWorktree id ->
                match host.store.ReviewMount(current.id, id) with
                | Some reviewed when reviewed.workspace = current.settings.workspace ->
                    let! allowed = host.config.worktrees.canRead current reviewed.tree cancellation

                    if allowed then
                        return
                            Workspace.reviewMount "The requested worktree is unavailable." (Some reviewed.tree)
                            |> Result.map (fun workspace -> workspace, Some reviewed)
                    else
                        return Error "The requested worktree is unavailable."
                | _ -> return Error "The requested worktree is unavailable."
            | SpawnWorkspace.Worktree ->
                match writableParent host.catalog current, current.settings.directory with
                | Ok(), Some path ->
                    let! acquired = host.worktrees.Acquire(childId, path, cancellation)
                    return Result.map (fun wt -> Workspace.Worktree(wt, WorkspaceAccess.ReadWrite), None) acquired
                | Error reason, _ -> return Error reason
                | _, None -> return Error "The parent has no repository workspace."
        }

    let private spawnChildSession
        host
        origin
        childId
        (request: SpawnRequest)
        (resolved: Settings)
        (workspace, reviewed)
        (parent: Session)
        fork
        =
        let writable = request.workspace = SpawnWorkspace.Worktree

        let mode = PermissionMode.restrict parent.settings.mode resolved.mode

        if parent.closed then
            Error "The Session is closed."
        elif parent.parent.IsSome then
            Error "Only a Root Session can create a child."
        elif rootBudgetSpent host.store parent then
            Error "The Session budget is spent."
        elif writable && mode = PermissionMode.Plan then
            Error "Plan mode is read-only and cannot spawn writable child Sessions."
        elif parent.settings <> request.parent then
            Error "The parent settings changed before delegation."
        else
            (if writable then
                 writableParent host.catalog parent
             else
                 Ok())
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
                            host.catalog.Adapters parent |> names
                            host.catalog.NewChildAdapters(settings) |> names
                            parent.settings.tools
                            resolved.tools
                            defaultArg request.tools parent.settings.tools
                        ]

                host.store.CommitChildSession(
                    { settings with tools = tools },
                    parent.id,
                    origin,
                    request.prompt,
                    request.autoClose,
                    host.config.clock (),
                    fork,
                    childId,
                    ?reviewedMount = reviewed
                )
                |> Result.map (fun child ->
                    host.wake child.id
                    child))

    let private yieldPrivateTurn (runtime: SessionCoordinator) id (yieldTurn: YieldSignal) =
        runtime.Run(fun () ->
            if not (runtime.HasClientTurn id) then
                yieldTurn.Request())

    let private failed = Outcome.Failed >> ToolResult.ofOutcome

    let private success text =
        ToolResult.ofOutcome (Outcome.Returned [ Part.Text text ])

    let private runAgent host (current: Session) origin yieldTurn request (cancellation: CancellationToken) =
        task {
            let resolved =
                request
                |> Result.bind (fun request ->
                    if current.parent.IsSome then
                        Error "Only a Root Session can create a child."
                    else
                        host.config.resolveSpawn request
                    |> Result.map (fun settings -> request, settings))

            match resolved with
            | Error reason -> return failed reason
            | Ok(request, resolved) when
                request.workspace = SpawnWorkspace.Worktree
                && resolved.mode = PermissionMode.Plan
                ->
                return failed "Plan mode is read-only and cannot spawn writable child Sessions."
            | Ok(request, resolved) ->
                let childId = SessionId(StoreSql.newId ())

                let! mounted = mount host current childId request.workspace cancellation

                match mounted with
                | Error reason -> return failed reason
                | Ok((workspace, _) as mounted) ->
                    let spawn = spawnChildSession host origin childId request resolved mounted

                    let commit fork =
                        host.runtime.Run(fun () ->
                            if cancellation.IsCancellationRequested then
                                Error "The spawn request was cancelled."
                            else
                                match host.store.Session current.id with
                                | None -> Error "The Session is closed."
                                | Some parent -> spawn parent fork)

                    let discard () =
                        match Workspace.ownedWorktree workspace with
                        | Some wt -> host.config.worktrees.discard wt
                        | None -> Task.FromResult(Ok())

                    let! started =
                        task {
                            try
                                return
                                    host.store.WithChildFork(current.id, origin, request.context, cancellation, commit)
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
                            yieldPrivateTurn host.runtime current.id yieldTurn

                        let text =
                            J.objectText
                                [
                                    "auto_close", J.boolean child.autoClose
                                    "base_commit", J.optional J.text (wt |> Option.map _.baseCommit)
                                    "session_id", J.text sid
                                    "worktree_id", J.optional J.text (wt |> Option.map _.id)
                                ]

                        return success text
        }

    let private sendToAgent host (current: Session) origin arguments yieldTurn (cancellation: CancellationToken) =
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
            host.runtime.Run(fun () ->
                cancellation.ThrowIfCancellationRequested()

                match host.store.Session target with
                | Some child when
                    child.parent = Some current.id
                    && Workspace.isWritable child.settings.workspace
                    && (host.store.Session current.id
                        |> Option.exists (fun parent -> parent.settings.mode = PermissionMode.Plan))
                    ->
                    Outcome.Failed "Plan mode cannot send work to a writable child Session."
                | Some child when child.parent = Some current.id && rootBudgetSpent host.store current ->
                    Outcome.Failed "The Session budget is spent."
                | Some child when
                    child.parent = Some current.id
                    && not child.closed
                    && onBranch host current.id origin
                    ->
                    host.store.QueueFromAgent(child.id, origin, current.id, message, host.config.clock ())
                    |> ignore

                    host.wake child.id

                    if wait then
                        yieldPrivateTurn host.runtime current.id yieldTurn

                    Outcome.Returned [ Part.Text "Sent." ]
                | _ -> Outcome.Failed "No open child Session has that ID.")
            |> Task.FromResult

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

    let private manageAgent host (current: Session) origin arguments reviewedTarget (token: CancellationToken) =
        let runtime = host.runtime
        let store = host.store

        task {
            match manageArguments arguments with
            | Error reason -> return Outcome.Failed reason
            | Ok(sid, action) ->
                let child = SessionId sid

                let authorized () =
                    not token.IsCancellationRequested
                    && onBranch host current.id origin
                    && (store.Session child
                        |> Option.exists (fun s -> (action = Close || not s.closed) && s.parent = Some current.id))

                let! result =
                    match action with
                    | Stop ->
                        runtime.Close(fun () ->
                            if authorized () then
                                host.stopSession child
                                Ok(J.objectText [ "session_id", J.text sid; "stopped", J.boolean true ])
                            else
                                Error "An open owned private child is required.")
                        |> Task.FromResult
                    | Bind request ->
                        bindChild host authorized child request
                        |> Result.map (fun s ->
                            J.objectText
                                [
                                    "model", J.text s.model
                                    "provider", J.optional J.text (host.config.providerName s)
                                    "reasoning_effort", J.optional J.text s.effort
                                    "session_id", J.text sid
                                ])
                        |> Task.FromResult
                    | Apply reclaim ->
                        runtime.Close(fun () ->
                            runtime.Run(fun () ->
                                match store.Session current.id, store.Session child with
                                | Some parent, Some target when
                                    not token.IsCancellationRequested
                                    && onBranch host parent.id origin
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
                                            let! applied = host.applyWorktree (wt.id, dir, reclaim, token)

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
                            let! closed = host.closeChild authorized child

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

    let private stopFromTool host id arguments =
        let parse root =
            ToolArguments.requiredText BuiltInTool.TaskStop root "task"

        match ToolArguments.parse BuiltInTool.TaskStop parse arguments with
        | Error reason -> Task.FromResult(Outcome.Failed reason)
        | Ok target ->
            let stop =
                host.runtime.Close(fun () ->
                    host.runtime.Run(fun () ->
                        host.store.Task(TaskId target)
                        |> Option.filter (fun task ->
                            host.store.Session task.session
                            |> Option.exists (fun owner ->
                                not owner.closed && (owner.id = id || owner.parent = Some id)))
                        |> Option.map host.prepareStopTask))

            match stop with
            | Some stop ->
                stop ()
                Task.FromResult(Outcome.Returned [ Part.Text "Stop requested." ])
            | None -> Task.FromResult(Outcome.Failed "No task with that ID belongs to this Session or its descendants.")

    let private runGroup host id origin name arguments (yieldTurn: YieldSignal) (token: CancellationToken) =
        let runtime = host.runtime
        let store = host.store

        let active () =
            isOpen host id && onBranch host id origin && not token.IsCancellationRequested

        task {
            let caller = runtime.Run(fun () -> if active () then store.GroupMember id else None)

            match caller, GroupToolArguments.parse name arguments with
            | None, _ -> return failed "An open, unmuted Group member is required."
            | _, Error reason -> return failed reason
            | Some m, Ok call ->
                let group = m.groupId

                match call with
                | GroupCall.Post(message, handles, wait) ->
                    let result =
                        runtime.Run(fun () ->
                            if not (active ()) then
                                Error "The calling turn is no longer active."
                            else
                                store.PostGroupMessage(
                                    group,
                                    Some id,
                                    message,
                                    GroupDispatch.Handles handles,
                                    host.config.clock (),
                                    ?maxAutoHops = host.config.maxGroupAutoHops
                                )
                                |> Result.map (fun result ->
                                    if wait then
                                        yieldTurn.RequestGroupPost()

                                    match runtime.GroupTurn id with
                                    | Some active when active.wake.groupId = group ->
                                        runtime.SetGroupTurn(
                                            id,
                                            { active with
                                                post = GroupTurnPost.Published
                                            }
                                        )
                                    | _ -> ()

                                    result))

                    match result with
                    | Error reason -> return failed reason
                    | Ok result ->
                        let post = host.announcePost result
                        return success $"Posted [#%d{post.seq}]."
                | GroupCall.Read(after, seqs, limit) ->
                    return
                        runtime.Run(fun () ->
                            if
                                not (active ())
                                || store.GroupMember id |> Option.forall (fun actual -> actual.groupId <> group)
                            then
                                failed "The Group member is unavailable."
                            else
                                store.ReadGroupHistory(group, after, seqs, limit)
                                |> List.map (fun post -> $"[#%d{post.seq}] @%s{post.handle}: %s{post.content}")
                                |> String.concat "\n"
                                |> success)
        }

    let run host (current: Session) origin (task: TaskRecord) reviewedTarget yieldTurn runAdapter =
        match task.name with
        | name when current.parent.IsSome && BuiltInTool.delegation.Contains name ->
            fun _ _ ->
                Task.FromResult(ToolResult.ofOutcome (Outcome.Denied "Only a Root Session can delegate to children."))
        | BuiltInTool.GroupPost
        | BuiltInTool.GroupRead -> fun _ -> runGroup host current.id origin task.name task.arguments yieldTurn
        | BuiltInTool.AgentSpawn ->
            fun _ -> runAgent host current origin yieldTurn (HostTools.agentArguments current.settings task.arguments)
        | BuiltInTool.AgentManage ->
            fun _ token ->
                manageAgent host current origin task.arguments reviewedTarget token
                |> ToolResult.fromTask
        | BuiltInTool.AgentSend ->
            fun _ token ->
                sendToAgent host current origin task.arguments yieldTurn token
                |> ToolResult.fromTask
        | BuiltInTool.TaskStop -> fun _ _ -> stopFromTool host current.id task.arguments |> ToolResult.fromTask
        | BuiltInTool.ToolSearch ->
            fun _ token ->
                search
                    host.runtime
                    host.store
                    host.catalog
                    host.config.deferredMcpThreshold
                    current.id
                    origin
                    task.arguments
                    token.ThrowIfCancellationRequested
                |> ToolResult.ofOutcome
                |> Task.FromResult
        | BuiltInTool.SessionQuery ->
            fun _ cancellation ->
                Task.FromResult(
                    SessionQuery.run host.store current host.config.inlineChars task.arguments cancellation
                    |> ToolResult.ofOutcome
                )
        | _ -> runAdapter
