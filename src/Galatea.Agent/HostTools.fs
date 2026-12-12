namespace Galatea.Agent

open Galatea.Core
open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

type internal ToolCatalog(config: HostConfig, activeWorktree: WorktreeRef -> bool) =
    static member SelectAdapters(snapshot: ToolSnapshot, caps: SessionCapabilities) =
        let tools =
            match snapshot.shell, caps.workspace with
            | Some shell, workspace when workspace <> Workspace.None ->
                shell caps
                :: (snapshot.adapters |> List.filter (fun t -> t.spec.name <> "shell"))
            | _ -> snapshot.adapters

        tools
        |> List.filter (fun t ->
            not (BuiltInTool.automatic.Contains t.spec.name)
            && (not caps.isChild
                || (t.source.Group.IsNone && not (BuiltInTool.rootOnly.Contains t.spec.name)))
            && (caps.workspace <> Workspace.None || not t.requiresWorkspace)
            && (match t.effect with
                | ToolEffect.ReadOnly
                | ToolEffect.ControlledNetwork -> true
                | ToolEffect.IsolatedWrite ->
                    t.spec.name = "shell"
                    || (Workspace.isWritable caps.workspace && caps.mode <> PermissionMode.Plan)
                | ToolEffect.HostOrExternal -> Workspace.isWritable caps.workspace))
        |> List.map (fun t -> t.spec.name, t)
        |> Map.ofList

    member _.WorktreeWritable wt = activeWorktree wt

    static member Capabilities(settings: Settings, child, effective, allowUnsandboxed) =
        {
            isChild = child
            mode = settings.mode
            workspace = effective
            allowUnsandboxed =
                (not child
                 && settings.mode <> PermissionMode.Plan
                 && (match effective with
                     | Workspace.Dir(_, WorkspaceAccess.ReadWrite) -> allowUnsandboxed
                     | _ -> false))
        }

    member private this.Select(settings: Settings, child) =
        let caps =
            ToolCatalog.Capabilities(
                settings,
                child,
                Workspace.effective this.WorktreeWritable settings.workspace,
                config.allowUnsandboxed ()
            )

        ToolCatalog.SelectAdapters(config.toolSnapshot (), caps)

    member this.RootAdapters(settings) = this.Select(settings, false)

    member this.NewChildAdapters(settings) = this.Select(settings, true)

    member this.Adapters(session: Session) =
        this.Select(session.settings, session.parent.IsSome)

