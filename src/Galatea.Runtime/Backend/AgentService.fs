namespace Galatea.App.Backend

open System
open System.IO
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

/// Owns the core host and presentation state for one transport. The service gate orders observations.
/// The publication owner pairs each prepared presentation with its notifications.
type internal AgentService
    private
    (
        directory: string,
        configuration: ClientSettings.State,
        store: Store,
        transport: ClientTransport,
        services: Services,
        shutdownDrainWait: TimeSpan option
    ) as this =
    let ready =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let model = services.model ModelThinking.Configured
    let instance = transport.Instance
    let gate = obj ()
    let profileGate = obj ()

    let mutable presentation = Presentation.empty
    // Creation and fork can still roll back after inserting their root row.
    let provisionalRoots = System.Collections.Generic.HashSet<SessionId>()

    let catalog adapters =
        [
            for tool in adapters do
                tool.spec.name, (tool.spec, tool.source.Label)
            for spec in Host.BuiltInTools do
                spec.name, (spec, "Galatea")
        ]
        |> Map.ofList

    let toolNames catalog = catalog |> Map.keys |> Set.ofSeq

    let excludeTools unavailable catalog =
        (catalog, unavailable)
        ||> List.fold (fun catalog name -> Map.remove name catalog)

    let excludeNames unavailable names =
        (names, unavailable) ||> List.fold (fun names name -> Set.remove name names)

    let draftAdapters (snapshot: ToolSnapshot) =
        let caps =
            {
                isChild = false
                mode = PermissionMode.Ask
                workspace = Workspace.Dir(directory, WorkspaceAccess.ReadWrite)
                allowUnsandboxed = configuration.Current.permissions.allowUnsandboxed
            }

        (snapshot.shell |> Option.map (fun shell -> shell caps) |> Option.toList)
        @ snapshot.adapters

    let buildCatalog snapshot =
        let root = catalog (draftAdapters snapshot)
        snapshot, root, toolNames root |> Set.remove "tool_search"

    let mutable available = buildCatalog services.toolSnapshot

    let currentTools () =
        let snapshot, _, _ = Volatile.Read(&available)
        snapshot

    let stateOf (agent: Host) id =
        agent.State id |> Option.defaultValue SessionState.Idle

    let observeSession (agent: Host) liveInstructions id =
        agent.ObserveSession(id, liveInstructions = liveInstructions)
        |> Option.map (fun observed ->
            let summary = observed.summary

            {
                summary = summary
                estimatedTokens = observed.estimatedTokens
                state = Loop.sessionState summary.session summary.unfinishedTasks observed.stepping
                stepping = observed.stepping
            })

    let fileLength id =
        let folder = store.SessionDirectory id
        fun (FileRef relative) -> BackendFiles.length (Path.Combine(folder, relative))

    let mutable revision = 0L

    let stamp (detail: SessionDetail) =
        revision <- revision + 1L
        { detail with revision = revision }

    let publishPresentation (notifications, next) =
        let mutable presented = next.presented

        let notifications =
            notifications
            |> List.map (function
                | ServerFrame.Event(HostEvent.Session detail) ->
                    let id = SessionId detail.session
                    let detail = stamp detail
                    presented <- presented.Add(id, (detail, snd presented[id]))
                    ServerFrame.Event(HostEvent.Session detail)
                | frame -> frame)

        let next = { next with presented = presented }

        transport.PublishPrepared(fun () ->
            Volatile.Write(&presentation, next)
            notifications)

    let modelProfile = Config.sessionModel >> Result.toOption >> Option.flatten

    let contextWindow settings =
        modelProfile settings
        |> Option.map _.contextWindow
        |> Option.defaultValue ModelWindows.fallback

    let reservedOutput settings =
        modelProfile settings
        |> Option.map _.maxOutputTokens
        |> Option.defaultValue ModelWindows.defaultOutput

    let classify =
        let review = AutoClassifier.ofModel model

        let reviewWithoutThinking =
            AutoClassifier.ofModel (services.model ModelThinking.Suppressed)

        fun (request: ClassifyRequest) cancellation ->
            match
                configuration.Current.classifierModel
                |> traverseOption (Config.refreshWindow configuration.LookupWindow)
            with
            | Error reason -> Task.FromResult(Error reason)
            | Ok(Some classifier) ->
                let binding =
                    { request.settings with
                        providerProfile = Config.snapshotModel (Some classifier)
                        model = classifier.model
                        effort = classifier.reasoningEffort
                    }

                review { request with settings = binding } cancellation
            | Ok None when request.settings.providerProfile.IsSome ->
                reviewWithoutThinking
                    { request with
                        settings = { request.settings with effort = None }
                    }
                    cancellation
            | Ok None -> Task.FromResult(Error "No classifier model is configured for this Session.")

    let instructions (settings: Settings) tools =
        let prompt = AgentInstructions.build directory settings tools

        if settings.rawPrompt then
            prompt
        else
            AgentInstructions.forMode settings.mode prompt

    let resolveSpawn (request: SpawnRequest) =
        result {
            let parent = request.parent
            let! profile = traverseOption (Profiles.get directory) request.profile

            let choose value field =
                value |> Option.orElseWith (fun () -> profile |> Option.bind field)

            let effort =
                request.effort
                |> Option.orElseWith (fun () -> profile |> Option.bind _.reasoning_effort |> Option.map Some)

            let! fallback = Config.sessionModel parent

            let! selected =
                Config.selectModel
                    configuration.LookupWindow
                    configuration.Current
                    fallback
                    (choose request.provider _.provider)
                    (choose request.model _.model)
                    effort

            return
                { parent with
                    providerProfile = Config.snapshotModel selected
                    model =
                        selected
                        |> Option.map _.model
                        |> Option.orElse (choose request.model _.model)
                        |> Option.defaultValue parent.model
                    effort =
                        match selected with
                        | Some binding -> binding.reasoningEffort
                        | None -> effort |> Option.defaultValue parent.effort
                    profile = request.profile |> Option.orElse parent.profile
                    rawPrompt =
                        profile
                        |> Option.map (fun p -> defaultArg p.raw_prompt false)
                        |> Option.defaultValue parent.rawPrompt
                    instructions =
                        request.instructions
                        |> Option.orElseWith (fun () -> profile |> Option.map _.system_prompt)
                        |> Option.orElseWith (fun () -> parent.instructions)
                    tools =
                        request.tools
                        |> Option.orElseWith (fun () -> profile |> Option.bind _.tools |> Option.map Set.ofList)
                        |> Option.defaultValue parent.tools
                    mode =
                        profile
                        |> Option.bind _.permission_mode
                        |> Option.map PermissionModes.toCore
                        |> Option.defaultValue parent.mode
                }
        }

    let worktreeNotices = WorktreeHost.reconcileStartup directory store

    let canReadWorktree reader =
        let authorized =
            HostConfig.worktreeReader
                store
                (fun reader ->
                    let common = reader.settings.directory |> Option.bind WorktreeHost.tryGitCommonDir
                    fun tree -> common |> Option.exists (HostFilePath.samePath tree.repoRoot))
                reader

        fun tree -> authorized tree && Result.isOk (WorktreeHost.ownedPath directory tree.reference)

    let hostConfig =
        let snapshot = currentTools ()

        let defaults = HostConfig.defaults store model snapshot.adapters

        { defaults with
            retainedResult = SkillTool.loadedName
            retentionHeading = "Latest loaded Skills:"
            instructions = fun session offered -> instructions session.settings offered
            toolSnapshot = currentTools
            resolveSpawn = resolveSpawn
            resolveBindModel =
                fun settings request ->
                    result {
                        let! fallback = Config.sessionModel settings

                        let! selected =
                            Config.rebindModel
                                configuration.LookupWindow
                                configuration.Current
                                fallback
                                request.provider
                                request.model
                                request.effort

                        let! selected = selected |> ofOption "A configured provider is required."

                        return
                            { settings with
                                providerProfile = Config.snapshotModel (Some selected)
                                model = selected.model
                                effort = selected.reasoningEffort
                            }
                    }
            readableWakeTrees =
                Some(fun reader trees ct ->
                    task {
                        let! common =
                            match reader.settings.directory with
                            | Some path when trees |> List.exists (fun tree -> tree.ownerSession <> Some reader.id) ->
                                WorktreeHost.gitCommonDir path ct
                            | _ -> Task.FromResult None

                        return
                            trees
                            |> List.choose (fun tree ->
                                ct.ThrowIfCancellationRequested()

                                if
                                    (tree.ownerSession = Some reader.id
                                     || common |> Option.exists (HostFilePath.samePath tree.repoRoot))
                                    && Result.isOk (WorktreeHost.ownedPath directory tree.reference)
                                then
                                    Some tree.id
                                else
                                    None)
                            |> Set.ofList
                    })
            canReadWorktree = canReadWorktree
            discardWorktree = WorktreeHost.discardUnclaimed directory store
            acquireWorktree = WorktreeHost.acquireWorktree directory store defaults.maxActiveWorktrees
            applyWorktree = WorktreeHost.applyWorktree directory
            sealWorktree = WorktreeHost.sealWorktree directory
            reclaimWorktree = WorktreeHost.reclaimWorktree directory
            stop = services.stop
            onSessionCleared = services.fileTracker.ClearSession
            permissionScope =
                fun session scope ->
                    result {
                        let! workdir = traverseOption HostFilePath.resolveRealPath scope.directory
                        let! sessionDirectory = HostFilePath.resolveRealPath scope.sessionDirectory
                        let! home = HostFilePath.resolveRealPath scope.home

                        let! protectedPaths =
                            match workdir with
                            | Some path -> Sandbox.protectedPaths directory path
                            | None -> Ok [ directory ]

                        let readablePaths =
                            workdir
                            |> Option.bind (fun path ->
                                AgentInstructions.resolveMemoryDirectory directory path |> Result.toOption)
                            |> Option.toList

                        let! root = WorktreeHost.root directory

                        let canRead = canReadWorktree session

                        let! trees =
                            store.ListWorktrees()
                            |> List.filter (fun tree ->
                                (tree.state = WorktreeState.Active || tree.state = WorktreeState.Sealed)
                                && (canRead tree
                                    || session.settings.workspace =
                                        Workspace.Worktree(tree.reference, WorkspaceAccess.ReadOnly))
                                && HostFilePath.within root tree.path)
                            |> traverse (fun tree -> WorktreeHost.ownedPath directory tree.reference)

                        return
                            {
                                worktreeRoot = Some root
                                directory = workdir
                                sessionDirectory = sessionDirectory
                                readablePaths = readablePaths @ trees
                                home = home
                                protectedPaths = protectedPaths
                            }
                    }
            allowUnsandboxed = fun () -> configuration.Current.permissions.allowUnsandboxed
            rules = fun () -> configuration.Current.permissions.rules
            classifier = Some classify
            contextWindow = contextWindow
            reservedOutput = reservedOutput
            publish =
                fun event ->
                    ready.Task.GetAwaiter().GetResult()
                    this.OnEvent event
        }

    let agent =
        match shutdownDrainWait with
        | Some wait -> new Host(store, hostConfig, wait)
        | None -> new Host(store, hostConfig)

    let drainWait = defaultArg shutdownDrainWait ResourceCleanup.timeout

    /// The allow rules that would cover exactly one call of an adapter tool, as configuration text.
    let suggest adapters (session: Session, directory) name arguments =
        adapters session
        |> List.tryFind (fun t -> t.spec.name = name)
        |> Option.bind (fun adapter ->
            adapter.target
                {
                    directory = directory
                    sessionDirectory = store.SessionDirectory session.id
                }
                arguments
            |> Result.toOption
            |> Option.bind (fun target ->
                Permissions.suggest
                    {
                        tool = name
                        kind = adapter.kind
                        target = target
                    }))
        |> Option.map (List.map Permissions.format)

    let disposeAgent () =
        try
            (agent :> IDisposable).Dispose()
        finally
            while not (agent.WhenIdle(drainWait).GetAwaiter().GetResult()) do
                ()

    let rootNames (_, _, names) = names

    let context: ProjectionContext =
        {
            instance = instance
            group = None
            worktree = None
            // A display subject: the command or path exactly as the call wrote it.
            subject = fun _ arguments -> CallArguments.displaySubject arguments
            toolKind =
                fun name ->
                    if name = "shell" then
                        Some ToolKind.Shell
                    else
                        (currentTools ()).adapters
                        |> List.tryFind (fun t -> t.spec.name = name)
                        |> Option.map _.kind
            suggest = suggest agent.SessionAdapters
            // Compaction runs when the request plus the reserved output reaches the window, so clients
            // measure context against the input budget that remains.
            contextWindow = fun session -> contextWindow session.settings - reservedOutput session.settings
        }

    let observationContext (observed: Observed) =
        let session = observed.summary.session

        { context with
            group = store.GroupOf session.id
            worktree =
                Workspace.worktreeRef session.settings.workspace
                |> Option.bind (fun tree -> store.GetWorktree tree.id)
        }

    let groupSnapshot (row: GroupRecord) =
        let presented = (Volatile.Read(&presentation)).presented

        let facts =
            row.members
            |> List.map (fun member_ ->
                let sid = member_.sessionId

                let workspace =
                    store.Session sid
                    |> Option.map _.settings.workspace
                    |> Option.defaultValue Workspace.None

                member_,
                workspace,
                agent.State sid,
                agent.IsGroupTurnActive sid,
                presented.TryFind sid |> Option.bind (fst >> _.question))

        GroupProjection.snapshot row (agent.GroupPendingWakes row.id) facts

    let primaryHandle (session: Session) =
        CollaborationChecks.sessionHandle
            session.settings.profile
            session.selector
            (BackendProjection.sessionText session.id)


    let listingFacts stepping =
        let busy = agent.BusyWorktrees
        let tools = currentTools ()
        let unsandboxed = configuration.Current.permissions.allowUnsandboxed

        let adapters (summary: SessionSummaryRecord) (tree: WorktreeRecord option) =
            let session = summary.session

            let workspace =
                match session.settings.workspace with
                | Workspace.Worktree(wt, WorkspaceAccess.ReadWrite) when
                    busy |> Set.contains wt.id
                    || tree |> Option.forall (fun record -> record.state <> WorktreeState.Active)
                    ->
                    Workspace.Worktree(wt, WorkspaceAccess.ReadOnly)
                | workspace -> workspace

            let caps =
                ToolCatalog.Capabilities(session.settings, session.parent.IsSome, workspace, unsandboxed)

            ToolCatalog.SelectAdapters(tools, caps) |> Map.values |> Seq.toList

        List.map (fun ((summary: SessionSummaryRecord), group, tree) ->
            let active = Set.contains summary.session.id stepping
            let state = Loop.sessionState summary.session summary.unfinishedTasks active
            summary, group, tree, state, active, lazy (adapters summary tree))

    let listingRow ((summary: SessionSummaryRecord), group, tree, state, active, adapters: Lazy<ToolAdapter list>) =
        let context =
            { context with
                suggest = suggest (fun _ -> adapters.Value)
            }

        let question =
            summary.unfinishedTasks
            |> List.tryPick (BackendProjection.question context summary.session)

        let snapshot =
            BackendProjection.snapshotSummary
                instance
                group
                tree
                (context.contextWindow summary.session)
                question
                state
                active
                summary

        Listing.row snapshot state summary

    let publishedRows read idOf =
        lock gate (fun () -> read () |> List.filter (fun row -> not (provisionalRoots.Contains(idOf row))))

    let snapshotRows includeClosed =
        publishedRows (fun () -> store.ListingSummaries(defaultArg includeClosed true)) (fun (s, _, _) -> s.session.id)
        |> listingFacts agent.SteppingSessions
        |> List.map (fun ((summary, _, _, _, _, _) as facts) -> summary.session.id, listingRow facts)
        |> List.sortBy (fun (_, row) -> -row.lastActivity, row.snapshot.session)

    do
        try
            presentation <-
                { presentation with
                    presented =
                        snapshotRows (Some false)
                        |> List.map (fun (id, row) ->
                            id,
                            (row.snapshot,
                             {
                                 snapshot = SessionSummary.ofDetail row.snapshot
                                 priority = row.priority
                                 activity = UnicodeText.prefixUtf8Bytes 512L row.activity
                                 last_activity = row.lastActivity
                             }))
                        |> Map.ofList
                }
        // boundary: Release the Host if its initial presentation cannot be read.
        with _ ->
            ready.TrySetCanceled() |> ignore
            disposeAgent ()
            reraise ()

    // Reserve all affected roots together, including both ends of a fork.
    let reservations =
        Collections.Generic.Dictionary<Choice<SessionId, GroupId>, bool * TaskCompletionSource<unit>>()

    let reserve keys group waitForWrites =
        let rec enter () =
            let admission =
                lock reservations (fun () ->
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
                                    lock reservations (fun () ->
                                        for key in keys do
                                            reservations.Remove key |> ignore

                                        released.SetResult())
                            }

                        Ok(Choice1Of2 lease)
                    | _ when group || not waitForWrites || List.exists fst conflicts ->
                        Error "A conflicting Session or Group edit is in progress."
                    | (_, released) :: _ -> Ok(Choice2Of2 released.Task))

            match admission with
            | Error reason -> Error reason
            | Ok(Choice1Of2 lease) -> Ok lease
            | Ok(Choice2Of2 wait) ->
                wait.GetAwaiter().GetResult()
                enter ()

        enter ()

    let roots ids =
        ids
        |> List.map (fun id -> store.Session id |> Option.map _.root |> Option.defaultValue id |> Choice1Of2)
        |> List.distinct

    let stopping = new CancellationTokenSource()
    let requests = AsyncResourceGate(stopping.Token)
    let settingsChanges = AsyncResourceGate(stopping.Token)

    let publishSession id =
        lock gate (fun () ->
            (if provisionalRoots.Contains id then
                 None
             else
                 observeSession agent false id)
            |> Option.iter (fun observed ->
                Presentation.session (observationContext observed) observed presentation
                |> publishPresentation))

    let close =
        // Host disposal join background work that can need the shared pool.
        lazy
            Task.Factory.StartNew(
                Action(fun () ->
                    try
                        try
                            let draining = requests.Close()
                            stopping.Cancel()
                            draining.GetAwaiter().GetResult()
                            settingsChanges.Close().GetAwaiter().GetResult()
                        finally
                            disposeAgent ()
                    finally
                        stopping.Dispose()),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )

    member private _.OnEvent event =
        lock gate (fun () ->
            let updateMembers group current =
                let prior =
                    presentation.presented
                    |> Map.toList
                    |> List.choose (fun (sid, (snap, _)) -> if snap.group_id = Some group then Some sid else None)
                    |> Set.ofList

                let current = Set.ofList current

                Set.union (Set.difference prior current) (Set.difference current prior)
                |> Set.iter publishSession

            let publishGroup id =
                agent.GetGroup id
                |> Option.iter (fun row ->
                    transport.Publish(ServerFrame.Event(HostEvent.GroupUpdated(groupSnapshot row))))

            match event with
            | Event.GroupUpdated id ->
                match agent.GetGroup id with
                | Some row ->
                    updateMembers
                        (GroupProjection.groupKey id)
                        (List.map (fun (m: GroupMemberRecord) -> m.sessionId) row.members)

                    transport.Publish(ServerFrame.Event(HostEvent.GroupUpdated(groupSnapshot row)))
                | None -> ()
            | Event.GroupDeleted(GroupId id) ->
                updateMembers id []
                transport.Publish(ServerFrame.Event(HostEvent.GroupDeleted id))
            | Event.GroupMessage row ->
                let m = GroupProjection.wireMessage row
                transport.Publish(ServerFrame.Event(HostEvent.GroupMessage(m.group_id, m.session_id, m.handle, m)))
            | Event.GroupDelta(GroupId id, SessionId sid, handle, text) ->
                transport.Publish(ServerFrame.Event(HostEvent.GroupDelta(id, sid, handle, text)))
            | _ ->
                let id = Presentation.sessionOf event

                let observed =
                    if Presentation.observes event && not (provisionalRoots.Contains id) then
                        observeSession agent false id
                    else
                        None

                Presentation.event
                    (observed |> Option.map observationContext |> Option.defaultValue context)
                    (fileLength id)
                    event
                    observed
                    presentation
                |> publishPresentation

                if observed.IsSome then
                    agent.GroupOf id |> Option.iter publishGroup)

    member _.Compact(id, focus) =
        result {
            let! focus =
                traverseOption (RequestChecks.boundedText "$.focus" ClientLimits.maxFocusUtf8Bytes) focus

            return! agent.Compact(id, ?focus = focus)
        }

    member _.UseRequest(cancellation, action) = requests.Use(cancellation, action)

    member _.Host: Host = agent

    member _.Store = store

    member _.AvailableModels(provider, cancellation) =
        let definition =
            match provider with
            | None ->
                Some
                    {
                        kind = ProviderKind.ChatGpt
                        baseUrl = ProviderKind.ChatGpt.defaultBaseUrl
                        auth = ProviderAuth.ChatGptAuthFile(AgentDirectory.chatGptAuthPath directory)
                    }
            | Some name -> configuration.Current.providers.TryFind name

        match definition with
        | Some item -> services.availableModels item cancellation
        | None -> Task.FromResult(Error "Choose a configured provider.")

    member _.Configuration = configuration

    member _.Directory = directory

    member _.Context = context

    member _.PrimaryHandle session = primaryHandle session
    member _.AcquireWorktree id path ct = agent.AcquireWorktree id path ct

    member _.TrySealIfDrained(seal) = not (agent.Busy()) && seal ()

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
                        borrowers = agent.OpenWorktreeBorrowerCount wt.id
                        diff_summary = wt.diffSummary
                        created_at = wt.createdAt.ToUnixTimeMilliseconds()
                        updated_at = wt.updatedAt.ToUnixTimeMilliseconds()
                    }
            }

        task {
            match request with
            | WorktreeRequest.List(cursor, pageSize) ->
                let after =
                    match cursor with
                    | None -> Ok None
                    | Some value ->
                        match value.Split(':', 2) with
                        | [| at; id |] when id <> "" ->
                            match Int64.TryParse at with
                            | true, timestamp -> Ok(Some(timestamp, id))
                            | _ -> Error "Invalid worktree cursor."
                        | _ -> Error "Invalid worktree cursor."

                match after with
                | Error reason -> return Error reason
                | Ok after ->
                    let size = defaultArg pageSize 50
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
                match! agent.ApplyWorktree(id, targetDir, reclaim, cancellation) with
                | Error reason -> return Error reason
                | Ok(wt, stat) ->
                    let! row = snapshot CancellationToken.None wt
                    return Ok(WorktreeReply.Applied(row, targetDir, stat))
            | WorktreeRequest.Reclaim id ->
                match! agent.ReclaimWorktree(id, cancellation) with
                | Error reason -> return Error reason
                | Ok wt ->
                    let! row = snapshot cancellation wt
                    return Ok(WorktreeReply.Reclaimed row)
            | WorktreeRequest.Prune allSealed ->
                let reclaimed = ResizeArray<string>()
                let skipped = ResizeArray<string>()

                let failed = ResizeArray<WorktreePruneFailure>()

                for wt in agent.ListWorktrees() do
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
                            && agent.OpenWorktreeBorrowerCount wt.id = 0
                            && not (owner wt |> Option.exists (fun s -> not s.closed))
                        then
                            let mutable refused = false

                            let guard =
                                if allSealed then
                                    None
                                else
                                    Some(WorktreeHost.verifyPrunable directory)

                            match!
                                agent.ReclaimWorktree(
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
        lock profileGate (fun () -> GroupPresets.request directory agent store request)

    member _.GetProfile name =
        lock profileGate (fun () -> Profiles.get directory name)

    member _.ProfileRequest request =
        lock profileGate (fun () ->
            match request with
            | ProfileRequest.List -> Profiles.list directory |> Result.map ProfileReply.Listed
            | ProfileRequest.Get name -> Profiles.get directory name |> Result.map ProfileReply.Found
            | ProfileRequest.Save profile -> Profiles.save directory profile |> Result.map ProfileReply.Saved
            | ProfileRequest.Delete name -> Profiles.delete directory name |> Result.map ProfileReply.Deleted)

    member _.CancelSession(id, input) = agent.Interrupt(id, ?input = input)

    member _.Answer(task, approval) =
        match approval with
        | Approval.Reply text -> agent.Respond(task, text)
        | Approval.Always rules -> agent.Answer(task, true, beforeApprove = (fun () -> configuration.AllowAlways rules))
        | Approval.Once -> agent.Answer(task, true)
        | Approval.Deny -> agent.Answer(task, false)

    member _.RootToolNames = rootNames (Volatile.Read(&available))

    member _.ToolCatalog(session: Session) =
        catalog (agent.SessionAdapters session)
        |> excludeTools (agent.UnavailableBuiltInTools session)

    member this.DraftToolCatalog(profile) =
        result {
            let! role = traverseOption (fun name -> this.GetProfile name) profile
            let _, catalog, names = Volatile.Read(&available)
            let unavailable = agent.UnavailableBuiltInTools()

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
            yield! worktreeNotices
            if configuration.Current.model.IsNone then
                SettingsSnapshot.noModelNotice
            match services.liveTools with
            | Some tools -> yield! tools.notices
            | None -> yield! services.notices
        ]

    member _.CloseSession id = agent.Close id

    member _.ChangeSessions(ids, write, ?duringCheckout) =
        match reserve (roots ids) false true with
        | Error reason -> defaultArg duringCheckout Error reason
        | Ok lease ->
            use _lease = lease
            write ()

    member _.GroupRequest(id, command, prepareMember, cancellation: CancellationToken) =
        task {
            let request =
                match command with
                | GroupRequest.CreateFromPreset(name, workdir) ->
                    GroupPresets.get directory name
                    |> Result.map (fun preset ->
                        GroupRequest.Create(preset.title, List.map (GroupPreset.memberSpec workdir) preset.members))
                | _ -> Ok command

            match request |> Result.bind GroupRequest.validate with
            | Error reason -> return Error reason
            | Ok(GroupRequest.Subscribe target) ->
                return
                    lock gate (fun () ->
                        let snapshot =
                            target
                            |> traverseOption (fun id ->
                                agent.GetGroup(GroupId id)
                                |> ofOption "Group is unavailable."
                                |> Result.map groupSnapshot)

                        match transport with
                        | :? GroupSnapshotBoundary as boundary -> boundary.Captured command
                        | _ -> ()

                        snapshot |> Result.map GroupReply.Subscribed)
            | Ok request ->
                let existing specs =
                    specs
                    |> List.choose (function
                        | GroupMemberSpec.ExistingSession(id, _, _) -> Some(SessionId id)
                        | _ -> None)
                    |> roots

                let keys =
                    match request with
                    | GroupRequest.Create(_, specs) -> existing specs
                    | GroupRequest.Edit(id, edit) ->
                        let group = GroupId id

                        let members =
                            agent.GetGroup group
                            |> Option.map (fun row -> row.members |> List.map _.sessionId)
                            |> Option.defaultValue []

                        Choice2Of2 group :: (roots members @ existing edit.additions)
                    | GroupRequest.Delete id -> [ Choice2Of2(GroupId id) ]
                    | _ -> []

                let acquires =
                    match request with
                    | GroupRequest.Create(_, specs) -> specs
                    | GroupRequest.Edit(_, edit) -> edit.additions
                    | _ -> []
                    |> List.exists (function
                        | GroupMemberSpec.InlineAgent spec -> spec.workspace = GroupWorkspace.Worktree
                        | _ -> false)

                match reserve (List.distinct keys) acquires true with
                | Error reason -> return Error reason
                | Ok lease ->
                    use _lease = lease

                    use linked =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopping.Token)

                    return!
                        GroupCommands.request
                            agent
                            groupSnapshot
                            agent.AcquireWorktree
                            (WorktreeHost.discardUnclaimedAsync directory store)
                            prepareMember
                            id
                            request
                            linked.Token
        }

    member _.SideQuestion(id, question, cancellation) =
        let session = SessionId id

        let prepared =
            result {
                let! question =
                    RequestChecks.boundedText "$.question" ClientLimits.maxQuestionUtf8Bytes question

                return!
                    reserve (roots [ session ]) false false
                    |> Result.map (fun lease -> lease, question)
            }

        match prepared with
        | Ok(lease, value) ->
            use _lease = lease

            match store.Session session with
            | None -> Task.FromResult(Error "Session is unavailable.")
            | Some _ -> agent.SideQuestion(session, value, cancellation)
        | Error reason -> Task.FromResult(Error reason)

    member private this.PublishTools mounts retired snapshot replace =
        let next = buildCatalog snapshot
        let names = rootNames next

        let mutable sessions = []
        let prior = rootNames (Volatile.Read(&available))

        let drained =
            agent.ReplaceToolSnapshot(
                retired,
                fun () ->
                    sessions <- store.OpenRootSessions()
                    replace ()
                    Volatile.Write(&available, next)

                    let removed = Set.difference prior names
                    let added = Set.difference names prior

                    let change selected =
                        let kept = Set.difference selected removed

                        if Set.isSubset prior selected then
                            Set.union kept added
                        else
                            kept

                    for session in sessions do
                        agent.SyncTools(session.id, change) |> ignore
            )

        mounts
        |> Option.iter (fun mounts ->
            configuration.MarkMcpLoaded mounts
            transport.Publish(ServerFrame.Event HostEvent.ToolCatalogChanged))

        for session in sessions do
            publishSession session.id

        drained

    member private this.RefreshShell(tools: ToolSet, cancellation) =
        tools.refreshShell (this.PublishTools None) cancellation

    member private this.ReloadTools(tools: ToolSet, mounts, cancellation) =
        task {
            let! outcome =
                task {
                    try
                        return! tools.reload mounts (this.PublishTools(Some mounts)) cancellation
                    with :? OperationCanceledException as failure ->
                        do! this.RefreshShell(tools, CancellationToken.None)
                        return raise failure
                }

            if Result.isError outcome then
                do! this.RefreshShell(tools, CancellationToken.None)

            return outcome
        }

    member private _.ChangeSettings(cancellation, action) =
        task {
            try
                return! settingsChanges.Run(cancellation, action)
            with :? OperationCanceledException when stopping.IsCancellationRequested ->
                return Error "The host is stopping."
        }

    member this.UpdateSettings(expected, edits, cancellation) =
        this.ChangeSettings(
            cancellation,
            fun token ->
                task {
                    match configuration.Update(expected, edits), services.liveTools with
                    | Ok _, Some tools when
                        edits
                        |> List.exists (function
                            | ConfigurationSection.Mcp _ -> true
                            | _ -> false)
                        ->
                        let! reloaded = this.ReloadTools(tools, configuration.Current.mcp, token)

                        let notices =
                            match reloaded with
                            | Ok notices -> notices
                            | Error reason -> [ "MCP and Skills reload failed: " + reason ]

                        return
                            configuration.Get None
                            |> Result.bind (fun latest -> configuration.WithReloadNotices(latest, notices))
                    | Ok view, Some tools ->
                        do! this.RefreshShell(tools, CancellationToken.None)
                        return Ok view
                    | outcome, _ -> return outcome
                }
        )

    member this.ReloadSettings(cancellation) =
        this.ChangeSettings(
            cancellation,
            fun token ->
                task {
                    match configuration.Reload(), services.liveTools with
                    | Error reason, _ -> return Error reason
                    | _, None -> return Error "Live MCP and Skills reload is unavailable."
                    | Ok saved, Some tools ->
                        match! this.ReloadTools(tools, saved.mcp, token) with
                        | Error reason -> return Error reason
                        | Ok notices ->
                            return
                                configuration.Get None
                                |> Result.bind (fun view -> configuration.WithReloadNotices(view, notices))
                }
        )

    member this.DeleteSession(target, force) =
        let finalize ids remove =
            let finish () =
                let groups = ids |> List.choose agent.GroupOf |> List.distinct

                remove ()
                |> Result.map (fun deleted ->
                    for group in groups do
                        this.OnEvent(Event.GroupUpdated group)

                    lock gate (fun () ->
                        publishPresentation (
                            deleted
                            |> List.map (
                                BackendProjection.sessionText >> HostEvent.SessionRemoved >> ServerFrame.Event
                            ),
                            Presentation.removeSessions deleted presentation
                        ))

                    deleted)

            match reserve (roots ids) false true with
            | Error _ -> Error DeleteSessionError.Stopping
            | Ok lease ->
                use _lease = lease
                finish ()

        let started =
            this.Resolve target
            |> Result.mapError (fun _ -> DeleteSessionError.NotFound)
            |> Result.bind (fun session ->
                reserve (roots [ session.id ]) false true
                |> Result.mapError (fun _ -> DeleteSessionError.Stopping)
                |> Result.map (fun lease ->
                    use _lease = lease
                    session.id, agent.Delete(session.id, force, finalizeDeletion = finalize)))

        task {
            match started with
            | Error refusal -> return Error refusal
            | Ok(id, deleting) ->
                let! result = deleting
                return result |> Result.map (fun ids -> id, ids.Length)
        }

    member _.Observe(id) =
        store.Observe id
        |> Option.map (fun (session, log, tasks) -> BackendProjection.ofLog session log tasks)
        |> ofOption "Session is unavailable."

    member _.RequestPreview(id, offset) =
        let directory = store.SessionDirectory id

        let mediaLength (FileRef reference) =
            BackendFiles.resolve directory reference
            |> Result.bind HostFilePath.resolveRealPath
            |> Result.toOption
            |> Option.filter (HostFilePath.within directory)
            |> Option.bind BackendFiles.length

        result {
            let! preview = agent.PreviewRequest id |> ofOption "Session is unavailable."
            return! RequestInspection.page mediaLength offset preview
        }

    member _.ContextBreakdown(id) =
        agent.ContextBreakdown id |> ofOption "Session is unavailable."

    member _.SendInput(id, parts, client, contextOnly, requireIdle, binding, budget) =
        lock gate (fun () ->
            if requireIdle then
                let source =
                    if contextOnly then
                        Source.System "user-shell"
                    else
                        Source.User

                agent.SendWhenIdle(id, source, parts, client, binding, budget)
            elif contextOnly then
                agent.SendContext(id, Source.System "user-shell", parts, client)
            else
                agent.Send(id, parts, client))

    member _.PublishSession id = publishSession id

    member _.CommitNewRootSession id =
        lock gate (fun () ->
            provisionalRoots.Remove id |> ignore
            publishSession id)

    member _.ObserveSession id =
        observeSession agent true id
        |> Option.map (fun observed ->
            Listing.row (observed.Snapshot(observationContext observed)) observed.state observed.summary)

    member this.ReadDetail id =
        lock gate (fun () ->
            if provisionalRoots.Contains id then
                None
            else
                this.ObserveSession id |> Option.map (fun row -> stamp row.snapshot))

    /// The publication owner hands this immutable view to new connections.
    member _.PublishedDetail id =
        (Volatile.Read(&presentation)).presented.TryFind(SessionId id) |> Option.map fst

    member _.OpenSessionSnapshots() =
        Presentation.openSnapshots (Volatile.Read(&presentation))

    /// Current listing rows share one store transaction.
    member _.Snapshots(?includeClosed: bool) =
        snapshotRows includeClosed |> List.map snd

    member _.SessionPage(query: SessionsQuery) =
        let stepping = agent.SteppingSessions

        let version, index =
            lock gate (fun () ->
                let version, rows =
                    store.ListingIndex(
                        query.include_ended,
                        query.query.IsSome,
                        query.directory.IsSome,
                        ?sessionId = query.session_id
                    )

                version, rows |> List.filter (fun row -> not (provisionalRoots.Contains row.id)))

        let priority =
            function
            | SessionRunState.Waiting -> 0L
            | SessionRunState.Running -> 1L
            | _ -> 2L

        let key ((row: SessionListingIndex), state) =
            priority state, -row.lastActivity, BackendProjection.sessionText row.id

        let matches ((row: SessionListingIndex), state) =
            query.session_id |> Option.forall ((=) (BackendProjection.sessionText row.id))
            && (query.directory
                |> Option.forall (fun path -> row.directory |> Option.exists (HostFilePath.samePath path)))
            && (query.state |> Option.forall ((=) state))
            && (not query.attention_only || state = SessionRunState.Waiting)
            && (query.query
                |> Option.forall (fun search ->
                    let id = BackendProjection.sessionText row.id

                    [
                        defaultArg row.title ""
                        BackendProjection.preview row.firstUser
                        id
                        defaultArg row.selector id
                        yield! Option.toList row.directory
                    ]
                    |> List.exists (fun text -> text.Contains(search, StringComparison.OrdinalIgnoreCase))))

        let select (stepping: Set<SessionId>) indexOf rows =
            rows
            |> List.map (fun value ->
                let (row: SessionListingIndex) = indexOf value
                let state = Loop.stateFromTasks row.closed (stepping.Contains row.id) row.taskStates
                (row, BackendProjection.runState state), value)
            |> Listing.select query (fst >> key) (fst >> matches)
            |> Result.map (fun (page, count) -> List.map snd page, count)

        result {
            let! page, count = select stepping id index
            let details = store.ListingPage(version, page |> List.map _.id)

            match details with
            | Some rows -> return Listing.finish (rows |> listingFacts stepping |> List.map listingRow, count)
            | None ->
                // A concurrent commit invalidated the keys. Finish from one snapshot even under sustained writes.
                let indexOf ((summary: SessionSummaryRecord), _, _) =
                    let session = summary.session

                    {
                        id = session.id
                        title = session.title
                        selector = session.selector
                        closed = session.closed
                        directory = session.settings.directory
                        lastActivity = summary.lastActivityAt.ToUnixTimeMilliseconds()
                        firstUser = summary.firstUserParts
                        taskStates = summary.unfinishedTasks |> List.map (fun task -> task.id, task.state)
                    }

                let summaries =
                    publishedRows
                        (fun () ->
                            store.ListingSummaries(
                                query.include_ended,
                                ?sessionId = Option.map SessionId query.session_id
                            ))
                        (fun (s, _, _) -> s.session.id)

                let stepping = agent.SteppingSessions
                let! rows, count = select stepping indexOf summaries
                return Listing.finish (rows |> listingFacts stepping |> List.map listingRow, count)
        }

    member _.HostStatus(cancellation) =
        result {
            let now = DateTimeOffset.UtcNow
            let started, running, pending, limit = agent.RuntimeMetrics()

            let elapsed (since: DateTimeOffset) =
                max 0L (int64 (now - since).TotalMilliseconds)

            let length file =
                BackendFiles.observedLength (Path.Combine(store.Directory, file))

            let! sessionsBytes =
                BackendFiles.treeLength (Path.Combine(store.Directory, "sessions")) cancellation

            let sessions =
                [
                    for summary in
                        publishedRows (fun () -> store.ObserveSummaries(includeClosed = false)) (fun s -> s.session.id) do
                        let session = summary.session
                        let id = BackendProjection.sessionText session.id
                        let stepping = agent.IsStepping session.id
                        let steps, failures = agent.SessionMetrics session.id

                        let tasks =
                            summary.unfinishedTasks
                            |> List.map (fun task ->
                                let state =
                                    match task.state with
                                    | (TaskState.Pending | TaskState.Approved) -> HostTaskState.Pending
                                    | TaskState.Running -> HostTaskState.Running
                                    | TaskState.WaitingForPermission _ -> HostTaskState.WaitingForPermission
                                    | TaskState.WaitingForAnswer -> HostTaskState.WaitingForAnswer
                                    | TaskState.Done _ -> invalidOp "Expected an unfinished task."

                                {
                                    task_id = BackendProjection.taskText task.id
                                    name = task.name
                                    state = state
                                    elapsed_ms = task.startedAt |> Option.map elapsed
                                })

                        yield
                            {
                                session = id
                                selector = defaultArg session.selector id
                                parent = session.parent |> Option.map BackendProjection.sessionText
                                title =
                                    session.title
                                    |> Option.map (UnicodeText.prefixUtf8Bytes (int64 SessionSummary.maxDisplayBytes))
                                workdir = defaultArg session.settings.directory ""
                                model = session.settings.model
                                state =
                                    Loop.sessionState session summary.unfinishedTasks stepping
                                    |> BackendProjection.runState
                                stepping = stepping
                                turn_steps = steps
                                consecutive_tool_failures = failures
                                tokens_charged = Usage.spent session.spent
                                budget_limit = session.budget
                                last_activity = summary.lastActivityAt.ToUnixTimeMilliseconds()
                                tasks = tasks
                            }
                ]

            return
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
                    sessions = sessions
                }
        }

    member _.FileLength id = fileLength id

    member _.State id = stateOf agent id

    /// Reads the instructions before creating the Session so publication can use the cached context estimate.
    member _.PrepareRootSession
        (
            settings: Settings,
            id,
            selector,
            title,
            existing: Session -> Result<Session, string>,
            ?publishImmediately: bool,
            ?activatedTools: Set<string>,
            ?budget: int64
        ) =
        let length =
            agent.NewRootTools(settings, defaultArg activatedTools Set.empty)
            |> List.map _.name
            |> Set.ofList
            |> instructions settings
            |> String.length

        let publish () = this.CommitNewRootSession id

        let create () =
            lock gate (fun () ->
                match store.Session id with
                | Some session -> existing session
                | None ->
                    let created =
                        agent.CreateSession(
                            settings,
                            id = id,
                            selector = selector,
                            ?title = title,
                            ?budget = budget,
                            ?activatedTools = activatedTools,
                            preparedInstructionLength = length
                        )

                    match created with
                    | Ok session ->
                        if defaultArg publishImmediately true then
                            publish ()
                        else
                            provisionalRoots.Add id |> ignore

                        Ok session
                    | Error detail -> Error detail)

        create, publish

    member _.DiscardNewRootSession id =
        lock gate (fun () ->
            agent.DiscardNewSession id
            provisionalRoots.Remove id |> ignore)

    member _.SubscriptionTarget(text: string) =
        match store.Session(SessionId text) with
        | Some session -> session.id
        | None -> SessionId(SessionTarget.fromName text)

    member _.FindSession(id: SessionId) = store.Session id

    member this.Resolve(text: string) =
        this.FindSession(SessionId text) |> ofOption "Session is unavailable."

    member private _.Start() = ready.SetResult()

    static member Open(directory, configuration, store: Store, transport, services, ?shutdownDrainWait) =
        let service =
            new AgentService(directory, configuration, store, transport, services, shutdownDrainWait)

        service.Start()
        service

    interface IDisposable with
        member _.Dispose() = close.Value.GetAwaiter().GetResult()

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(close.Value)
