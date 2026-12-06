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

[<NoComparison>]
type private ReservationAttempt =
    | Acquired of IDisposable
    | Wait of Task
    | Refused of string

/// Owns the core host and orders Session projections, revisions and subscription baselines.
type internal AgentService
    private
    (
        directory: string,
        configuration: ClientSettings.State,
        store: Store,
        transport: SocketInput.SocketTransport,
        services: Services,
        worktreeNotices: string list,
        stopping: CancellationTokenSource,
        createHost: HostConfig -> Host
    ) as this =

    let model = services.model ModelThinking.Configured
    let instance = transport.Instance
    // Group updates can publish member Sessions. Session updates leave their gate before publishing a Group.
    let groupPublish = Lock()
    let sessionPublish = Lock()
    let profileGate = Lock()

    let mutable presentation = Presentation.empty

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
        presentation <- next

        if not (List.isEmpty notifications) then
            transport.PublishPrepared(fun () ->
                notifications
                |> List.map (function
                    | ServerFrame.Event(HostEvent.Session detail) -> ServerFrame.Event(HostEvent.Session(stamp detail))
                    | frame -> frame))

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

    let readableWorktrees (reader: Session) cancellation =
        let common =
            lazy
                (match reader.settings.directory with
                 | Some path -> WorktreeHost.gitCommonDir path cancellation
                 | None -> Task.FromResult None)

        let allowed =
            HostConfig.worktreeReader
                store
                (fun tree _ ->
                    task {
                        let! repo = common.Value
                        return repo |> Option.exists (HostFilePath.samePath tree.repoRoot)
                    })
                reader

        fun tree -> allowed tree cancellation

    let hostConfig =
        let snapshot = currentTools ()

        let defaults = HostConfig.defaults store model snapshot.adapters

        { defaults with
            providerName = modelProfile >> Option.map _.provider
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
            canReadWorktree =
                fun reader tree ct ->
                    task {
                        let! allowed = readableWorktrees reader ct tree
                        return allowed && Result.isOk (WorktreeHost.ownedPath directory tree.reference)
                    }
            discardWorktree = WorktreeHost.discardUnclaimedAsync directory store
            acquireWorktree = WorktreeHost.acquireWorktree directory store defaults.maxActiveWorktrees
            applyWorktree = WorktreeHost.applyWorktree directory
            sealWorktree = WorktreeHost.sealWorktree directory
            reclaimWorktree = WorktreeHost.reclaimWorktree directory
            stop = services.stop
            onSessionCleared = services.fileTracker.ClearSession
            permissionScope =
                fun session scope ct ->
                    task {
                        let paths =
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

                                return
                                    {
                                        worktreeRoot = Some root
                                        directory = workdir
                                        sessionDirectory = sessionDirectory
                                        readablePaths = readablePaths
                                        home = home
                                        protectedPaths = protectedPaths
                                    }
                            }

                        match paths with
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
            allowUnsandboxed = fun () -> configuration.Current.permissions.allowUnsandboxed
            rules = fun () -> configuration.Current.permissions.rules
            classifier = Some classify
            contextWindow = contextWindow
            reservedOutput = reservedOutput
            publish = this.OnEvent
        }

    let agent = createHost hostConfig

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

    let groupSnapshot id =
        let stepping, active = agent.GroupActivity()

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
        Galatea.Sync.withLock sessionPublish (fun () ->
            observeSession agent false id
            |> Option.iter (fun observed ->
                Presentation.session (observationContext observed) observed presentation
                |> publishPresentation))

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
                    do! join agent.ShutdownAsync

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
            Galatea.Sync.withLock groupPublish (fun () ->
                members |> List.iter publishSession
                groupSnapshot id |> Option.iter (HostEvent.GroupUpdated >> publish))
        | Event.GroupDeleted(GroupId id, members) ->
            Galatea.Sync.withLock groupPublish (fun () ->
                members |> List.iter publishSession
                publish (HostEvent.GroupDeleted id))
        | Event.GroupMessage row ->
            let m = GroupProjection.wireMessage row

            Galatea.Sync.withLock groupPublish (fun () ->
                publish (HostEvent.GroupMessage(m.group_id, m.session_id, m.handle, m)))
        | Event.GroupDelta(GroupId id, SessionId sid, handle, text) ->
            Galatea.Sync.withLock groupPublish (fun () -> publish (HostEvent.GroupDelta(id, sid, handle, text)))
        | event ->
            match Presentation.sessionOf event with
            | ValueNone -> ()
            | ValueSome(struct (id, observe)) ->
                let group =
                    Galatea.Sync.withLock sessionPublish (fun () ->
                        let observed = if observe then observeSession agent false id else None

                        let facts = observed |> Option.map observationContext |> Option.defaultValue context

                        Presentation.event facts (fileLength id) event observed presentation
                        |> publishPresentation

                        facts.group)

                group
                |> Option.iter (fun id ->
                    Galatea.Sync.withLock groupPublish (fun () ->
                        groupSnapshot id |> Option.iter (HostEvent.GroupUpdated >> publish)))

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
                            match Int64.TryParse(at, CultureInfo.InvariantCulture) with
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
        Galatea.Sync.withLock profileGate (fun () -> GroupPresets.request directory agent store request)

    member _.GetProfile name =
        Galatea.Sync.withLock profileGate (fun () -> Profiles.get directory name)

    member _.ProfileRequest request =
        Galatea.Sync.withLock profileGate (fun () ->
            match request with
            | ProfileRequest.List -> Profiles.list directory |> Result.map ProfileReply.Listed
            | ProfileRequest.Get name -> Profiles.get directory name |> Result.map ProfileReply.Found
            | ProfileRequest.Save profile -> Profiles.save directory profile |> Result.map ProfileReply.Saved
            | ProfileRequest.Delete name -> Profiles.delete directory name |> Result.map ProfileReply.Deleted)

    member _.CancelSession(id, input) = agent.Interrupt(id, ?input = input)

    member _.Answer(task, approval) =
        match approval with
        | Approval.Reply text -> agent.Respond(task, text)
        | Approval.Always rules ->
            agent.Answer(
                task,
                true,
                beforeApprove = (fun () -> configuration.AllowAlways rules |> Result.mapError _.text)
            )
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

    member _.ChangeSessionsAsync(ids, write, ?duringCheckout, ?cancellation) =
        task {
            match! reserve (roots ids) false (defaultArg cancellation CancellationToken.None) with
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

    member _.GroupRequest(id, command, prepareMember, cancellation: CancellationToken) =
        let existing specs =
            specs
            |> List.choose (function
                | GroupMemberSpec.ExistingSession(id, _, _) -> Some(SessionId id)
                | _ -> None)
            |> roots

        let acquires =
            List.exists (function
                | GroupMemberSpec.InlineAgent spec -> spec.workspace = GroupWorkspace.Worktree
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
                (GroupCommands.create agent agent.AcquireWorktree discard prepareMember title specs)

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
            | GroupRequest.Subscribe target ->
                return
                    Galatea.Sync.withLock groupPublish (fun () ->
                        let snapshot =
                            target
                            |> traverseOption (GroupId >> groupSnapshot >> ofOption "Group is unavailable.")

                        transport.CaptureGroupSnapshot command
                        snapshot |> Result.map GroupReply.Subscribed)
            | GroupRequest.Edit(id, edit) ->
                let group = GroupId id

                let members =
                    agent.GetGroup group
                    |> Option.map (fun row -> row.members |> List.map _.sessionId)
                    |> Option.defaultValue []

                return!
                    reserved
                        (Choice2Of2 group :: (roots members @ existing edit.additions))
                        (acquires edit.additions)
                        (GroupCommands.edit agent agent.AcquireWorktree discard prepareMember id edit)
            | GroupRequest.Delete id ->
                return!
                    reserved [ Choice2Of2(GroupId id) ] false (fun _ ->
                        agent.DeleteGroup(GroupId id)
                        |> Result.map (fun () -> GroupReply.Deleted id)
                        |> Task.FromResult)
            | GroupRequest.List(query, cursor) -> return immediate (fun () -> Ok(GroupListing.page agent query cursor))
            | GroupRequest.Post(group, content, dispatch) ->
                return immediate (fun () -> GroupCommands.post agent id group content dispatch)
            | GroupRequest.Continue group ->
                return
                    immediate (fun () ->
                        agent.ContinueGroup(GroupId group)
                        |> Result.map (fun () -> GroupReply.Continued group))
            | GroupRequest.History(group, after) -> return immediate (fun () -> GroupCommands.history agent group after)
        }

    member _.SideQuestion(id, question, cancellation) =
        let session = SessionId id

        match RequestChecks.boundedText "$.question" ClientLimits.maxQuestionUtf8Bytes question with
        | Error reason -> Task.FromResult(Error reason)
        | Ok value ->
            match tryReserve (roots [ session ]) with
            | Ok lease ->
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
                        ExceptionDispatchInfo.Throw failure
                        return raise failure
                }

            if Result.isError outcome then
                do! this.RefreshShell(tools, CancellationToken.None)

            return outcome
        }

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
                            |> Result.mapError SettingsWriteError.Refused
                    | Ok view, Some tools ->
                        do! this.RefreshShell(tools, CancellationToken.None)
                        return Ok view
                    | outcome, _ -> return outcome
                }
        )

    member this.ReloadSettings(cancellation) =
        this.ChangeSettings(
            cancellation,
            id,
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

    member this.DeleteSession(target, force, ?cancellation) =
        let cancellation = defaultArg cancellation CancellationToken.None

        let finalize ids remove =
            let finish () =
                let groups = ids |> List.choose agent.GroupOf |> List.distinct

                remove ()
                |> Result.map (fun deleted ->
                    for group in groups do
                        this.OnEvent(Event.GroupUpdated(group, []))

                    Galatea.Sync.withLock sessionPublish (fun () ->
                        publishPresentation (
                            deleted
                            |> List.map (
                                BackendProjection.sessionText >> HostEvent.SessionRemoved >> ServerFrame.Event
                            ),
                            Presentation.removeSessions deleted presentation
                        ))

                    deleted)

            task {
                match! reserve (roots ids) false CancellationToken.None with
                | Error _ -> return Error DeleteSessionError.Stopping
                | Ok lease ->
                    use _lease = lease
                    return finish ()
            }

        task {
            match this.Resolve target with
            | Error _ -> return Error DeleteSessionError.NotFound
            | Ok session ->
                match! reserve (roots [ session.id ]) false cancellation with
                | Error _ -> return Error DeleteSessionError.Stopping
                | Ok lease ->
                    let deleting =
                        use _lease = lease
                        agent.Delete(session.id, force, finalizeDeletion = finalize)

                    let! result = deleting
                    return result |> Result.map (fun ids -> session.id, ids.Length)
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
            agent.Send(id, parts, client)

    member _.PublishSession id = publishSession id

    member _.ObserveSession id =
        observeSession agent true id
        |> Option.map (fun observed ->
            Listing.row (observed.Snapshot(observationContext observed)) observed.state observed.summary)

    member _.ReadDetail id =
        Galatea.Sync.withLock sessionPublish (fun () ->
            observeSession agent true id
            |> Option.map (fun observed -> stamp (observed.Snapshot(observationContext observed))))

    member _.WithSessionDetail(id, register) =
        // Register on the socket owner before another Session event can overtake the baseline.
        Galatea.Sync.withLock sessionPublish (fun () ->
            observeSession agent false (SessionId id)
            |> Option.map (fun observed -> stamp (observed.Snapshot(observationContext observed)))
            |> register)

    member this.ContinueDetail(workdir, cancellation) =
        result {
            let! id =
                store.LatestStandaloneRoot(SessionDetail.matchesContinuationDirectory workdir, cancellation)
                |> ofOption ("No open Session in " + workdir + " to continue.")

            return! this.ReadDetail id |> SessionDetail.verifyContinuation workdir
        }

    member _.SessionPage(query: SessionsQuery) =
        let query = SessionsQuery.normalize query
        let stepping = agent.SteppingSessions

        let accepts state =
            let state = BackendProjection.runState state

            (query.state |> Option.forall ((=) state))
            && (not query.attention_only || state = SessionRunState.Waiting)

        let matchesText (needle: string) id title selector directory preview =
            [
                yield title
                yield id
                yield selector
                yield! Option.toList directory
                match preview with
                | Some parts -> yield BackendProjection.previewText parts
                | None -> ()
            ]
            |> List.exists (fun (text: string) -> text.Contains(needle, StringComparison.OrdinalIgnoreCase))

        result {
            let! cursor = traverseOption Listing.parseCursor query.cursor

            let rows, count =
                store.ListingPage(
                    stepping,
                    query.include_ended,
                    accepts,
                    query.session_id,
                    query.directory,
                    query.query,
                    matchesText,
                    cursor,
                    defaultArg query.page_size 30
                )

            return Listing.finish (rows |> listingFacts stepping |> List.map listingRow, count)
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
            let started, running, pending, limit = agent.RuntimeMetrics()

            let elapsed (since: DateTimeOffset) =
                max 0L (int64 (now - since).TotalMilliseconds)

            let length file =
                BackendFiles.observedLength (Path.Combine(store.Directory, file))

            let sessionsBytes =
                if cursor.IsNone then
                    BackendFiles.treeLength (Path.Combine(store.Directory, "sessions")) cancellation
                    |> Result.toOption
                else
                    None

            let display = UnicodeText.prefixUtf8Bytes (int64 SessionSummary.maxDisplayBytes)

            let chunks =
                store.StatusSessions(root, firstSession, firstTask, size)
                |> List.collect (fun ((session, activity, active, waiting), tasks) ->
                    let sessionId = session.id
                    let id = BackendProjection.sessionText sessionId
                    let stepping = agent.IsStepping sessionId
                    let steps, failures = agent.SessionMetrics sessionId

                    let header =
                        {
                            session = id
                            selector = defaultArg session.selector id
                            parent = session.parent |> Option.map BackendProjection.sessionText
                            title = session.title |> Option.map display
                            workdir = display (defaultArg session.settings.directory "")
                            model = display session.settings.model
                            state =
                                if waiting then SessionRunState.Waiting
                                elif stepping || active then SessionRunState.Running
                                else SessionRunState.Idle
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
                                | TaskState.Pending
                                | TaskState.Approved -> HostTaskState.Pending
                                | TaskState.Running -> HostTaskState.Running
                                | TaskState.WaitingForPermission _ -> HostTaskState.WaitingForPermission
                                | TaskState.WaitingForAnswer -> HostTaskState.WaitingForAnswer
                                | TaskState.Done _ -> invalidOp "Expected an unfinished task."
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

    member _.FileLength id = fileLength id

    member _.State id = stateOf agent id

    member _.RootInstructionLength(settings, activated) =
        agent.NewRootTools(settings, activated)
        |> List.map _.name
        |> Set.ofList
        |> instructions settings
        |> String.length

    member _.SubscriptionTarget(text: string) =
        match store.Session(SessionId text) with
        | Some session -> session.id
        | None -> SessionId(SessionTarget.fromName text)

    member _.FindSession(id: SessionId) = store.Session id

    member this.Resolve(text: string) =
        this.FindSession(SessionId text) |> ofOption "Session is unavailable."

    member private _.Start() = agent.Start()

    static member Open(directory, configuration, store: Store, transport, services, cancellation) =
        task {
            let! notices = WorktreeHost.reconcileStartup directory store cancellation
            cancellation.ThrowIfCancellationRequested()
            let stopping = new CancellationTokenSource()
            let mutable owner = None

            let createHost config =
                let host = new Host(store, config, TimeSpan.FromSeconds 5., deferStart = true)
                owner <- Some host
                host

            try
                let service =
                    new AgentService(
                        directory,
                        configuration,
                        store,
                        transport,
                        services,
                        notices,
                        stopping,
                        createHost
                    )

                service.Start()
                return service
            // boundary: The caller cannot dispose a service whose construction or startup failed.
            with failure ->
                try
                    match owner with
                    | Some host -> do! host.ShutdownAsync()
                    | None -> ()
                // boundary: Preserve the startup failure and retain the cleanup failure for diagnostics.
                with cleanup ->
                    failure.Data["Host shutdown"] <- cleanup

                stopping.Dispose()
                ExceptionDispatchInfo.Throw failure
                return raise failure
        }

    interface IDisposable with
        member _.Dispose() = close.Value.GetAwaiter().GetResult()

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(close.Value)
