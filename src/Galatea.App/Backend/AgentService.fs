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
/// The transport gate pairs each prepared presentation with its notifications.
type internal AgentService
    private
    (
        directory: string,
        configuration: ClientSettings.State,
        store: Store,
        channels: ChannelStore,
        transport: ClientTransport,
        services: Services,
        failed: exn -> unit
    ) as this =
    let roomSendTool =
        ChannelTool.create (fun session turn target contents wake ->
            this.SendChannel(session, turn, target, contents, wake))

    let roomReadTool =
        ChannelReadTool.create (fun session target after seqs limit ->
            this.ReadChannel(session, target, after, seqs, limit))

    let model = services.model ModelThinking.Configured
    let instance = transport.Instance
    let gate = obj ()
    let profileGate = obj ()

    let routingFailure =
        TaskCompletionSource<exn>(TaskCreationOptions.RunContinuationsAsynchronously)

    let mutable presentation = Presentation.empty

    let failRouting failure =
        if routingFailure.TrySetResult failure then
            failed failure

    let catalog adapters =
        [ for tool in adapters do
              tool.spec.name, (tool.spec, tool.source.Label)
          for spec in Host.BuiltInTools do
              spec.name, (spec, "Galatea") ]
        |> Map.ofList

    let toolNames catalog = catalog |> Map.keys |> Set.ofSeq

    let excludeTools unavailable catalog =
        (catalog, unavailable)
        ||> List.fold (fun catalog name -> Map.remove name catalog)

    let excludeNames unavailable names =
        (names, unavailable) ||> List.fold (fun names name -> Set.remove name names)

    let catalogWithChannels (snapshot: ToolSnapshot) =
        let snapshot =
            { snapshot with
                tools = roomSendTool :: roomReadTool :: snapshot.tools
                planTools = roomReadTool :: snapshot.planTools }

        let root = catalog snapshot.tools

        snapshot,
        (root, catalog snapshot.planTools, catalog snapshot.childTools, catalog snapshot.writableChildTools),
        toolNames root

    let mutable available = catalogWithChannels services.toolSnapshot

    let currentTools () =
        let snapshot, _, _ = Volatile.Read(&available)
        snapshot

    let findTool name =
        (currentTools ()).tools
        |> List.tryFind (fun adapter -> adapter.spec.name = name)

    /// The allow rules that would cover exactly one call of an adapter tool, as configuration text.
    let suggest (session, directory) name arguments =
        findTool name
        |> Option.bind (fun adapter ->
            adapter.target
                { directory = directory
                  sessionDirectory = store.SessionDirectory session }
                arguments
            |> Result.toOption
            |> Option.bind (fun target ->
                Permissions.suggest
                    { tool = name
                      kind = adapter.kind
                      target = target }))
        |> Option.map (List.map Permissions.format)

    let stateOf (agent: Host) id =
        agent.State id |> Option.defaultValue SessionState.Idle

    let observeSession (agent: Host) liveInstructions id =
        agent.ObserveSession(id, liveInstructions = liveInstructions)
        |> Option.map (fun observed ->
            let summary = observed.summary

            { summary = summary
              estimatedTokens = observed.estimatedTokens
              state = Loop.sessionState summary.session summary.unfinishedTasks observed.stepping
              stepping = observed.stepping })

    let fileLength id =
        let folder = store.SessionDirectory id
        fun (FileRef relative) -> BackendFiles.length (Path.Combine(folder, relative))

    let publishPresentation (notifications, next) =
        transport.PublishPrepared(fun () ->
            Volatile.Write(&presentation, next)
            notifications)

    let modelProfile = Config.sessionModel >> Result.toOption >> Option.flatten

    let contextWindow settings =
        modelProfile settings
        |> Option.map _.contextWindow
        |> Option.defaultValue 128_000L

    let reservedOutput settings =
        modelProfile settings
        |> Option.map _.maxOutputTokens
        |> Option.defaultValue 8_192L

    let classify =
        let review = AutoClassifier.ofModel model

        let reviewWithoutThinking =
            AutoClassifier.ofModel (services.model ModelThinking.Suppressed)

        fun (request: ClassifyRequest) cancellation ->
            let binding, classify =
                match configuration.Current.classifierModel with
                | Some classifier ->
                    { request.settings with
                        providerProfile = Config.snapshotModel (Some classifier)
                        model = classifier.model
                        effort = classifier.reasoningEffort },
                    review
                | None -> { request.settings with effort = None }, reviewWithoutThinking

            match binding.providerProfile with
            | Some _ -> classify { request with settings = binding } cancellation
            | None -> Task.FromResult(Error "No classifier model is configured for this Session.")

    let toolCatalog unavailable mode parent writable =
        let _, (rootCatalog, planCatalog, childCatalog, writableChildCatalog), _ =
            Volatile.Read(&available)

        (match mode, parent, writable with
         | PermissionMode.Plan, None, _ -> planCatalog
         | PermissionMode.Plan, Some _, _
         | _, Some _, false -> childCatalog
         | _, None, _ -> rootCatalog
         | _, Some _, true -> writableChildCatalog)
        |> excludeTools unavailable

    let instructions (settings: Settings) tools profile =
        match profile with
        | Some { rawPrompt = true } -> defaultArg settings.instructions ""
        | _ ->
            AgentInstructions.build directory settings.directory tools profile settings.instructions
            |> AgentInstructions.forMode settings.mode

    let hostConfig =
        let snapshot = currentTools ()

        { HostConfig.defaults model snapshot.tools with
            retainedResult = SkillTool.loadedName
            retentionHeading = "Latest loaded Skills:"
            instructions =
                fun session offered ->
                    instructions session.settings offered (channels.Profile(BackendProjection.sessionText session.root))
            toolSnapshot = currentTools
            childDirectory = HostFilePath.childDirectory directory
            stop = services.stop
            onSessionCleared = services.fileTracker.ClearSession
            permissionScope =
                fun scope ->
                    result {
                        let! workdir = HostFilePath.resolveRealPath scope.directory
                        let! sessionDirectory = HostFilePath.resolveRealPath scope.sessionDirectory
                        let! home = HostFilePath.resolveRealPath scope.home
                        let! protectedPaths = Sandbox.protectedPaths directory workdir

                        let readablePaths =
                            AgentInstructions.resolveMemoryDirectory directory workdir
                            |> Result.toOption
                            |> Option.toList

                        return
                            { directory = workdir
                              sessionDirectory = sessionDirectory
                              readablePaths = readablePaths
                              home = home
                              protectedPaths = protectedPaths }
                    }
            allowUnsandboxed = fun () -> configuration.Current.permissions.allowUnsandboxed
            rules = fun () -> configuration.Current.permissions.rules
            classifier = Some classify
            contextWindow = contextWindow
            reservedOutput = reservedOutput
            publish = fun event -> this.OnEvent event }

    let agent = new Host(store, hostConfig)

    let disposeAgent () =
        try
            (agent :> IDisposable).Dispose()
        finally
            while not (agent.WhenIdle(ResourceCleanup.timeout).GetAwaiter().GetResult()) do
                ()

    let rootNames (_, _, names) =
        excludeNames (agent.UnavailableBuiltInTools()) names

    let context: ProjectionContext =
        { instance = instance
          profile = BackendProjection.sessionText >> channels.Profile >> Option.bind _.name
          // A display subject: the command or path exactly as the call wrote it.
          subject = fun _ arguments -> CallArguments.displaySubject arguments
          toolKind = fun name -> findTool name |> Option.map _.kind
          suggest = suggest
          // Compaction runs when the request plus the reserved output reaches the window, so clients
          // measure context against the input budget that remains.
          contextWindow = fun session -> contextWindow session.settings - reservedOutput session.settings }

    let isolatedInput key =
        agent.IsolatedInput(SessionId key) |> Option.map BackendProjection.messageText

    let memberStatus key =
        let id = SessionId key

        agent.State(id, rootOnly = true)
        |> Option.map (fun state ->
            let question =
                match state with
                | SessionState.WaitingForUser tasks ->
                    (Volatile.Read(&presentation)).presented.TryFind id
                    |> Option.bind (fst >> _.question)
                    |> Option.filter (fun question ->
                        tasks
                        |> List.exists (fun task ->
                            store.Task task
                            |> Option.exists (fun current -> BackendProjection.questionId current = question.id)))
                | _ -> None

            { state = BackendProjection.runState state
              question = question })

    let driver =
        { send =
            fun session receipt contents ->
                agent.SendIsolated(SessionId session, [ Part.Text contents ], receipt = MessageId receipt)
                |> Result.map ignore
          status = memberStatus
          admission = SessionId >> agent.IsolatedAdmission
          wakeOrdinary = SessionId >> agent.WakeOrdinaryInput
          isolatedInput = isolatedInput
          head =
            fun session ->
                store.Session(SessionId session)
                |> Option.bind _.head
                |> Option.map BackendProjection.messageText
          attached = fun session receipt -> store.HasAttachedInput(SessionId session, MessageId receipt) }

    let primaryHandle (session: Session) =
        channels.Profile(BackendProjection.sessionText session.id)
        |> Option.bind _.name
        |> fun profile ->
            CollaborationChecks.sessionHandle profile session.selector (BackendProjection.sessionText session.id)

    let discardRoot remove id =
        try
            agent.DiscardNewSession id
        finally
            remove (BackendProjection.sessionText id)

    let router =
        try
            let discardStaged =
                discardRoot (fun session -> channels.RemoveSession(session, true) |> ignore)

            RoomCreation.rollback channels (SessionId >> discardStaged) (channels.StagedSessions())

            new ChannelRouter(channels, driver, transport.Publish, failRouting)
        // boundary: Release the Host if channel recovery or router startup fails.
        with _ ->
            disposeAgent ()
            reraise ()

    let discardNewRoot =
        discardRoot (fun session -> router.RemoveSession(session, true))

    let snapshotRows includeClosed =
        let summaries = store.ObserveSummaries(?includeClosed = includeClosed)

        let profiles =
            channels.Profiles(summaries |> List.map (fun row -> BackendProjection.sessionText row.session.id))

        let projection =
            { context with
                profile = fun id -> profiles.TryFind(BackendProjection.sessionText id) |> Option.bind _.name }

        [ for summary in summaries do
              let session = summary.session
              let stepping = agent.IsStepping session.id
              let state = Loop.sessionState session summary.unfinishedTasks stepping
              let snapshot = BackendProjection.snapshotSummary projection state stepping summary
              yield session.id, Listing.row snapshot state summary ]
        |> List.sortBy (fun (_, row) -> -row.lastActivity, row.snapshot.session)

    do
        try
            presentation <-
                { presentation with
                    presented =
                        snapshotRows (Some false)
                        |> List.map (fun (id, row) -> id, (row.snapshot, row.lastActivity))
                        |> Map.ofList }
        // boundary: Join the router and Host before releasing their shared channel store.
        with _ ->
            try
                (router :> IDisposable).Dispose()
            finally
                disposeAgent ()

            reraise ()

    let sessionChanges = new ReaderWriterLockSlim()
    let stopping = new CancellationTokenSource()
    let settingsChanges = AsyncResourceGate(stopping.Token)

    let publishSession id =
        lock gate (fun () ->
            observeSession agent false id
            |> Option.iter (fun observed -> Presentation.session context observed presentation |> publishPresentation))

    let close =
        // Host and router disposal join background work that can need the shared pool.
        lazy
            Task.Factory.StartNew(
                Action(fun () ->
                    try
                        try
                            stopping.Cancel()
                            settingsChanges.Close().GetAwaiter().GetResult()
                        finally
                            router.Stop().GetAwaiter().GetResult()

                            disposeAgent ()
                    finally
                        try
                            (router :> IDisposable).Dispose()
                        finally
                            (channels :> IDisposable).Dispose()
                            sessionChanges.Dispose()
                            stopping.Dispose()),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )

    member private _.OnEvent event =
        lock gate (fun () ->
            let id = Presentation.sessionOf event

            let observed =
                if Presentation.observes event then
                    observeSession agent false id
                else
                    None

            Presentation.event context (fileLength id) event observed presentation
            |> publishPresentation

            let channelEvent =
                match event with
                | Event.MessageAppended stored ->
                    match stored.message.body with
                    | MessageBody.Input(Source.Harness "hook:stop", _) -> None
                    | MessageBody.Input _ when not stored.queued ->
                        Some(ChannelMemberEvent.Input(BackendProjection.messageText stored.message.id))
                    | MessageBody.Assistant turn ->
                        let text =
                            if turn.calls.IsEmpty then
                                Some(BackendProjection.textOf turn.parts)
                            else
                                None

                        Some(ChannelMemberEvent.Assistant(BackendProjection.messageText stored.message.id, text))
                    | MessageBody.Notice _ -> Some ChannelMemberEvent.Notice
                    | _ -> None
                | Event.Delta(_, _, false, text) -> Some(ChannelMemberEvent.Delta text)
                | Event.TaskChanged _
                | Event.PermissionRequested _ -> Some ChannelMemberEvent.TaskChanged
                | Event.SessionChanged _ -> Some ChannelMemberEvent.StateChanged
                | _ -> None

            channelEvent
            |> Option.iter (fun event -> router.OnEvent(BackendProjection.sessionText id, event)))

    member _.Compact(id, focus) =
        result {
            let! focus = traverseOption (RequestChecks.boundedText "$.focus" ClientLimits.maxFocusUtf8Bytes) focus
            return! agent.Compact(id, ?focus = focus)
        }

    member _.Host = agent

    member _.Store = store

    member _.AvailableModels(provider, cancellation) =
        let definition =
            match provider with
            | None ->
                Some
                    { kind = ProviderKind.ChatGpt
                      baseUrl = ProviderKind.ChatGpt.defaultBaseUrl
                      auth = ProviderAuth.ChatGptAuthFile(AgentDirectory.chatGptAuthPath directory) }
            | Some name -> configuration.Current.providers.TryFind name

        match definition with
        | Some item -> services.availableModels item cancellation
        | None -> Task.FromResult(Error "Choose a configured provider.")

    member _.Configuration = configuration

    member _.Directory = directory

    member _.Context = context

    member _.SessionProfile id =
        channels.Profile(BackendProjection.sessionText id)

    member _.PrimaryHandle session = primaryHandle session

    member _.IsChatOnlyMember id =
        channels.IsChatOnlyMember(BackendProjection.sessionText id)

    member _.SendChannel(session, turn, target, contents, wake) =
        router.Send(BackendProjection.sessionText session, BackendProjection.messageText turn, target, contents, wake)

    member _.ReadChannel(session, target, after, seqs, limit) =
        router.Read(BackendProjection.sessionText session, target, after, seqs, limit)

    member _.ChannelWorkReady = router.HasReadyWork

    member _.TrySealIfDrained(seal) =
        router.TrySealIfDrained(agent.Busy, seal)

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
        toolCatalog (agent.UnavailableBuiltInTools session) session.settings.mode session.parent session.workspaceWrite

    member this.DraftToolCatalog(profile) =
        result {
            let! role = traverseOption (fun name -> this.GetProfile name) profile
            let _, (catalog, _, _, _), names = Volatile.Read(&available)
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
        [ if configuration.Current.model.IsNone then
              SettingsSnapshot.noModelNotice
          match services.liveTools with
          | Some tools -> yield! tools.notices
          | None -> yield! services.notices ]

    member _.CloseSession id =
        agent.Close id
        router.RemoveSession(BackendProjection.sessionText id, false)

    member _.ChangeSession<'T>(write: unit -> 'T, ?exclusive: bool) : 'T =
        let exclusive = defaultArg exclusive false

        if exclusive then
            sessionChanges.EnterWriteLock()
        else
            sessionChanges.EnterReadLock()

        try
            if routingFailure.Task.IsCompletedSuccessfully then
                invalidOp "Room routing failed. The host is stopping."

            write ()
        finally
            if exclusive then
                sessionChanges.ExitWriteLock()
            else
                sessionChanges.ExitReadLock()

    member _.RoomRequest(id, request, prepareMember) =
        let exclusive =
            match request with
            | RoomRequest.Create _
            | RoomRequest.Edit _ -> true
            | _ -> false

        this.ChangeSession(
            (fun () ->
                RoomRequest.validate request
                |> Result.bind (fun request -> router.Request(id, request, prepareMember, SessionId >> discardNewRoot))),
            exclusive
        )

    member _.SideQuestion(id, question, cancellation) =
        this.ChangeSession(fun () ->
            let session = SessionId id

            let prepared =
                result {
                    let! question = RequestChecks.boundedText "$.question" ClientLimits.maxQuestionUtf8Bytes question
                    let! _ = store.Session session |> ofOption "Session is unavailable."
                    return question
                }

            match prepared with
            | Ok value -> agent.SideQuestion(session, value, cancellation)
            | Error reason -> Task.FromResult(Error reason))

    member private this.PublishTools mounts retired snapshot replace =
        let next = catalogWithChannels snapshot
        let names = rootNames next

        this.ChangeSession(
            (fun () ->
                let sessions = store.OpenRootSessions()
                let prior = rootNames (Volatile.Read(&available))

                let drained =
                    agent.ReplaceToolSnapshot(
                        retired,
                        fun () ->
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
                    transport.Publish Notification.ToolCatalogChanged)

                for session in sessions do
                    publishSession session.id

                drained),
            exclusive = true
        )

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
                lock gate (fun () ->
                    for id in ids do
                        router.RemoveSession(BackendProjection.sessionText id, true))

                remove ()
                |> Result.map (fun deleted ->
                    lock gate (fun () -> publishPresentation ([], Presentation.removeSessions deleted presentation))
                    deleted)

            this.ChangeSession(finish, exclusive = true)

        let started =
            this.ChangeSession(
                (fun () ->
                    this.Resolve target
                    |> Result.mapError (fun _ -> DeleteSessionError.NotFound)
                    |> Result.map (fun session ->
                        let deleting = agent.Delete(session.id, force, finalizeDeletion = finalize)

                        if force && (store.Session session.id |> Option.exists _.closed) then
                            router.RemoveSession(BackendProjection.sessionText session.id, false)

                        session.id, deleting)),
                exclusive = true
            )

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
                        Source.Harness "user-shell"
                    else
                        Source.User

                agent.SendWhenIdle(id, source, parts, client, binding, budget)
            elif contextOnly then
                agent.SendContext(id, Source.Harness "user-shell", parts, client)
            else
                agent.Send(id, parts, client))

    member _.PublishSession id = publishSession id

    member _.ObserveSession id =
        observeSession agent true id
        |> Option.map (fun observed -> Listing.row (observed.Snapshot context) observed.state observed.summary)

    /// Connect-time snapshots share the lock that orders live transport publications.
    member _.OpenSessionSnapshots() =
        transport.ReadPublication(fun () -> Presentation.openSnapshots presentation)

    /// Current listing rows share one store transaction.
    member _.Snapshots(?includeClosed: bool) =
        snapshotRows includeClosed |> List.map snd

    member _.HostStatus(cancellation) =
        result {
            let now = DateTimeOffset.UtcNow
            let started, running, pending, limit = agent.RuntimeMetrics()

            let elapsed (since: DateTimeOffset) =
                max 0L (int64 (now - since).TotalMilliseconds)

            let length file =
                BackendFiles.observedLength (Path.Combine(store.Directory, file))

            let! sessionsBytes = BackendFiles.treeLength (Path.Combine(store.Directory, "sessions")) cancellation

            let sessions =
                [ for summary in store.ObserveSummaries(includeClosed = false) do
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

                              { task_id = BackendProjection.taskText task.id
                                name = task.name
                                state = state
                                elapsed_ms = task.startedAt |> Option.map elapsed })

                      yield
                          { session = id
                            selector = defaultArg session.selector id
                            parent = session.parent |> Option.map BackendProjection.sessionText
                            title = session.title
                            workdir = session.settings.directory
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
                            tasks = tasks } ]

            return
                { instance = transport.Instance
                  pid = Environment.ProcessId
                  uptime_ms = elapsed started
                  connected_clients = transport.Clients
                  db_bytes = length "agent.sqlite"
                  wal_bytes = length "agent.sqlite-wal"
                  sessions_dir_bytes = sessionsBytes
                  leaf_tasks_running = running
                  leaf_tasks_pending = pending
                  leaf_tasks_limit = limit
                  sessions = sessions }
        }

    member _.FileLength id = fileLength id

    member _.State id = stateOf agent id

    /// Reads the instructions before creating the Session so publication can use the cached context estimate.
    member _.PrepareRootSession
        (
            settings: Settings,
            profile,
            id,
            selector,
            title,
            existing: Session -> Result<Session, string>,
            ?publishImmediately: bool,
            ?budget: int64
        ) =
        let length =
            let available =
                toolCatalog (agent.UnavailableBuiltInTools()) settings.mode (None: SessionId option) false
                |> toolNames

            instructions settings (Set.intersect settings.tools available) profile
            |> String.length

        let publish () = publishSession id

        let create () =
            lock gate (fun () ->
                match store.Session id with
                | Some session -> existing session
                | None ->
                    let key = BackendProjection.sessionText id
                    profile |> Option.iter (fun binding -> channels.BindProfile(key, binding))

                    let removeBinding () =
                        if profile.IsSome then
                            channels.RemoveProfile key

                    let created =
                        try
                            agent.CreateSession(
                                settings,
                                id = id,
                                selector = selector,
                                ?title = title,
                                ?budget = budget,
                                preparedInstructionLength = length
                            )
                        with _ ->
                            removeBinding ()
                            reraise ()

                    match created with
                    | Ok session ->
                        if defaultArg publishImmediately true then
                            publish ()

                        Ok session
                    | Error detail ->
                        removeBinding ()
                        Error detail)

        create, publish

    member _.DiscardNewRootSession id = discardNewRoot id

    member _.SubscriptionTarget(text: string) =
        match store.Session(SessionId text) with
        | Some session -> session.id
        | None -> Selectors.session text

    member _.FindSession(id: SessionId) = store.Session id

    member this.Resolve(text: string) =
        this.FindSession(this.SubscriptionTarget text)
        |> ofOption "Session is unavailable."

    member private _.ReconcileRooms() = router.Reconcile()

    static member Open(directory, configuration, store: Store, transport, services, failed) =
        let channels = ChannelStore.Open store.Directory

        let service =
            try
                new AgentService(directory, configuration, store, channels, transport, services, failed)
            // boundary: A failed constructor cannot transfer ownership of the channel store.
            with _ ->
                (channels :> IDisposable).Dispose()
                reraise ()

        try
            service.ReconcileRooms()
            service
        // boundary: Shut down the completed service if reconciliation fails before accepting clients.
        with _ ->
            (service :> IDisposable).Dispose()
            reraise ()

    interface IDisposable with
        member _.Dispose() = close.Value.GetAwaiter().GetResult()

    interface IAsyncDisposable with
        member _.DisposeAsync() = ValueTask(close.Value)