module internal HostTools =
    let builtins =
        [
            {
                name = BuiltInTool.AgentSpawn
                description =
                    "Start a child Session. Choose fresh or forked history and a read-only directory, managed worktree, or no workspace. Returns session_id and input_id immediately, with worktree_id and base_commit for a worktree. Set wait to yield for the reply. Private children close after answering by default unless they own a writable worktree. Set auto_close to override."
                schema =
                    """{"type":"object","properties":{"wait":{"type":"boolean"},"auto_close":{"type":"boolean"},"instructions":{"type":"string"},"reasoning_effort":{"type":["string","null"]},"prompt":{"type":"string"},"tools":{"type":"array","items":{"type":"string"}},"context":{"enum":["fresh","fork"]},"workspace":{"enum":["readonly","worktree","none","readonly_worktree"]},"worktree_id":{"type":"string"},"model":{"type":"string"},"provider":{"type":"string"},"profile":{"type":"string"}},"required":["prompt"]}"""
            }
            {
                name = BuiltInTool.AgentSend
                description =
                    "Send a follow-up to an open private child and receive input_id. Set wait to yield for the reply."
                schema =
                    """{"type":"object","properties":{"wait":{"type":"boolean"},"session":{"type":"string"},"message":{"type":"string"}},"required":["session","message"]}"""
            }
            {
                name = BuiltInTool.AgentManage
                description =
                    "Stop, rebind, or close a private child, or apply its sealed worktree into your writable directory. Set reclaim on apply to remove the worktree after success."
                schema =
                    """{"type":"object","additionalProperties":false,"properties":{"action":{"enum":["stop","bind_model","close","apply"]},"reclaim":{"type":"boolean"},"session":{"type":"string"},"provider":{"type":"string"},"model":{"type":"string"},"reasoning_effort":{"type":["string","null"]}},"required":["action","session"]}"""
            }
            {
                name = BuiltInTool.TaskStop
                description =
                    "Stop a background task in this Session or an open direct child. An Unknown outcome may leave side effects. Check the actual state before retrying."
                schema = """{"type":"object","properties":{"task":{"type":"string"}},"required":["task"]}"""
            }
            {
                name = BuiltInTool.AskUser
                description =
                    "Ask the user a question when a decision belongs to them. The current turn waits for the user and receives their answer as this call’s result. Offer up to 6 short options (60 characters each) when they help; the user can always answer in their own words."
                schema =
                    """{"type":"object","properties":{"question":{"type":"string"},"options":{"type":"array","items":{"type":"string"}}},"required":["question"]}"""
            }
            {
                name = BuiltInTool.Todo
                description = "Replace the Session checklist."
                schema =
                    """{"type":"object","additionalProperties":false,"required":["items"],"properties":{"items":{"type":"array","description":"Replace the whole checklist in order. Supply 0 to 12 items. Use [] to clear it.","items":{"type":"object","additionalProperties":false,"required":["title","status"],"properties":{"title":{"type":"string","description":"A nonblank single-line title of at most 200 UTF-8 bytes."},"status":{"type":"string","enum":["pending","in_progress","done","skipped","failed"]}}}}}}"""
            }
            {
                name = BuiltInTool.GroupPost
                description =
                    "Only during a Group turn, post a timeline message and optionally wake the named members. Posts commit with batch results. Set wait on the last ordered call to yield."
                schema =
                    """{"type":"object","additionalProperties":false,"properties":{"message":{"type":"string"},"wake":{"type":"array","items":{"type":"string"}},"wait":{"type":"boolean"}},"required":["message"]}"""
            }
            {
                name = BuiltInTool.GroupRead
                description =
                    "Read committed Group history without moving your unread cursor. Pass next_after as after to continue."
                schema =
                    """{"type":"object","additionalProperties":false,"properties":{"after":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":64,"default":32},"seqs":{"type":"array","maxItems":64,"items":{"type":"integer","minimum":1}}},"required":[]}"""
            }
            ToolSearch.spec
            SessionQuery.spec
        ]

    let builtInNames = builtins |> List.map _.name |> Set.ofList
    let usesLeafSlot name = not (builtInNames.Contains name)

    let find (adapters: Map<string, ToolAdapter>) name =
        if builtInNames.Contains name then
            Some(ToolEffect.ReadOnly, None)
        else
            adapters.TryFind name
            |> Option.map (fun adapter -> adapter.effect, Some adapter)

    let isGroupMutation name = name = BuiltInTool.GroupPost

    let isOrderedMutation name =
        isGroupMutation name
        || name = BuiltInTool.AgentManage
        || name = BuiltInTool.AgentSend

    let available (member_: GroupMemberRecord option) name =
        not (BuiltInTool.isGroup name) || member_.IsSome

    let offered
        (config: HostConfig)
        nonInteractive
        isChild
        member_
        adapters
        (settings: Settings)
        activated
        hasStoppableTasks
        =
        let deferred = ToolSearch.deferred config.deferredMcpThreshold adapters settings

        let tools =
            adapters
            |> Map.values
            |> Seq.filter (fun a -> deferred.IsNone || a.source.Group.IsNone || Set.contains a.spec.name activated)
            |> Seq.map _.spec
            |> List.ofSeq

        let builtins =
            builtins
            |> List.choose (fun spec ->
                if spec.name = BuiltInTool.ToolSearch then
                    deferred |> Option.map ToolSearch.describe
                elif spec.name = BuiltInTool.TaskStop && not hasStoppableTasks then
                    None
                elif
                    spec.name = BuiltInTool.AskUser
                    && (nonInteractive || settings.escalation = EscalationPolicy.Deny)
                then
                    None
                elif available member_ spec.name then
                    Some spec
                else
                    None)

        Loop.offered isChild builtins tools settings

    let reasoningEffort tool root =
        match ToolArguments.property root "reasoning_effort" with
        | None -> Ok None
        | Some value when value.ValueKind = JsonValueKind.Null -> Ok(Some None)
        | Some value ->
            match ToolArguments.tryText value with
            | Some tier when not (String.IsNullOrWhiteSpace tier || tier.Contains '\000') -> Ok(Some(Some tier))
            | _ -> Error $"%s{tool} invalid field 'reasoning_effort'."

    let private spawnArguments parent root =
        let field = ToolArguments.text root
        let fields = ToolArguments.fields root

        let invalid =
            fields
            |> List.tryFind (function
                | "wait"
                | "auto_close"
                | "reasoning_effort"
                | "tools" -> false
                | "prompt"
                | "context"
                | "workspace"
                | "worktree_id"
                | "provider"
                | "model"
                | "profile"
                | "instructions" as name ->
                    field name
                    |> Option.forall (fun text -> String.IsNullOrWhiteSpace text || text.Contains '\000')
                | _ -> true)

        let prompt = ToolArguments.requiredText BuiltInTool.AgentSpawn "prompt" root

        let tools =
            ToolArguments.optional root "tools" (ToolArguments.array ToolArguments.tryText >> Option.map Some) None

        let context = SpawnContext.tryParse (field "context")
        let workspace = SpawnWorkspace.tryParse (field "workspace") (field "worktree_id")

        match prompt, invalid, context, workspace, tools with
        | Error reason, _, _, _, _ -> Error reason
        | _, Some name, _, _, _ -> Error $"agent_spawn invalid field '%s{name}'."
        | _, _, None, _, _ -> Error "agent_spawn context must be fresh or fork."
        | _, _, _, None, _ -> Error "agent_spawn workspace or worktree_id is invalid."
        | _, _, _, _, None -> Error "agent_spawn 'tools' must be an array of strings."
        | Ok prompt, None, Some context, Some workspace, Some tools ->
            let wait = ToolArguments.optionalBool root "wait" false

            let autoClose =
                ToolArguments.optionalBool root "auto_close" (workspace <> SpawnWorkspace.Worktree)

            match wait, autoClose, reasoningEffort BuiltInTool.AgentSpawn root with
            | None, _, _ -> Error "agent_spawn wait must be a boolean."
            | _, None, _ -> Error "agent_spawn auto_close must be a boolean."
            | _ when not (ToolArguments.unique fields) -> Error "agent_spawn contains duplicate fields."
            | _, _, Error reason -> Error reason
            | Some wait, Some autoClose, Ok effort ->
                Ok
                    {
                        parent = parent
                        wait = wait
                        autoClose = autoClose
                        prompt = prompt
                        context = context
                        workspace = workspace
                        provider = field "provider"
                        model = field "model"
                        profile = field "profile"
                        instructions = field "instructions"
                        effort = effort
                        tools = Option.map Set.ofList tools
                    }

    let agentArguments parent =
        ToolArguments.parse BuiltInTool.AgentSpawn (spawnArguments parent)

    let writeSaved sessionDirectory files =
        for relative: string, text: string in files do
            let path = Path.Combine(sessionDirectory, relative)
            let directory = Directory.CreateDirectory(Path.GetDirectoryName path |> nonNull)

            let temporary =
                Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".galatea.tmp")

            let stream =
                new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

            let mutable moved = false

            try
                do
                    use stream = stream
                    stream.Write(Encoding.UTF8.GetBytes text)
                    stream.Flush(flushToDisk = true)

                File.Move(temporary, path, overwrite = true)
                moved <- true
            finally
                if not moved then
                    File.Delete temporary

    let private permissionScope (config: HostConfig) (current: Session) sessionDirectory cancellation =
        let extraDirs =
            if current.parent.IsSome then
                []
            else
                current.settings.effectiveExtraDirs

        config.permissionScope
            current
            {
                directory = current.settings.directory
                sessionDirectory = sessionDirectory
                projectMemory = None
                worktreeRoot = None
                readablePaths = []
                deniedPaths = []
                extraDirs = extraDirs
                readOnlyExtraPaths = ExtraDir.readOnlyPaths extraDirs
                protectedPaths = []
                home = config.home
            }
            cancellation

    let context
        config
        (current: Session)
        (record: TaskRecord)
        offeredTools
        sessionDirectory
        write
        commitObservation
        (reviewed: ReviewedTarget)
        yieldTurn
        =
        let (TaskId taskId) = record.id

        let savedDirectory =
            lazy (Directory.CreateDirectory(Path.Combine(sessionDirectory, "files")))

        let mutable saves = 0

        {
            isChild = current.parent.IsSome
            session = current.id
            turn = record.turn
            settings = current.settings
            offeredTools = offeredTools
            directory = current.settings.directory
            sessionDirectory = sessionDirectory
            reviewedPath =
                match reviewed.Target with
                | Target.Path path -> Some path
                | _ -> None
            reviewedRevision =
                match reviewed with
                | ReviewedTarget.Edit(_, revision, _, _) -> Some revision
                | ReviewedTarget.Other _ -> None
            worktreeReads =
                fun cancellation ->
                    task {
                        let! scope = permissionScope config current sessionDirectory cancellation

                        return
                            scope
                            |> Result.map (fun scope ->
                                scope.worktreeRoot,
                                scope.readablePaths
                                |> List.filter (fun path ->
                                    scope.worktreeRoot
                                    |> Option.exists (fun root -> Galatea.HostPaths.protects root path)))
                    }
            commitObservation = commitObservation
            yieldTurn = yieldTurn
            write = write
            save =
                fun name bytes ->
                    let sequence = Interlocked.Increment(&saves)

                    let relative =
                        Path.Combine("files", $"%s{taskId}-%d{sequence}-%s{Path.GetFileName name}")

                    savedDirectory.Value |> ignore

                    use stream =
                        new FileStream(Path.Combine(sessionDirectory, relative), FileMode.CreateNew)

                    stream.Write bytes
                    FileRef relative
        }

    let hostScopeDisabled config target =
        match target with
        | Target.Scope CommandScope.Unsandboxed -> not (config.allowUnsandboxed ())
        | _ -> false

    let hostScopeDisabledReason =
        "Unsandboxed commands are disabled by permissions.allow_unsandboxed."

    let decide
        (store: Store)
        (config: HostConfig)
        (classifier: Classifier option)
        (acquire: CancellationToken -> Task<Result<IDisposable, string>>)
        (track: Task -> unit)
        nonInteractive
        (current: Session)
        (call: ToolCall)
        adapters
        tool
        (cancellation: CancellationToken)
        =
        task {
            let applying root =
                Ok(ToolArguments.text root "action" = Some "apply")

            let subject =
                match tool with
                | None -> Error "This tool is not available."
                | Some _ when
                    call.name = BuiltInTool.AgentManage
                    && ToolArguments.parse call.name applying call.arguments = Ok true
                    ->
                    match current.settings.workspace with
                    | Workspace.Dir(dir, WorkspaceAccess.ReadWrite) ->
                        Ok
                            {
                                tool = call.name
                                effect = ToolEffect.IsolatedWrite
                                target = Target.Path dir
                            }
                    | _ -> Error "Applying a worktree requires a writable directory workspace."
                | Some(effect, adapter) ->
                    let target =
                        match adapter with
                        | Some(adapter: ToolAdapter) ->
                            adapter.target
                                {
                                    directory = current.settings.directory
                                    workspace = current.settings.workspace
                                    sessionDirectory = store.SessionDirectory current.id
                                }
                                call.arguments
                        | _ -> Ok Target.Nothing

                    target
                    |> Result.map (fun target ->
                        {
                            tool = call.name
                            effect =
                                match call.name, target with
                                | "shell", Target.Scope CommandScope.NetworkSandbox -> ToolEffect.ControlledNetwork
                                | "shell", Target.Scope CommandScope.Unsandboxed -> ToolEffect.HostOrExternal
                                | "shell", Target.Scope CommandScope.OfflineSandbox when
                                    current.settings.mode = PermissionMode.Plan
                                    ->
                                    ToolEffect.ReadOnly
                                | _ -> effect
                            target = target
                        })

            let deny reason =
                Decision.Deny reason, ReviewedTarget.Other Target.Nothing

            match subject with
            | Error message -> return deny message
            | Ok _ when current.parent.IsSome && BuiltInTool.delegation.Contains call.name ->
                return deny "Only a Root Session can delegate to children."
            | Ok _ when
                BuiltInTool.isGroup call.name
                && not (available (store.GroupMember current.id) call.name)
                ->
                return deny "This Group tool is unavailable to the Session."
            | Ok _ when
                call.name = BuiltInTool.ToolSearch
                && (ToolSearch.deferred config.deferredMcpThreshold adapters current.settings).IsNone
                ->
                return deny ToolSearch.unavailable
            | Ok _ when
                not (
                    call.name = BuiltInTool.ToolSearch
                    || BuiltInTool.isGroup call.name
                    || current.settings.tools.Contains call.name
                )
                ->
                return deny "This tool is not selected for the Session."
            | Ok {
                     target = Target.Scope CommandScope.Unsandboxed
                 } when current.parent.IsSome -> return deny "Child sessions cannot use unsandboxed shell."
            | Ok {
                     target = Target.Scope CommandScope.NetworkSandbox
                 } when current.parent.IsSome -> return deny "Child sessions cannot use network-enabled shell."
            | Ok {
                     target = Target.Path _ | Target.Scope _
                 } when current.settings.workspace = Workspace.None -> return deny "This Session has no workspace."
            | Ok subject when hostScopeDisabled config subject.target -> return deny hostScopeDisabledReason
            | Ok subject ->

                let rules = lazy (config.rules ())

                let! decision =
                    task {
                        let! scope =
                            permissionScope config current (store.SessionDirectory current.id) cancellation

                        match
                            scope
                            |> Result.bind (fun scope ->
                                match
                                    current.parent.IsSome && Workspace.isWritable current.settings.workspace,
                                    subject.effect,
                                    subject.target
                                with
                                | _, ToolEffect.ReadOnly, Target.Path path when
                                    Workspace.isBlindReview current.settings.workspace
                                    && not (
                                        scope.directory |> Option.exists (fun root -> Permissions.within root path)
                                    )
                                    && not (Permissions.within scope.sessionDirectory path)
                                    ->
                                    Error "Blind reviews can read only their mounted worktree and Session files."
                                | _, ToolEffect.ReadOnly, Target.Path path when
                                    current.parent.IsSome
                                    && Permissions.requiresReadApproval
                                        scope.deniedPaths
                                        scope.sessionDirectory
                                        scope.projectMemory
                                        path
                                    ->
                                    Error "Child Sessions cannot read protected data."
                                | _, ToolEffect.IsolatedWrite, Target.Path path when
                                    scope.worktreeRoot
                                    |> Option.exists (fun root -> Galatea.HostPaths.protects root path)
                                    && not (
                                        Workspace.ownedWorktree current.settings.workspace
                                        |> Option.exists (fun wt ->
                                            scope.directory = Some wt.path
                                            && Permissions.within wt.path path
                                            && (store.GetWorktree wt.id
                                                |> Option.exists (fun row ->
                                                    row.state = WorktreeState.Active
                                                    && row.ownerSession = Some current.id)))
                                    )
                                    ->
                                    Error "Managed worktree writes require the active owning Session."
                                | true, _, _ when scope.directory <> current.settings.directory ->
                                    Error "The writable child workdir no longer resolves to its bound path."
                                | true, ToolEffect.IsolatedWrite, Target.Path path when
                                    not (scope.directory |> Option.exists (fun root -> Permissions.within root path))
                                    || List.exists
                                        (fun root -> Galatea.HostPaths.protects root path)
                                        scope.protectedPaths
                                    ->
                                    Error "Child file writes must stay within its workdir and outside protected paths."
                                | _ ->
                                    Ok(
                                        Permissions.decide
                                            current.settings.mode
                                            current.settings.escalation
                                            rules.Value
                                            scope
                                            subject,
                                        scope.extraDirs
                                    )),
                            classifier
                        with
                        | Ok(Decision.Classify, _), None -> return Decision.Ask
                        | Ok(Decision.Classify, extraDirs), Some classify ->
                            use timeout = CancellationTokenSource.CreateLinkedTokenSource cancellation
                            timeout.CancelAfter config.classifierTimeout

                            let request =
                                {
                                    settings =
                                        { current.settings with
                                            extraDirs = extraDirs
                                        }
                                    userMessages = Loop.recentUserRequests 5 (store.Path current.id)
                                    call = call
                                    subject = subject
                                }

                            let token = timeout.Token

                            let! verdict =
                                task {
                                    try
                                        match! acquire token with
                                        | Error reason -> return Error reason
                                        | Ok lease ->
                                            let judged =
                                                task {
                                                    use _lease = lease
                                                    token.ThrowIfCancellationRequested()

                                                    let! verdict =
                                                        task {
                                                            try
                                                                return! classify request token
                                                            // boundary: Classifier failures require a human decision.
                                                            with failure ->
                                                                return Error failure.Message
                                                        }

                                                    verdict
                                                    |> Result.iter (fun (_, usage) -> store.AddSpend(current.id, usage))

                                                    return verdict
                                                }

                                            track judged

                                            Galatea.Sync.observeFault judged

                                            return! judged.WaitAsync token
                                    with :? OperationCanceledException when token.IsCancellationRequested ->
                                        return Error "The classifier was cancelled or timed out."
                                }

                            return
                                match verdict with
                                | Ok(Verdict.Allow, _) -> Decision.Allow
                                | Ok(Verdict.Block, _)
                                | Error _ -> Decision.Ask
                        | Ok(decision, _), _ -> return decision
                        | Error reason, _ -> return Decision.Deny reason
                    }

                match call.name, subject.target, decision with
                | _ when nonInteractive && (decision = Decision.Ask || call.name = BuiltInTool.AskUser) ->
                    return deny $"Non-interactive turns cannot prompt for {call.name}."
                | BuiltInTool.ApplyPatch, Target.Path path, (Decision.Ask | Decision.Allow) ->
                    match config.editRevision path with
                    | Error reason -> return deny reason
                    | Ok revision -> return decision, ReviewedTarget.Edit(path, revision, current.settings, rules.Value)
                | _ -> return decision, ReviewedTarget.Other subject.target
        }

    /// Waits for completion, the inline deadline, or an interrupt, then answers the call exactly once.
    let reply waitEnded (record: TaskRecord) (completed: Task) (remaining: TimeSpan) (cancellation: CancellationToken) =
        task {
            if not completed.IsCompleted && remaining <> TimeSpan.Zero then
                use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
                let! _ = Task.WhenAny(completed, Task.Delay(remaining, deadline.Token))
                deadline.Cancel()

            if completed.IsFaulted then
                do! completed

            return
                match waitEnded record.id with
                | Some outcome -> TaskReply.Finished outcome
                | None -> TaskReply.Started(record.id, record.output)
        }

    let recentPaths (adapters: Map<string, ToolAdapter>) workspace sessionDirectory path =
        let scope =
            {
                directory = Workspace.directory workspace
                workspace = workspace
                sessionDirectory = sessionDirectory
            }

        let target (call: ToolCall) =
            adapters
            |> Map.tryFind call.name
            |> Option.bind (fun adapter ->
                match adapter.target scope call.arguments with
                | Ok(Target.Path path) -> Some path
                | _ -> None)

        Loop.recentTouchedFiles 10 target path
