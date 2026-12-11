namespace Galatea.App.Backend

open System
open System.Globalization
open System.IO
open System.Runtime.ExceptionServices
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Agent
open Galatea.App
open Galatea.App.Common
open Galatea.App.Transport
open Galatea.App.Tools
open Galatea.App.Providers
open Galatea.App.Common.ResultWorkflow

module internal SessionBindings =
    let fromProfile profile requested field =
        requested |> Option.orElseWith (fun () -> profile |> Option.bind field)

    let private freeze (configuration: ClientSettings.State) (model: ProviderConfiguration) (settings: Settings) =
        { settings with
            providerProfile = configuration.Bindings.Snapshot(Some model)
            model = model.model
            effort = model.reasoningEffort
        }

    let select
        (configuration: ClientSettings.State)
        config
        fallback
        (profile: Profile option)
        (request: ModelBindingRequest)
        =
        let provider = fromProfile profile request.provider _.provider
        let model = fromProfile profile request.model _.model

        let effort =
            fromProfile profile request.effort (fun p -> p.reasoning_effort |> Option.map Some)

        Config.selectModel configuration.LookupWindow config fallback provider model effort
        |> Result.map (function
            | Some selected -> freeze configuration selected
            | None ->
                fun settings ->
                    { settings with
                        model = defaultArg model settings.model
                        effort = defaultArg effort settings.effort
                    })

    let rebind (configuration: ClientSettings.State) current config (request: ModelBindingRequest) =
        configuration.Bindings.Read current
        |> Result.bind (fun fallback ->
            Config.rebindModel
                configuration.LookupWindow
                (config ())
                fallback
                request.provider
                request.model
                request.effort)
        |> Result.map (Option.map (freeze configuration))

[<NoComparison>]
type private ReservationAttempt =
    | Acquired of IDisposable
    | Wait of Task
    | Refused of string

/// Owns the core host and projects its state to the client protocol.
type internal AgentService
    private
    (
        directory: string,
        configuration: ClientSettings.State,
        store: Store,
        transport: SocketInput.SocketTransport,
        services: Services,
        recoveryNotices: string list,
        stopping: CancellationTokenSource
    ) as this =

    let historyCursorTag = BackendProjection.historyCursorTag ()

    let model = services.model ModelThinking.Configured
    let instance = transport.Instance
    let profileGate = Lock()
    let configurationGate = Lock()
    let mutable syncedUnsandboxed = configuration.AllowUnsandboxed()

    let mutable presentation = Presentation.empty

    let excludeTools unavailable catalog =
        (catalog, unavailable)
        ||> List.fold (fun catalog name -> Map.remove name catalog)

    let excludeNames unavailable names =
        (names, unavailable) ||> List.fold (fun names name -> Set.remove name names)

    let currentTools = services.tools.snapshot

    let fileLength id =
        let folder = store.SessionDirectory id
        fun (FileRef relative) -> BackendFiles.length (Path.Combine(folder, relative))

    let publishPresentation (notifications, next) =
        presentation <- next
        notifications |> List.iter transport.Publish

    let modelProfile = configuration.Bindings.Read >> Result.toOption >> Option.flatten

    let contextLimits settings =
        match modelProfile settings with
        | Some model ->
            {
                window = model.contextWindow
                reservedOutput = model.maxOutputTokens
                maxInput = ModelRegistry.maxInput model.kind model.baseUrl model.model model.reasoningEffort
            }
        | None ->
            {
                window = ModelWindows.fallback
                reservedOutput = ModelWindows.defaultOutput
                maxInput = None
            }

    let classify (request: ClassifyRequest) cancellation =
        let current = configuration.Current
        let policy = current.permissions.classifier

        match
            current.classifierModel
            |> traverseOption (Config.refreshWindow configuration.LookupWindow)
        with
        | Error reason -> Task.FromResult(Error reason)
        | Ok(Some classifier) ->
            let binding =
                { request.settings with
                    providerProfile = configuration.Bindings.Snapshot(Some classifier)
                    model = classifier.model
                    effort = classifier.reasoningEffort
                }

            AutoClassifier.ofModelWithPolicy policy model { request with settings = binding } cancellation
        | Ok None when request.settings.providerProfile.IsSome ->
            AutoClassifier.ofModelWithPolicy
                policy
                (services.model ModelThinking.Suppressed)
                { request with
                    settings = { request.settings with effort = None }
                }
                cancellation
        | Ok None -> Task.FromResult(Error "No classifier model is configured for this Session.")

    let instructions (settings: InstructionKey) =
        let prompt = AgentInstructions.buildKey directory settings

        if settings.rawPrompt then
            prompt
        else
            AgentInstructions.forMode settings.mode prompt

    let resolveSpawn (request: SpawnRequest) =
        result {
            let parent = request.parent
            let! profile = traverseOption (Profiles.get directory) request.profile
            let! fallback = configuration.Bindings.Read parent

            let! applyModel =
                SessionBindings.select
                    configuration
                    configuration.Current
                    fallback
                    profile
                    {
                        provider = request.provider
                        model = request.model
                        effort = request.effort
                    }

            return
                { applyModel parent with
                    profile = request.profile |> Option.orElse parent.profile
                    rawPrompt =
                        profile
                        |> Option.map (fun p -> defaultArg p.raw_prompt false)
                        |> Option.defaultValue parent.rawPrompt
                    instructions =
                        SessionBindings.fromProfile profile request.instructions (fun role -> Some role.system_prompt)
                        |> Option.orElse parent.instructions
                    tools =
                        SessionBindings.fromProfile profile request.tools (fun role ->
                            role.tools |> Option.map Set.ofList)
                        |> Option.defaultValue parent.tools
                    mode =
                        profile
                        |> Option.bind _.permission_mode
                        |> Option.map PermissionModes.toCore
                        |> Option.defaultValue parent.mode
                }
        }

    let readableWorktrees (reader: Session) cancellation =
        let common =
            lazy
                (match reader.settings.directory with
                 | Some path -> WorktreeHost.gitCommonDir path cancellation
                 | None -> Task.FromResult None)

        HostConfig.worktreeReader
            store
            (fun tree ->
                task {
                    let! repo = common.Value
                    return repo |> Option.exists (HostFilePath.samePath tree.repoRoot)
                })
            reader

    let extraDirAvailable (extra: ExtraDir) =
        match HostFilePath.resolveRealPath extra.path with
        | Error _ -> false
        | Ok actual -> Directory.Exists actual && HostFilePath.samePath extra.path actual

    let privatePaths home =
        result {
            let! credentials = PathPolicy.credentials home directory
            let! tempRoot = SessionTemp.root directory
            return credentials.deniedPaths, tempRoot
        }

    let readScope home sessionDirectory workspace =
        result {
            let! credentials, tempRoot = privatePaths home
            let! data = HostFilePath.resolveRealPath directory
            let! actual = HostFilePath.resolveRealPath sessionDirectory
            let expected = Path.Combine(data, Path.GetRelativePath(directory, sessionDirectory))
            do! check (actual = expected) "The Session file directory contains a symbolic link."

            let memory =
                if Workspace.isBlindReview workspace then
                    None
                else
                    Workspace.projectMemoryDirectory workspace
                    |> Option.map (ProjectMemory.forBoundWorkspace directory)
                    |> Option.bind (fun file -> file.ResolveDirectory() |> Result.toOption)

            return tempRoot, credentials, actual, memory
        }

    let permissionPaths workspace (scope: Scope) =
        result {
            let! tempRoot, credentials, sessionDirectory, memory =
                readScope scope.home scope.sessionDirectory workspace

            let denied = tempRoot :: credentials
            let! root = WorktreeHost.root directory
            let! workdir = traverseOption HostFilePath.resolveRealPath scope.directory

            let! home =
                if Path.IsPathFullyQualified scope.home then
                    HostFilePath.resolveRealPath scope.home
                else
                    Ok ""

            let workdir =
                workdir
                |> Option.filter (PathPolicy.validateWorkdir credentials tempRoot >> Result.isOk)

            let extraDirs =
                scope.extraDirs
                |> List.filter (fun extra ->
                    extraDirAvailable extra
                    && Result.isOk (PathPolicy.validateExtra credentials directory (Some root) tempRoot extra.path))

            let! git =
                Option.toList workdir @ (extraDirs |> List.map _.path)
                |> traverse (PathPolicy.gitProtection false)

            let gitPaths =
                git
                |> List.collect (fun paths -> paths.existing @ paths.aliases @ paths.missing)

            return
                { scope with
                    worktreeRoot = Some root
                    directory = workdir
                    sessionDirectory = sessionDirectory
                    projectMemory = memory
                    readablePaths =
                        if Workspace.isBlindReview workspace then
                            []
                        else
                            PathPolicy.readablePaths scope.home (root :: denied)
                    extraDirs = extraDirs
                    home = home
                    deniedPaths = denied
                    protectedPaths = denied @ gitPaths
                }
        }

    let hostConfig =
        let snapshot = currentTools ()

        let defaults = HostConfig.defaults store model snapshot.adapters

        { defaults with
            providerName = modelProfile >> Option.map _.provider
            retainedResult = SkillTool.loadedName
            retentionHeading = "Latest loaded Skills:"
            instructions = instructions
            toolSnapshot = currentTools
            resolveSpawn = resolveSpawn
            resolveBindModel =
                fun settings request ->
                    SessionBindings.rebind configuration settings (fun () -> configuration.Current) request
                    |> Result.bind (ofOption "A configured provider is required.")
                    |> Result.map (fun applyModel -> applyModel settings)
            worktrees.canRead =
                fun reader ct ->
                    let readable = readableWorktrees reader ct

                    fun tree ->
                        task {
                            let! allowed = readable tree
                            return allowed && Result.isOk (WorktreeHost.ownedPath directory tree.reference)
                        }
            worktrees.discard = WorktreeHost.discardUnclaimedAsync directory store
            worktrees.acquire =
                fun _ repo lease ct -> WorktreeHost.acquireWorktree directory store lease.Register repo ct
            worktrees.apply = WorktreeHost.createApply directory
            worktrees.seal = WorktreeHost.sealWorktree directory
            worktrees.reclaim = WorktreeHost.reclaimWorktree directory
            onSessionEnded = SessionTemp.remove directory
            onSessionCompacted = SessionTemp.clearCache directory
            stop = services.stop
            permissionScope =
                fun session scope ct ->
                    task {
                        match permissionPaths session.settings.workspace scope with
                        | Error reason -> return Error reason
                        | Ok scope ->
                            let canRead = readableWorktrees session ct
                            let readable = ResizeArray<string>()

                            let isAvailable (tree: WorktreeRecord) =
                                tree.state = WorktreeState.Active || tree.state = WorktreeState.Sealed

                            let trees = store.ListWorktrees() |> List.filter isAvailable

                            let mounted =
                                result {
                                    match session.settings.workspace with
                                    | Workspace.Worktree(reference, WorkspaceAccess.ReadOnly) ->
                                        do!
                                            check
                                                (trees |> List.exists (fun tree -> tree.reference = reference))
                                                "The mounted worktree is unavailable."

                                        let! path = WorktreeHost.ownedPath directory reference
                                        return Some path
                                    | _ -> return None
                                }

                            match mounted with
                            | Error reason -> return Error reason
                            | Ok ownPath ->
                                ownPath |> Option.iter readable.Add

                                for tree in trees do
                                    ct.ThrowIfCancellationRequested()

                                    if not (ownPath |> Option.exists (HostFilePath.samePath tree.path)) then
                                        let! allowed = canRead tree

                                        if allowed then
                                            match WorktreeHost.ownedPath directory tree.reference with
                                            | Ok path -> readable.Add path
                                            | Error _ -> ()

                                return
                                    Ok
                                        { scope with
                                            readablePaths = scope.readablePaths @ List.ofSeq readable
                                        }
                    }
            allowUnsandboxed = configuration.AllowUnsandboxed
            rules = fun () -> configuration.Current.permissions.rules
            classifier = Some classify
            contextLimits = contextLimits
            publish = this.OnEvent
        }

    let agent = lazy Host.Start(store, hostConfig, cancellation = stopping.Token)

    /// The allow rules that would cover exactly one call of an adapter tool, as configuration text.
    let suggest adapters (session: Session, workdir) name arguments =
        let sessionDirectory = store.SessionDirectory session.id

        adapters session
        |> List.tryFind (fun t -> t.spec.name = name)
        |> Option.bind (fun adapter ->
            adapter.target
                {
                    directory = workdir
                    workspace = session.settings.workspace
                    sessionDirectory = sessionDirectory
                }
                arguments
            |> Result.toOption
            |> Option.filter (function
                | Target.Path path when adapter.kind = ToolKind.Read ->
                    match readScope hostConfig.home sessionDirectory session.settings.workspace with
                    | Error _ -> false
                    | Ok(tempRoot, credentials, files, memory) ->
                        not (Permissions.requiresReadApproval (tempRoot :: credentials) files memory path)
                | _ -> true)
            |> Option.bind (fun target ->
                Permissions.suggest
                    {
                        tool = name
                        kind = adapter.kind
                        target = target
                    }))
        |> Option.map (List.map Permissions.format)

    let context: ProjectionContext =
        {
            instance = instance
            group = None
            worktree = None
            inlineToolFacts = fun stored call -> store.InlineToolFacts(stored, call)
            toolKind =
                fun name ->
                    HostTools.find
                        (ToolSet.rootAdapters directory (configuration.AllowUnsandboxed()) (currentTools ()))
                        name
                    |> Option.map fst
            suggest = fun session name arguments -> suggest agent.Value.SessionAdapters session name arguments
            // Compaction runs when the request plus the reserved output reaches the window, so clients
            // measure context against the input budget that remains.
            providerName = modelProfile >> Option.map _.provider
            contextWindow = fun session -> (contextLimits session.settings).usableInput
        }

    let observationContext (observed: SessionObservation) =
        let session = observed.summary.session

        { context with
            group = store.GroupOf session.id
            worktree =
                Workspace.worktreeRef session.settings.workspace
                |> Option.bind (fun tree -> store.GetWorktree tree.id)
        }

    let observedDetail observation =
        BackendProjection.snapshot (observationContext observation) observation

    let groupSnapshot id =
        let stepping, active = agent.Value.GroupActivity()

        store.ObserveGroup id
        |> Option.map (fun (row, sessions, wakes) ->
            let activeMembers =
                wakes
                |> List.choose (fun wake ->
                    if wake.attachedSeq.IsSome && active.Contains wake.inputId then
                        Some wake.sessionId
                    else
                        None)
                |> Set.ofList

            let facts =
                row.members
                |> List.map (fun member_ ->
                    let sid = member_.sessionId
                    let memberSession, tasks = sessions[sid]

                    let state =
                        SessionState.fromTasks
                            memberSession.closed
                            (stepping.Contains sid)
                            (tasks |> List.map (fun t -> t.id, t.state))

                    member_,
                    memberSession.settings.workspace,
                    Some state,
                    activeMembers.Contains sid,
                    tasks |> List.tryPick (BackendProjection.question context memberSession))

            GroupProjection.snapshot row wakes facts)

    /// Listing rows keep only summary fields, so they skip the pending question and its tool suggestions.
    let listingEntries stepping =
        List.map (fun ((summary: SessionSummaryRecord), group, tree) ->
            let active = Set.contains summary.session.id stepping
            let state = SessionState.derive summary.session summary.unfinishedTasks active

            let snapshot =
                BackendProjection.snapshotSummary
                    instance
                    group
                    tree
                    (context.contextWindow summary.session)
                    (context.providerName summary.session.settings)
                    None
                    state
                    active
                    summary

            BackendProjection.listEntry snapshot summary)

    // Reserve all affected roots together, including both ends of a fork.
    let reservationGate = Lock()

    let reservations =
        Collections.Generic.Dictionary<Choice<SessionId, GroupId>, bool * TaskCompletionSource<unit>>()

    let conflictingEdit = "A conflicting Session or Group edit is in progress."

    // A conflict handler runs under the reservation gate, using the current owners of all keys.
    let attempt keys group acquired conflict =
        Galatea.Sync.withLock reservationGate (fun () ->
            let conflicts =
                keys
                |> List.choose (fun key ->
                    match reservations.TryGetValue key with
                    | true, value -> Some value
                    | _ -> None)

            match conflicts with
            | [] ->
                let released =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                for key in keys do
                    reservations.Add(key, (group, released))

                let lease =
                    { new IDisposable with
                        member _.Dispose() =
                            Galatea.Sync.withLock reservationGate (fun () ->
                                if not released.Task.IsCompleted then
                                    for key in keys do
                                        reservations.Remove key |> ignore

                                    released.SetResult())
                    }

                acquired lease
            | first :: rest -> conflict first rest)

    let tryReserve keys =
        attempt keys false Ok (fun _ _ -> Error conflictingEdit)

    let reserve keys group (cancellation: CancellationToken) =
        task {
            let mutable settled = ValueNone

            while settled.IsNone do
                cancellation.ThrowIfCancellationRequested()

                match
                    attempt keys group Acquired (fun (isGroup, released) rest ->
                        if group || isGroup || List.exists fst rest then
                            Refused conflictingEdit
                        else
                            Wait released.Task)
                with
                | Acquired lease -> settled <- ValueSome(Ok lease)
                | Refused reason -> settled <- ValueSome(Error reason)
                | Wait release ->
                    use linked =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopping.Token)

                    do! release.WaitAsync(linked.Token)
                    linked.Token.ThrowIfCancellationRequested()

            return settled.Value
        }

    let roots ids =
        ids
        |> List.map (fun id -> store.Session id |> Option.map _.root |> Option.defaultValue id |> Choice1Of2)
        |> List.distinct

    let requests = AsyncResourceGate(stopping.Token)
    let settingsChanges = AsyncResourceGate(stopping.Token)

    let publishSession id =
        transport.Order(fun () ->
            agent.Value.ObserveSession id
            |> Option.iter (fun observed ->
                Presentation.session (observationContext observed) observed presentation
                |> publishPresentation))

    let changeConfiguration read =
        Galatea.Sync.withLock configurationGate (fun () ->
            let outcome = read ()
            let allowed = configuration.AllowUnsandboxed()

            if allowed <> syncedUnsandboxed then
                let changed = agent.Value.SyncRootTools id
                syncedUnsandboxed <- allowed
                changed |> List.iter publishSession

            outcome)

    let close =
        lazy
            (task {
                let failures = ResizeArray<exn>()

                let join (work: unit -> Task) =
                    task {
                        try
                            do! work ()
                        // boundary: Join every owned resource even if a shutdown phase fails.
                        with failure ->
                            failures.Add failure
                    }

                try
                    let draining = requests.Close()
                    do! join stopping.CancelAsync
                    do! join (fun () -> draining)
                    do! join settingsChanges.Close
                    do! join agent.Value.ShutdownAsync

                    match failures.Count with
                    | 0 -> ()
                    | 1 -> ExceptionDispatchInfo.Throw failures[0]
                    | _ -> raise (AggregateException failures)
                finally
                    stopping.Dispose()
            }
            :> Task)

    member private _.OnEvent event =
        let publish event =
            transport.Publish(ServerFrame.Event event)

        match event with
        | Event.GroupUpdated(id, members) ->
            transport.Order(fun () ->
                members |> List.iter publishSession
                groupSnapshot id |> Option.iter (HostEvent.GroupUpdated >> publish))
        | Event.GroupDeleted(GroupId id, members) ->
            transport.Order(fun () ->
                members |> List.iter publishSession
                publish (HostEvent.GroupDeleted id))
        | Event.GroupMessage row ->
            let message = GroupProjection.wireMessage row
            transport.Order(fun () -> publish (HostEvent.GroupMessage message))
        | event ->
            match Presentation.sessionOf event with
            | ValueNone -> ()
            | ValueSome(struct (id, observe)) ->
                transport.Order(fun () ->
                    let observed = if observe then agent.Value.ObserveSession id else None

                    let facts = observed |> Option.map observationContext |> Option.defaultValue context

                    Presentation.event facts (fileLength id) event observed presentation
                    |> publishPresentation

                    facts.group
                    |> Option.bind groupSnapshot
                    |> Option.iter (HostEvent.GroupUpdated >> publish))

    member _.UseRequest(cancellation, action) = requests.Use(cancellation, action)

    member _.Host: Host = agent.Value

    member _.Store = store

    member _.AvailableModels(provider, cancellation) =
        let definition =
            match provider with
            | None ->
                Some(
                    ProviderDefinition.ChatGpt(
                        ProviderKind.ChatGpt.defaultBaseUrl,
                        AgentDirectory.chatGptAuthPath directory
                    )
                )
            | Some name -> configuration.Current.providers.TryFind name

        match definition with
        | Some item -> services.availableModels item cancellation
        | None -> Task.FromResult(Error "Choose a configured provider.")

    member _.Configuration = configuration

    member _.Directory = directory

    member _.ValidateWorkdir(path: string) =
        result {
            let! denied, tempRoot = privatePaths hostConfig.home
            do! PathPolicy.validateWorkdir denied tempRoot path
        }

    member _.ValidateExtraDirs(extras: ExtraDir list) =
        result {
            do! ExtraDir.validatePaths extras

            if not extras.IsEmpty then
                let! root = WorktreeHost.root directory
                let! denied, tempRoot = privatePaths hostConfig.home

                for extra in extras do
                    do!
                        check
                            (extraDirAvailable extra)
                            $"Extra directory '{extra.path}' no longer resolves to its bound directory."

                    do! PathPolicy.validateExtra denied directory (Some root) tempRoot extra.path
        }

    member this.NormalizeExtraDirs(requested: ExtraDirDto list) =
        result {
            do!
                check
                    (requested.Length <= ClientLimits.maxExtraDirs)
                    $"A Session can mount at most {ClientLimits.maxExtraDirs} extra directories."

            let! extras =
                requested
                |> traverse (fun requested ->
                    result {
                        let requestedPath = requested.path
                        let spelling = requestedPath.value
                        let! path = HostFilePath.resolveRealPath spelling

                        do!
                            check
                                (Directory.Exists spelling && Directory.Exists path)
                                $"Extra directory '{spelling}' must be an existing directory."

                        let! _ = AbsolutePath.tryCreate path

                        return
                            {
                                path = path
                                access =
                                    match requested.access with
                                    | SnapshotAccess.ReadOnly -> WorkspaceAccess.ReadOnly
                                    | SnapshotAccess.ReadWrite -> WorkspaceAccess.ReadWrite
                            }
                    })

            do! this.ValidateExtraDirs extras
            return extras
        }

    member _.Context = context

    member _.TrySealIfDrained(seal) = not (agent.Value.Busy()) && seal ()

    member _.WorktreeRequest(request: WorktreeRequest, cancellation: CancellationToken) =
        let owner (wt: WorktreeRecord) =
            wt.ownerSession |> Option.bind store.Session

        let snapshot cancellation (wt: WorktreeRecord) =
            task {
                let! status, ahead = WorktreeHost.inspectWorktree directory wt cancellation
                cancellation.ThrowIfCancellationRequested()

                return
                    {
                        id = wt.id
                        owner_session = wt.ownerSession |> Option.map BackendProjection.sessionText
                        owner_title = owner wt |> Option.bind _.title
                        repo_root = wt.repoRoot
                        path = wt.path
                        base_commit = wt.baseCommit
                        state = BackendProjection.worktreeState wt.state
                        status = status
                        ahead_commits = ahead
                        borrowers = store.OpenWorktreeBorrowerCount wt.id
                        diff_summary = wt.diffSummary
                        created_at = wt.createdAt.ToUnixTimeMilliseconds()
                        updated_at = wt.updatedAt.ToUnixTimeMilliseconds()
                    }
            }

        task {
            match request with
            | WorktreeRequest.List cursor ->
                let after =
                    match cursor with
                    | None -> Ok None
                    | Some value ->
                        match value.Split(':', 2) with
                        | [| at; id |] when id <> "" ->
                            match Int64.TryParse(at, CultureInfo.InvariantCulture) with
                            | true, timestamp -> Ok(Some(timestamp, id))
                            | _ -> Error "Invalid worktree cursor."
                        | _ -> Error "Invalid worktree cursor."

                match after with
                | Error reason -> return Error reason
                | Ok after ->
                    let size = 50
                    let page = store.WorktreePage(after, size + 1)
                    let rows = ResizeArray<WorktreeSnapshot>()
                    let mutable bytes = 0
                    use candidates = (page :> seq<_>).GetEnumerator()

                    while rows.Count < size
                          && bytes <= ClientLimits.maxReplyUtf8Bytes
                          && candidates.MoveNext() do
                        let! row = snapshot cancellation candidates.Current

                        let row =
                            { row with
                                diff_summary = row.diff_summary |> Option.map (UnicodeText.prefixUtf8Bytes 512L)
                            }

                        bytes <- bytes + (JsonCodec.encodeToBytes ProtocolCodecs.worktreeSnapshot row).Length + 1

                        if bytes <= ClientLimits.maxReplyUtf8Bytes then
                            rows.Add row

                    if rows.Count = 0 && not page.IsEmpty then
                        return Error "Worktree metadata exceeds the reply size limit."
                    else
                        let next =
                            if rows.Count = page.Length then
                                None
                            else
                                let last = rows[rows.Count - 1]
                                Some $"%d{last.updated_at}:%s{last.id}"

                        return Ok(WorktreeReply.Listed(List.ofSeq rows, next))
            | WorktreeRequest.Apply(id, targetDir, reclaim) ->
                match! agent.Value.ApplyWorktree(id.value, targetDir.value, reclaim, cancellation) with
                | Error reason -> return Error reason
                | Ok(wt, stat) ->
                    let! row = snapshot stopping.Token wt
                    return Ok(WorktreeReply.Applied(row, targetDir.value, stat))
            | WorktreeRequest.Reclaim id ->
                match! agent.Value.ReclaimWorktree(id.value, cancellation) with
                | Error reason -> return Error reason
                | Ok wt ->
                    let! row = snapshot cancellation wt
                    return Ok(WorktreeReply.Reclaimed row)
            | WorktreeRequest.Prune allSealed ->
                let reclaimed = ResizeArray<string>()
                let skipped = ResizeArray<string>()

                let failed = ResizeArray<WorktreePruneFailure>()

                for wt in store.ListWorktrees() do
                    if wt.state = WorktreeState.Sealed || wt.state = WorktreeState.ReclaimPending then
                        let! status, _ = WorktreeHost.inspectWorktree directory wt cancellation
                        cancellation.ThrowIfCancellationRequested()

                        let eligible =
                            match status with
                            | status when WorktreeHost.safeToPrune status -> true
                            | WorktreeStatus.Dirty
                            | WorktreeStatus.Unmerged -> allSealed
                            | _ -> false

                        if
                            eligible
                            && store.OpenWorktreeBorrowerCount wt.id = 0
                            && not (owner wt |> Option.exists (fun s -> not s.closed))
                        then
                            let mutable refused = false

                            let guard =
                                if allSealed then
                                    None
                                else
                                    Some(WorktreeHost.verifyPrunable directory)

                            match!
                                agent.Value.ReclaimWorktree(
                                    wt.id,
                                    cancellation,
                                    ?verify = guard,
                                    onRefused = (fun () -> refused <- true)
                                )
                            with
                            | Ok _ -> reclaimed.Add wt.id
                            | Error _ when refused -> skipped.Add wt.id
                            | Error reason -> failed.Add { worktree_id = wt.id; reason = reason }
                        else
                            skipped.Add wt.id

                return Ok(WorktreeReply.Pruned(List.ofSeq reclaimed, List.ofSeq skipped, List.ofSeq failed))
        }

    member _.GroupPresetRequest request =
        Galatea.Sync.withLock profileGate (fun () ->
            GroupPresets.request configuration.Bindings.Read directory store request)

    member _.GetProfile name =
        Galatea.Sync.withLock profileGate (fun () -> Profiles.get directory name)

    member _.ProfileRequest request =
        Galatea.Sync.withLock profileGate (fun () ->
            match request with
            | ProfileRequest.List -> Profiles.list directory |> Result.map ProfileReply.Listed
            | ProfileRequest.Get name -> Profiles.getNamed directory name |> Result.map ProfileReply.Found
            | ProfileRequest.Save profile -> Profiles.save directory profile |> Result.map ProfileReply.Saved
            | ProfileRequest.Delete name -> Profiles.delete directory name |> Result.map ProfileReply.Deleted)

    member _.Answer(task, approval) =
        match approval with
        | Approval.Reply text -> agent.Value.Respond(task, text)
        | Approval.Always rules ->
            changeConfiguration (fun () ->
                agent.Value.Answer(
                    task,
                    true,
                    beforeApprove = (fun () -> configuration.AllowAlways rules |> Result.mapError _.text)
                ))
        | Approval.Once -> agent.Value.Answer(task, true)
        | Approval.Deny -> agent.Value.Answer(task, false)

    member _.RootToolNames =
        currentTools () |> ToolSet.rootCatalog directory false |> ToolSet.rootNames

    member _.ToolCatalog(session: Session) =
        ToolSet.catalog (agent.Value.SessionAdapters session)
        |> excludeTools (agent.Value.UnavailableBuiltInTools session)

    member this.DraftToolCatalog(profile) =
        result {
            let! role = traverseOption (fun name -> this.GetProfile name) profile
            let snapshot = currentTools ()

            let catalog =
                ToolSet.rootCatalog directory (configuration.AllowUnsandboxed()) snapshot

            let names = ToolSet.rootNames catalog
            let unavailable = agent.Value.UnavailableBuiltInTools()

            let selected =
                role
                |> Option.bind _.tools
                |> Option.map Set.ofList
                |> Option.defaultValue names
                |> excludeNames unavailable

            return excludeTools unavailable catalog, selected
        }

    member _.Notices =
        [
            yield! recoveryNotices
            if configuration.Current.model.IsNone then
                yield SettingsSnapshot.noModelNotice
            yield! configuration.EffortNotices()
            yield! services.tools.notices
        ]

    member _.ChangeSessionsAsync(ids, write, ?duringCheckout, ?cancellation) =
        task {
            match! reserve (roots ids) false (defaultArg cancellation stopping.Token) with
            | Error reason -> return! defaultArg duringCheckout (Error >> Task.FromResult) reason
            | Ok lease ->
                use _lease = lease
                return! write ()
        }

    member this.ChangeSessions(ids, write, ?duringCheckout, ?cancellation) =
        this.ChangeSessionsAsync(
            ids,
            (write >> Task.FromResult),
            ?duringCheckout = (duringCheckout |> Option.map (fun onBusy -> onBusy >> Task.FromResult)),
            ?cancellation = cancellation
        )

    member _.CreateWorktreeRoot(id, path, cancellation: CancellationToken, create) =
        let finish (wt: WorktreeRef) (ct: CancellationToken) =
            let rollback () =
                task {
                    try
                        match store.GetWorktree wt.id with
                        | Some row when row.ownerSession.IsNone && row.state <> WorktreeState.Reclaimed ->
                            let! result = hostConfig.worktrees.discard wt
                            return result |> Result.mapError (fun reason -> reason, box reason)
                        | _ -> return Ok()
                    // boundary: Keep cleanup diagnostics alongside the original create outcome.
                    with cleanup ->
                        return Error(cleanup.Message, box cleanup)
                }

            task {
                let! created =
                    task {
                        try
                            ct.ThrowIfCancellationRequested()
                            return create (Workspace.Worktree(wt, WorkspaceAccess.ReadWrite))
                        // boundary: Complete rollback before rethrowing the original creation failure.
                        with failure ->
                            match! rollback () with
                            | Ok() -> ()
                            | Error(_, cleanup) -> failure.Data["Worktree cleanup"] <- cleanup

                            ExceptionDispatchInfo.Throw failure
                            return Unchecked.defaultof<_>
                    }

                match created with
                | Ok _ -> return created
                | Error reason ->
                    match! rollback () with
                    | Ok() -> return created
                    | Error(cleanup, _) -> return Error(reason + " Worktree cleanup failed: " + cleanup)
            }

        agent.Value.WithWorktreeCheckout(id, path, cancellation, finish)

    member _.GroupRequest(id, command, prepareMember, cancellation: CancellationToken) =
        let existing specs =
            specs
            |> List.choose (function
                | GroupMemberSpec.ExistingSession(id, _, _) -> Some(SessionId id)
                | _ -> None)
            |> roots

        let acquires =
            List.exists (function
                | GroupMemberSpec.InlineAgent spec -> spec.workspace.kind = GroupWorkspace.Worktree
                | _ -> false)

        let discard = WorktreeHost.discardUnclaimedAsync directory store

        let reserved keys group run =
            task {
                match! reserve (List.distinct keys) group cancellation with
                | Error reason -> return Error reason
                | Ok lease ->
                    use _lease = lease

                    use linked =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopping.Token)

                    return! run linked.Token
            }

        let create (title, specs) =
            reserved
                (existing specs)
                (acquires specs)
                (GroupCommands.create agent.Value agent.Value.AcquireWorktree discard prepareMember title specs)

        let immediate action =
            cancellation.ThrowIfCancellationRequested()
            action ()

        task {
            match command with
            | GroupRequest.CreateFromPreset(name, workdir) ->
                match Galatea.Sync.withLock profileGate (fun () -> GroupPresets.expand directory name workdir) with
                | Error reason -> return Error reason
                | Ok roster -> return! create roster
            | GroupRequest.Create(title, specs) -> return! create (title, specs)
            | GroupRequest.Subscribe target -> return this.SubscribeGroup target |> Result.map GroupReply.Subscribed
            | GroupRequest.Edit(id, edit) ->
                let group = GroupId id

                let members =
                    store.GetGroup group
                    |> Option.map (fun row -> row.members |> List.map _.sessionId)
                    |> Option.defaultValue []

                return!
                    reserved
                        (Choice2Of2 group :: (roots members @ existing edit.additions))
                        (acquires edit.additions)
                        (GroupCommands.edit agent.Value store agent.Value.AcquireWorktree discard prepareMember id edit)
            | GroupRequest.Delete id ->
                return!
                    reserved [ Choice2Of2(GroupId id) ] false (fun _ ->
                        agent.Value.DeleteGroup(GroupId id)
                        |> Result.map (fun () -> GroupReply.Deleted id)
                        |> Task.FromResult)
            | GroupRequest.List(query, cursor) -> return immediate (fun () -> Ok(GroupListing.page store query cursor))
            | GroupRequest.Post(group, content, dispatch) ->
                return immediate (fun () -> GroupCommands.post agent.Value id group content dispatch)
            | GroupRequest.Continue group ->
                return
                    immediate (fun () ->
                        agent.Value.ContinueGroup(GroupId group)
                        |> Result.map (fun () -> GroupReply.Continued group))
            | GroupRequest.History(group, after) -> return immediate (fun () -> GroupCommands.history store group after)
        }

    member _.SideQuestion(id, question, cancellation) =
        let session = SessionId id

        match tryReserve (roots [ session ]) with
        | Ok lease ->
            use _lease = lease

            match store.Session session with
            | None -> Task.FromResult(Error "Session is unavailable.")
            | Some _ -> agent.Value.SideQuestion(session, question, cancellation)
        | Error reason -> Task.FromResult(Error reason)

    member private _.ReloadTools(mounts, cancellation) =
        task {
            match! services.tools.reload agent.Value mounts cancellation with
            | Error reason -> return Error reason
            | Ok(notices, sessions) ->
                transport.Publish(ServerFrame.Event HostEvent.ToolCatalogChanged)

                for id in sessions do
                    publishSession id

                return Ok notices
        }

    member _.RefreshConfiguration() =
        changeConfiguration configuration.Reload

    member _.GetSettings workdir =
        changeConfiguration (fun () -> configuration.Get(workdir, services.tools.loadedMcp ()))

    member private _.ChangeSettings(cancellation, refuse, action) =
        task {
            try
                return! settingsChanges.Run(cancellation, action)
            with :? OperationCanceledException when stopping.IsCancellationRequested ->
                return Error(refuse "The host is stopping.")
        }

    member this.UpdateSettings(expected, edits, cancellation) =
        this.ChangeSettings(
            cancellation,
            SettingsWriteError.Refused,
            fun token ->
                task {
                    match
                        changeConfiguration (fun () ->
                            configuration.Update(expected, edits, services.tools.loadedMcp ()))
                    with
                    | Ok _ when
                        edits
                        |> List.exists (function
                            | ConfigurationSection.Mcp _ -> true
                            | _ -> false)
                        ->
                        let! reloaded = this.ReloadTools(configuration.Current.mcp, token)

                        let notices =
                            match reloaded with
                            | Ok notices -> notices
                            | Error reason -> [ "MCP and Skills reload failed: " + reason ]

                        return
                            this.GetSettings None
                            |> Result.bind (fun latest -> configuration.WithReloadNotices(latest, notices))
                            |> Result.mapError SettingsWriteError.Refused
                    | outcome -> return outcome
                }
        )

    member this.ReloadSettings(cancellation) =
        this.ChangeSettings(
            cancellation,
            id,
            fun token ->
                task {
                    match this.RefreshConfiguration() with
                    | Error reason -> return Error reason
                    | Ok saved ->
                        match! this.ReloadTools(saved.mcp, token) with
                        | Error reason -> return Error reason
                        | Ok notices ->
                            return
                                this.GetSettings None
                                |> Result.bind (fun view -> configuration.WithReloadNotices(view, notices))
                }
        )

    member this.DeleteSession(target, force, ?cancellation) =
        let cancellation = defaultArg cancellation stopping.Token

        task {
            cancellation.ThrowIfCancellationRequested()
            stopping.Token.ThrowIfCancellationRequested()

            match this.Resolve target with
            | Error _ -> return Error DeleteSessionError.NotFound
            | Ok session ->
                match! reserve (roots [ session.id ]) false cancellation with
                | Error _ -> return Error DeleteSessionError.Stopping
                | Ok lease ->
                    let group, deleting =
                        use _lease = lease
                        cancellation.ThrowIfCancellationRequested()
                        stopping.Token.ThrowIfCancellationRequested()
                        let group = store.GroupOf session.id
                        group, agent.Value.Delete(session.id, force)

                    let! result = deleting

                    return
                        result
                        |> Result.map (fun deleted ->
                            transport.Order(fun () ->
                                group |> Option.iter (fun group -> this.OnEvent(Event.GroupUpdated(group, [])))

                                publishPresentation (
                                    deleted
                                    |> List.map (
                                        BackendProjection.sessionText >> HostEvent.SessionRemoved >> ServerFrame.Event
                                    ),
                                    Presentation.removeSessions deleted presentation
                                ))

                            session.id, deleted.Length)
        }

    member _.PublishSession id = publishSession id

    member _.ReadDetail(id, ?liveInstructions) =
        transport.ReadDetail(fun () ->
            agent.Value.ObserveSession(id, liveInstructions = defaultArg liveInstructions true)
            |> Option.map observedDetail)

    member this.SubscribeSession request target =
        let resolved =
            match request with
            | Request.Subscribe _ -> target |> Option.map (this.SubscriptionTarget >> BackendProjection.sessionText)
            | _ -> target

        let detail =
            resolved
            |> Option.bind (fun id -> agent.Value.ObserveSession(SessionId id))
            |> Option.map observedDetail

        resolved, detail

    member _.SubscribeGroup target =
        target
        |> traverseOption (GroupId >> groupSnapshot >> ofOption "Group is unavailable.")

    member this.ContinueDetail(workdir, cancellation) =
        result {
            let! id =
                store.LatestStandaloneRoot(SessionDetail.matchesContinuationDirectory workdir, cancellation)
                |> ofOption ("No open Session in " + workdir + " to continue.")

            return!
                this.ReadDetail(id, liveInstructions = false)
                |> SessionDetail.verifyContinuation workdir
        }

    /// Page size is a host-side bound. Tests lower it to exercise continuation.
    member _.SessionPage(query: SessionsQuery, ?pageSize: int) =
        let query = SessionsQuery.normalize query
        let stepping = agent.Value.SteppingSessions

        let accepts state =
            not query.attention_only
            || BackendProjection.runState state = SessionRunState.Waiting

        result {
            let! cursor = traverseOption Listing.parseCursor query.cursor

            let rows, count =
                store.ListingPage(stepping, query.include_ended, accepts, query.query, cursor, defaultArg pageSize 30)

            return Listing.finish (listingEntries stepping rows, count)
        }

    member _.HostStatus(cursor, pageSize, cancellation) =
        result {
            let keys = JsonCodec.list JsonCodec.string

            let! root, firstSession, firstTask =
                match cursor with
                | None -> Ok("", "", None)
                | Some token ->
                    match JsonCodec.decodeText keys token with
                    | Ok [ root; session ] -> Ok(root, session, None)
                    | Ok [ root; session; task ] -> Ok(root, session, Some task)
                    | _ -> Error "Host status cursor is invalid."

            let size = defaultArg pageSize 1024
            do! check (size >= 1 && size <= 1024) "Host status page size is outside the allowed range."
            let now = DateTimeOffset.UtcNow
            let started, running, pending, limit = agent.Value.RuntimeMetrics()

            let elapsed (since: DateTimeOffset) =
                max 0L (int64 (now - since).TotalMilliseconds)

            let length file =
                BackendFiles.observedLength (Path.Combine(store.Directory, file))

            let sessionsBytes =
                if cursor.IsNone then
                    SessionTemp.ownedRoot directory
                    |> Result.bind (fun root ->
                        BackendFiles.treeLength
                            (Path.Combine(store.Directory, "sessions") :: Option.toList root)
                            cancellation)
                    |> Result.toOption
                else
                    None

            let display = UnicodeText.prefixUtf8Bytes (int64 SessionSummary.maxDisplayBytes)

            let chunks =
                store.StatusSessions(root, firstSession, firstTask, size)
                |> List.collect (fun ((session, activity, active, waiting), tasks) ->
                    let sessionId = session.id
                    let id = BackendProjection.sessionText sessionId
                    let stepping = agent.Value.IsStepping sessionId
                    let steps, failures = agent.Value.SessionMetrics sessionId

                    let header =
                        {
                            session = id
                            selector = defaultArg session.selector id
                            parent = session.parent |> Option.map BackendProjection.sessionText
                            title = session.title |> Option.map display
                            workdir = display (defaultArg session.settings.directory "")
                            model = display session.settings.model
                            state =
                                SessionState.fromActivity session.closed (stepping || active) (Option.toList waiting)
                                |> BackendProjection.runState
                            stepping = stepping
                            turn_steps = steps
                            consecutive_tool_failures = failures
                            tokens_charged = Usage.spent session.spent
                            budget_limit = session.budget
                            last_activity = activity
                            tasks = []
                        }

                    let project (taskId, name, state, startedAt) =
                        {
                            task_id = taskId
                            name = display name
                            state =
                                match state with
                                | ActiveTaskState.Pending
                                | ActiveTaskState.Approved -> HostTaskState.Pending
                                | ActiveTaskState.Running -> HostTaskState.Running
                                | ActiveTaskState.WaitingForPermission _ -> HostTaskState.WaitingForPermission
                                | ActiveTaskState.WaitingForAnswer -> HostTaskState.WaitingForAnswer
                            elapsed_ms = startedAt |> Option.map elapsed
                        }

                    match tasks with
                    | [] -> [ header, None ]
                    | tasks -> tasks |> List.map (fun task -> header, Some(project task)))
                |> List.toArray

            let counters =
                {
                    instance = transport.Instance
                    pid = Environment.ProcessId
                    uptime_ms = elapsed started
                    connected_clients = transport.Clients
                    db_bytes = length "galatea.sqlite"
                    wal_bytes = length "galatea.sqlite-wal"
                    sessions_dir_bytes = sessionsBytes
                    leaf_tasks_running = running
                    leaf_tasks_pending = pending
                    leaf_tasks_limit = limit
                    sessions = []
                    cursor = None
                }

            let page count =
                let cursor =
                    if count = chunks.Length then
                        None
                    else
                        let session, task = chunks[count]

                        let remainingTask =
                            if count > 0 && (fst chunks[count - 1]).session = session.session then
                                task |> Option.map _.task_id |> Option.toList
                            else
                                []

                        Some(
                            JsonCodec.encodeToString
                                keys
                                (defaultArg session.parent session.session :: session.session :: remainingTask)
                        )

                let sessions =
                    chunks
                    |> Seq.take count
                    |> Seq.groupBy (fun (session, _) -> session.session)
                    |> Seq.map (fun (_, rows) ->
                        let header, _ = Seq.head rows

                        { header with
                            tasks = rows |> Seq.choose snd |> Seq.toList
                        })
                    |> Seq.toList

                { counters with
                    sessions = sessions
                    cursor = cursor
                }

            let fits status =
                (JsonCodec.encodeToMemory ProtocolCodecs.hostStatusSnapshot status).Length
                <= ClientLimits.maxReplyUtf8Bytes

            let count = min size chunks.Length
            let full = page count

            if fits full then
                return full
            else
                let rec fit low high best =
                    if low > high then
                        best
                    else
                        let mid = low + (high - low) / 2
                        let candidate = page mid

                        if fits candidate then
                            fit (mid + 1) high (Some candidate)
                        else
                            fit low (mid - 1) best

                return! fit 1 (count - 1) None |> ofOption "Host status row exceeds the reply limit."
        }

    member this.ConversationPage(session, query) =
        BackendProjection.readPage historyCursorTag store this.Context (fileLength session) session query

    member _.RootInstructionLength(settings, activated) =
        agent.Value.NewRootTools(settings, activated)
        |> List.map _.name
        |> Set.ofList
        |> InstructionKey.create settings
        |> instructions
        |> String.length

    member _.SubscriptionTarget(text: string) =
        match store.Session(SessionId text) with
        | Some session -> session.id
        | None -> SessionId(SessionTarget.fromName text)

    member _.Resolve(text: string) =
        store.Session(SessionId text) |> ofOption "Session is unavailable."

    member private _.Start() = agent.Force() |> ignore

    static member Open(directory, configuration, store: Store, transport, services, cancellation) =
        task {
            let! worktreeNotices =
                StartupRecovery.run store DateTimeOffset.UtcNow (fun () ->
                    WorktreeHost.reconcileStartup directory store cancellation)

            let notices =
                worktreeNotices @ SessionTemp.sweep directory store.IsOpen cancellation

            cancellation.ThrowIfCancellationRequested()
            let stopping = CancellationTokenSource.CreateLinkedTokenSource cancellation

            try
                let service =
                    new AgentService(directory, configuration, store, transport, services, notices, stopping)

                service.Start()
                return service
            // boundary: Host.Start drains its workers if scheduling fails before the service is returned.
            with failure ->
                stopping.Dispose()
                ExceptionDispatchInfo.Throw failure
                return raise failure
        }

    interface IDisposable with
        member _.Dispose() = close.Value.GetAwaiter().GetResult()

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(close.Value)
