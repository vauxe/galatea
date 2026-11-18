namespace Galatea.App

open System
open System.IO
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol
open ResultWorkflow

module internal AgentHost =
    type private HostEvent =
        | ExecutionEvent of RuntimeEvent
        | ApprovalChanged of CallId

    /// Adopt a successful mount before cancellation can abandon startup.
    let registerMount
        (resources: ResizeArray<string * (unit -> unit)>)
        (cancellation: CancellationToken)
        prefix
        (mount: MountedTools)
        =
        resources.Add("MCP " + prefix, mount.close)
        cancellation.ThrowIfCancellationRequested()

    let private limits =
        { maxParts = 32
          maxInlineUtf8Bytes = ClientLimits.maxMessageUtf8Bytes
          maxReferencedBytes = 64L * 1024L * 1024L
          maxPreviewUtf8Bytes = 4096L }


    let acceptedWorkIncomplete (accepted: Set<string>) (statuses: SessionStatus list) =
        let byId =
            statuses |> List.map (fun status -> status.session.id, status) |> Map.ofList

        let rec belongs (session: Session) =
            accepted.Contains(SessionId.toText session.id)
            || (session.assignment
                |> Option.exists (fun assignment ->
                    byId
                    |> Map.tryFind assignment.parent
                    |> Option.exists (fun parent -> belongs parent.session)))

        statuses
        |> List.exists (fun status ->
            let state = status.state

            belongs status.session
            && (status.question.IsSome
                || state = SessionState.Paused
                || state = SessionState.Stopped
                || state = SessionState.Blocked
                || (status.goal |> Option.exists Goal.isOpen)
                || (status.session.assignment.IsSome && state <> SessionState.Ended)))

    /// Stable text of a tool declaration, so printing format changes cannot alter a stored identity.
    let private declarationIdentity (declaration: ToolDeclaration) =
        Canonical.encodeFields
            [ declaration.name
              declaration.description
              ExactText.value declaration.inputSchema
              declaration.contractKey ]

    let private historyLimit (report: RetentionReport option) =
        Notification.HistoryLimit(report |> Option.map _.retainedBytes)

    // Sample and enqueue under one lock so concurrent metadata changes cannot
    // publish an older snapshot last. The projection is read-only and its
    // context estimate comes from the prepared cache.
    let sessionPublisher
        (gate: obj)
        (snapshot: SessionId -> SessionSnapshot option)
        (publish: SessionSnapshot -> unit)
        =
        let presented = Dictionary<SessionId, SessionSnapshot>()

        fun id ->
            lock gate (fun () ->
                match snapshot id with
                | None -> ()
                | Some current ->
                    match presented.TryGetValue id with
                    | true, prior when { prior with revision = 0L } = { current with revision = 0L } -> ()
                    | _ ->
                        if current.state = SessionRunState.Ended then
                            presented.Remove id |> ignore
                        else
                            presented[id] <- current

                        publish current)

    // Run owns recovery and draining. Join it on every exit path before Store
    // can be disposed, and stop accepting clients if scheduling fails.
    let runLifecycle
        (startScheduler: CancellationToken -> Task<unit>)
        (startTransport: (exn -> unit) -> CancellationToken -> Task<Result<unit, string>>)
        (waitForIdle: CancellationToken -> Task<unit>)
        (cleanHistory: unit -> unit)
        (cancellation: CancellationToken)
        =
        task {
            use schedulerStop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            use transportStop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            let mutable scheduler: Task<unit> option = None
            let mutable transport: Task<Result<unit, string>> option = None
            let mutable result = Ok()

            let fatal =
                TaskCompletionSource<exn>(TaskCreationOptions.RunContinuationsAsynchronously)

            // This is the host lifecycle boundary. It joins every owner, then reports the first failure,
            // including a StoreFailure from a request handler, as text for the host exit.
            let recordFailure (failure: exn) =
                match result with
                | Ok() -> result <- Error failure.Message
                | Error _ -> ()

            let recordError message =
                match result with
                | Ok() -> result <- Error message
                | Error _ -> ()

            try
                cleanHistory ()
                let scheduled = startScheduler schedulerStop.Token
                scheduler <- Some scheduled

                if scheduled.IsCompleted then
                    do! scheduled

                    if not cancellation.IsCancellationRequested then
                        recordError "Execution stopped before accepting clients."
                elif not cancellation.IsCancellationRequested then
                    let serving =
                        startTransport (fun error -> fatal.TrySetResult error |> ignore) transportStop.Token

                    transport <- Some serving
                    let! completed = Task.WhenAny [| scheduled :> Task; serving :> Task; fatal.Task :> Task |]

                    if obj.ReferenceEquals(completed, fatal.Task) then
                        raise fatal.Task.Result
                    elif obj.ReferenceEquals(completed, scheduled) then
                        do! scheduled

                        if not cancellation.IsCancellationRequested then
                            recordError "Execution stopped while accepting clients."
                    else
                        let! served =
                            task {
                                try
                                    return! serving
                                with :? OperationCanceledException as failure when
                                    transportStop.IsCancellationRequested
                                    && failure.CancellationToken = transportStop.Token ->
                                    return Ok()
                            }

                        match served with
                        | Error detail -> recordError detail
                        | Ok() ->
                            // EOF awaits committed work changes and physical completion signals.
                            use idleStop = CancellationTokenSource.CreateLinkedTokenSource cancellation

                            try
                                let waiting = waitForIdle idleStop.Token
                                let! _ = Task.WhenAny(waiting :> Task, scheduled :> Task)

                                if waiting.IsCompleted then
                                    do! waiting
                            with :? OperationCanceledException when cancellation.IsCancellationRequested ->
                                ()

                            idleStop.Cancel()

                            if scheduled.IsCompleted then
                                do! scheduled

                                if not cancellation.IsCancellationRequested then
                                    recordError "Execution stopped before client work finished."

            // boundary: Host run loop records primary fault so ordered transport and scheduler shutdown still execute.
            with failure ->
                recordFailure failure

            // Cancel can invoke throwing adapter callbacks. Still join both owners.
            try
                transportStop.Cancel()
            // boundary: Transport cancellation callback faults are recorded without skipping scheduler cancellation.
            with failure ->
                recordFailure failure

            try
                schedulerStop.Cancel()
            // boundary: Scheduler cancellation callback faults are recorded without skipping task joins.
            with failure ->
                recordFailure failure

            match transport with
            | Some serving ->
                try
                    match! serving with
                    | Ok() -> ()
                    | Error detail -> recordError detail
                with
                | :? OperationCanceledException as failure when
                    transportStop.IsCancellationRequested
                    && failure.CancellationToken = transportStop.Token
                    ->
                    ()
                // boundary: Transport join records unexpected failure while continuing to join the scheduler.
                | failure -> recordFailure failure
            | None -> ()

            match scheduler with
            | Some scheduled ->
                try
                    // Runtime handles expected loop cancellation itself. Any error
                    // here, including cancellation from Drain, remains observable.
                    do! scheduled
                // boundary: Scheduler join records drain or runtime faults while continuing final history cleanup.
                with failure ->
                    recordFailure failure
            | None -> ()

            try
                cleanHistory ()
            // boundary: Final history cleanup records failure into the host outcome instead of masking earlier errors.
            with failure ->
                recordFailure failure

            return result
        }

    let private mediaResolver (store: Store) =
        let resolveMedia reference =
            if ExactContentRef.byteLength reference <= limits.maxReferencedBytes then
                store.ReadContent(
                    reference,
                    0L,
                    int (max 1L (ExactContentRef.byteLength reference)),
                    int limits.maxReferencedBytes
                )
            else
                Error "Media exceeds the content size limit."

        resolveMedia

    let private notificationSink (store: Store) publish publishSession summarize =
        let notify =
            function
            | RuntimeEvent.HistoryLimit report -> publish (historyLimit report)
            | RuntimeEvent.SessionChanged session -> publishSession session
            | RuntimeEvent.Notice input -> publish (ClientProjection.notice input)
            | RuntimeEvent.Problem(session, detail) ->
                publish (
                    Notification.Problem
                        { id = None
                          session = Some(SessionId.toText session)
                          text = detail }
                )
            | RuntimeEvent.Delta delta ->
                publish (
                    Notification.Delta(
                        SessionId.toText delta.session,
                        CallId.toText delta.turn,
                        delta.reasoning,
                        delta.text
                    )
                )
            | RuntimeEvent.CallChanged(call, _, _)
            | RuntimeEvent.Reply(call, _, _) when not (store.IsCurrentPathCall call |> Result.defaultWith invalidOp) ->
                ()
            | RuntimeEvent.CallChanged(call, observation, state) ->
                publish (
                    Notification.Call(
                        ClientProjection.call limits summarize call observation state
                        |> ClientProjection.withApproval (store.ToolApproval call.id |> Result.defaultWith invalidOp)
                    )
                )

            | RuntimeEvent.Reply(call, observation, bodies) ->
                ClientProjection.replies call.session observation bodies |> List.iter publish

        notify

    let private fileBoundary directory (config: HostConfiguration) =
        result {
            let excluded = directory :: config.localExcluded
            let! notes = AgentContext.activateNotes directory config.notesRoot

            let! workspace =
                match config.localRoot with
                | Some root ->
                    HostFileAuthority.tryCreate root excluded
                    |> Result.mapError _.Message
                    |> Result.map WorkspaceAccess.Root
                | None -> Ok WorkspaceAccess.WorkingDirectory

            return
                { workspace = workspace
                  excluded = excluded
                  notes = notes }
        }

    let private activatePlugins directory (config: HostConfiguration) publish =
        AgentPlugins.activate (Path.Combine(directory, "plugins")) config.plugins
        |> Result.mapError _.Message
        |> Result.map (fun plugins ->
            for notice in plugins.notices do
                publish (
                    Notification.Problem
                        { id = None
                          session = None
                          text = notice.selection + "/" + notice.subject + ": " + notice.reason }
                )

            plugins)

    let private activateSkills directory (plugins: PluginActivation) (store: Store) publish =
        Skills.activate
            (Path.Combine(directory, "skills")
             :: (plugins.plugins |> List.choose _.skillsDirectory))
            limits
            store
        |> Result.mapError _.Message
        |> Result.map (fun skills ->
            for notice in skills.notices do
                publish (
                    Notification.Problem
                        { id = None
                          session = None
                          text = notice.source + ": " + notice.reason }
                )

            skills)

    let private mountTools (config: HostConfiguration) resources (store: Store) (cancellation: CancellationToken) =
        let rec collect activated unavailable remaining =
            task {
                cancellation.ThrowIfCancellationRequested()

                match remaining with
                | [] -> return Ok(List.rev activated, List.rev unavailable)
                | options :: rest ->
                    let! mounted = McpTools.mount limits store options cancellation

                    match mounted with
                    | Ok mount ->
                        registerMount resources cancellation options.prefix mount
                        return! collect ((options, mount) :: activated) unavailable rest
                    | Error reason ->
                        cancellation.ThrowIfCancellationRequested()

                        if options.required then
                            return Error("Required MCP " + options.prefix + ": " + reason)
                        else
                            return! collect activated ((options, reason) :: unavailable) rest
            }

        collect [] [] config.mcp

    let private mountShell
        (config: HostConfiguration)
        (sandbox: DockerSandboxBinding option)
        reviewer
        store
        (resources: ResizeArray<_>)
        approvalChanged
        =
        if sandbox.IsSome || config.hostExecution then
            let environment = sandbox |> Option.map ExecutionEnvironment.createDocker

            let bounds =
                { ShellLimits.defaults with
                    bufferedOutputBytes = limits.maxReferencedBytes }

            Shell.createWithHost bounds limits environment config.hostExecution reviewer store
            |> Result.mapError _.Message
            |> Result.map (fun mount ->
                mount.approvalChanged.Add approvalChanged
                resources.Add("shell", mount.close)
                Some(mount, environment))
        else
            Ok None

    let private protectTools
        (config: HostConfiguration)
        store
        authorization
        (activatedMounts: seq<McpMountOptions * MountedTools>)
        (tools: ToolAdapter list)
        =
        let externalAuthorities =
            activatedMounts
            |> Seq.collect (fun (options, mounted) ->
                mounted.registrations
                |> Seq.map (fun adapter ->
                    let boundary =
                        match options.transport with
                        | McpMountTransport.Http(_, url) ->
                            let endpoint =
                                UriBuilder(url, UserName = "", Password = "", Query = "", Fragment = "")

                            "HTTP MCP mount "
                            + options.prefix
                            + " at "
                            + endpoint.Uri.GetLeftPart(UriPartial.Path)
                        | McpMountTransport.Stdio(_, command, _) ->
                            "Local MCP mount "
                            + options.prefix
                            + " running "
                            + command
                            + " with the backend account permissions."

                    adapter.declaration.name, (boundary, McpMountOptions.identityText options)))
            |> Map.ofSeq

        let protect () =
            tools
            |> List.map (fun adapter ->
                let name = adapter.declaration.name
                let external = Map.tryFind name externalAuthorities

                let access =
                    config.toolAccess
                    |> Map.tryFind name
                    |> Option.defaultValue (
                        if external.IsSome then
                            ToolAccess.ReviewCall
                        else
                            ToolAccess.Allow
                    )

                let boundary, binding =
                    external
                    |> Option.defaultValue (
                        "Configured built-in tool "
                        + name
                        + "; its adapter and selected execution environment enforce resource access.",
                        "builtin"
                    )

                let authority =
                    { declaration = adapter.declaration
                      boundary =
                        boundary
                        + " Task authorization covers all valid arguments to this tool, not a narrower path or object inferred from arguments."
                      identity =
                        ContentDigest.compute (Utf8.encode (binding + "\n" + declarationIdentity adapter.declaration))
                        |> ContentDigest.toText }

                ToolAuthorizationPolicy.protect limits store authorization access authority adapter)


        match
            config.toolAccess
            |> Map.toSeq
            |> Seq.tryFind (fun (name, _) -> tools |> List.exists (fun tool -> tool.declaration.name = name) |> not)
        with
        | Some(name, _) -> Error("Authorization policy names an unavailable tool: " + name)
        | None -> Ok(protect ())

    let private createExecution
        (config: HostConfiguration)
        store
        model
        tools
        prefix
        notify
        (shellMount: (Shell.Mount * ExecutionEnvironment option) option)
        =
        let execution =
            Execution(
                store,
                { context = config.context
                  contentLimits = limits
                  model = model
                  tools = tools
                  prefix = prefix

                  notify = notify
                  clock = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                  operationTimeout = config.operationTimeout
                  inlineResultBytes = config.inlineResultBytes

                  limits = config.limits },
                ?historyBytes = config.historyBytes,
                preservesReplay = ProviderFactory.preservesReplay config.model,
                closeChild =
                    (match shellMount with
                     | Some(mount, _) -> mount.closeOwner
                     | None -> fun _ _ -> Task.FromResult(Ok()))
            )

        execution

    let private sessionSnapshots
        (config: HostConfiguration)
        (store: Store)
        (execution: Execution)
        (transport: ClientTransport)
        (providers: ProviderFactory.Scope)
        summarize
        publish
        =
        let publicationGate = transport.PublicationGate
        let instance = transport.Instance
        let mutable snapshotRevision = 0L

        let snapshotById id =
            lock publicationGate (fun () ->
                // List queries may have sampled this Session before another
                // client changed it. Read the current projection before stamping it.
                let status = store.SessionStatus id |> Result.defaultWith invalidOp |> Option.get

                let basic =
                    ClientProjection.session limits summarize config.context.windowTokens status

                let estimate = execution.EstimateContext status.session.id
                snapshotRevision <- snapshotRevision + 1L

                { basic with
                    instance = instance
                    revision = snapshotRevision
                    context =
                        { basic.context with
                            estimated_tokens = estimate } })

        let snapshot (session: Session) = snapshotById session.id

        let publishSession =
            sessionPublisher
                publicationGate
                (fun id ->
                    let current = snapshotById id

                    if current.state = SessionRunState.Ended then
                        providers.ForgetSession id

                    Some current)
                (Notification.Session >> publish)

        snapshot, publishSession

    let private serveClients
        (backend: BackendRequests.Backend)
        (store: Store)
        (execution: Execution)
        (transport: ClientTransport)
        snapshot
        =
        let instance = transport.Instance

        fun failed token ->
            transport.Run(
                { request = ClientHandlers.respond (BackendRequests.handle backend)
                  failed = failed
                  waitForCompletion =
                    fun admitted cancellation ->
                        task {
                            let accepted = Set.ofList admitted

                            if not accepted.IsEmpty then
                                do! execution.WaitForIdle cancellation

                            cancellation.ThrowIfCancellationRequested()

                            let unfinished =
                                store.Sessions()
                                |> Result.defaultWith invalidOp
                                |> List.map (fun session ->
                                    store.SessionStatus session.id |> Result.defaultWith invalidOp |> Option.get)
                                |> acceptedWorkIncomplete accepted

                            return
                                if unfinished || (not accepted.IsEmpty && execution.HasPendingWork) then
                                    Error
                                        "Accepted work is incomplete: it needs input, resources, or explicit recovery."
                                else
                                    Ok()
                        }
                  snapshots =
                    fun () ->
                        [ yield
                              Notification.Host
                                  { instance = instance
                                    mode = transport.Mode }
                          yield!
                              store.Sessions()
                              |> Result.defaultWith invalidOp
                              |> List.map (snapshot >> Notification.Session)
                          yield historyLimit execution.HistoryLimit ] },
                token
            )

    let private workspaceTools
        (config: HostConfiguration)
        store
        (shellMount: (Shell.Mount * ExecutionEnvironment option) option)
        =
        let workspaceTools =
            shellMount
            |> Option.map (fun (mount, environment) ->
                mount.adapter
                :: (environment
                    |> Option.map (fun value -> ViewImageTool.create limits store value config.model)
                    |> Option.toList))
            |> Option.defaultValue []

        workspaceTools

    let private runConfigured
        directory
        (config: HostConfiguration)
        (store: Store)
        (transport: ClientTransport)
        resources
        quitAgent
        drainAfterClientExit
        cancellation
        =
        task {
            let publish notification = transport.Publish notification

            store.AbandonRunning(limits, Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            |> Result.defaultWith invalidOp

            let resolveMedia = mediaResolver store

            use providers = new ProviderFactory.Scope(config.limits.maxProviderTurns)

            // Construct producers before their dependencies, then subscribe before any work starts.
            let notifications = Event<HostEvent>()
            let notify = ExecutionEvent >> notifications.Trigger
            let approvalChanged = ApprovalChanged >> notifications.Trigger

            let prepared =
                result {
                    let! model = providers.Family limits resolveMedia config.model
                    let! fileAccess = fileBoundary directory config

                    let! sandbox =
                        config.sandbox
                        |> traverseOption (fun configuration ->
                            DockerSandbox.activate directory configuration |> Result.mapError _.Message)

                    let! plugins = activatePlugins directory config publish
                    let! skills = activateSkills directory plugins store publish
                    return model, fileAccess, sandbox, plugins, skills
                }

            match prepared with
            | Error detail -> return Error detail
            | Ok(model, fileAccess, sandbox, plugins, skills) ->
                let prefix (session: Session) =
                    AgentContext.prefix
                        limits
                        directory
                        fileAccess
                        (sandbox |> Option.map DockerSandbox.workspace)
                        (store.RootWorkingDirectory session.id |> Result.defaultWith invalidOp)
                        session

                let! mounted = mountTools config resources store cancellation

                match mounted with
                | Error detail -> return Error detail
                | Ok(activatedMounts, unavailableMounts) ->
                    let reviewer =
                        if config.approvalMode = ApprovalMode.Model then
                            Some(
                                ToolApprovalReviewer.createWithLimits
                                    config.reviewLimits
                                    limits
                                    config.model.contextWindow
                                    model
                                    store
                            )
                        else
                            None

                    let authorization = ToolAuthorizationCoordinator(store, reviewer, approvalChanged)

                    let preparedTools =
                        result {
                            let! shellMount = mountShell config sandbox reviewer store resources approvalChanged
                            let workspaceTools = workspaceTools config store shellMount

                            let tools =
                                [ ContentTool.create limits store ]
                                @ workspaceTools
                                @ Option.toList skills.registration
                                @ (activatedMounts |> List.collect (fun (_, mount) -> mount.registrations))
                                @ [ DelegateTool.create limits store config.presets
                                    QuestionTool.create limits store ]

                            // Summaries follow arguments independently of authorization policy.
                            let summarize = ToolAdapter.summarizer tools
                            let! tools = protectTools config store authorization activatedMounts tools
                            return shellMount, summarize, tools
                        }

                    match preparedTools with
                    | Error detail -> return Error detail
                    | Ok(shellMount, summarize, tools) ->
                        let capabilities =
                            ClientCapabilities.catalog skills plugins activatedMounts unavailableMounts

                        let validateBinding = BindingValidation.validate config.model tools
                        store.ConfigureContent config.contentBytes

                        let execution = createExecution config store model tools prefix notify shellMount

                        let snapshot, publishSession =
                            sessionSnapshots config store execution transport providers summarize publish

                        let publishRuntime = notificationSink store publish publishSession summarize

                        use _notifications =
                            notifications.Publish.Subscribe (function
                                | ExecutionEvent event -> publishRuntime event
                                | ApprovalChanged id ->
                                    let call, observation, state, approval =
                                        store.ToolExecutionStatus id |> Result.defaultWith invalidOp

                                    publish (
                                        Notification.Call(
                                            ClientProjection.call limits summarize call (Some observation) state
                                            |> ClientProjection.withApproval approval
                                        )
                                    )

                                    publishSession call.session)

                        let cleanHistory () =
                            match store.CleanHistory(defaultArg config.historyBytes Int64.MaxValue, 128) with
                            | Ok _ -> ()
                            | Error detail ->
                                publish (
                                    Notification.Problem
                                        { id = None
                                          session = None
                                          text = "History cleanup: " + detail }
                                )

                        let backend: BackendRequests.Backend =
                            { directory = directory
                              config = config
                              limits = limits
                              store = store
                              execution = execution
                              tools = tools
                              summarize = summarize
                              capabilities = capabilities
                              fileAccess = fileAccess
                              validateBinding = validateBinding
                              snapshot = snapshot
                              publishSession = publishSession
                              quitAgent = quitAgent }

                        return!
                            runLifecycle
                                (fun token -> execution.Run token)
                                (serveClients backend store execution transport snapshot)
                                (fun token ->
                                    if drainAfterClientExit then
                                        execution.WaitForIdle token
                                    else
                                        Task.FromResult())
                                cleanHistory
                                cancellation
        }

    let private runCore
        directory
        (config: HostConfiguration)
        (store: Store)
        (transport: ClientTransport)
        drainAfterClientExit
        (cancellation: CancellationToken)
        =
        task {
            use shutdown = new CancellationTokenSource()
            let quitGate = obj ()
            let mutable quitCancellation = Task.CompletedTask

            let quitAgent () =
                lock quitGate (fun () ->
                    store.StopAdmission()

                    if not shutdown.IsCancellationRequested then
                        quitCancellation <- shutdown.CancelAsync())

            use _externalStop = cancellation.Register quitAgent
            let cancellation = shutdown.Token

            let resources = ResizeArray<string * (unit -> unit)>()
            // Host boundary: failures become text so resources still close. A StoreFailure is rethrown afterwards.
            let storeFailure: exn option ref = ref None

            let boundary (failure: exn) =
                match failure with
                | :? StoreFailure -> storeFailure.Value <- Some failure
                | _ -> ()

                failure.Message

            let! outcome =
                task {
                    try
                        return!
                            runConfigured
                                directory
                                config
                                store
                                transport
                                resources
                                quitAgent
                                drainAfterClientExit
                                cancellation
                    with
                    | :? OperationCanceledException as failure when
                        cancellation.IsCancellationRequested && failure.CancellationToken = cancellation
                        ->
                        return Ok()
                    // boundary: Configured host run converts uncaught faults into Result before closing owned resources.
                    | failure -> return Error(boundary failure)
                }

            let! cancellationFailure =
                task {
                    try
                        let pending = lock quitGate (fun () -> quitCancellation)
                        do! pending.WaitAsync ResourceCleanup.timeout
                        return []
                    // boundary: Quit-cancellation join retains failure text so ResourceCleanup still closes all resources.
                    with failure ->
                        return [ "Host cancellation: " + boundary failure ]
                }

            let! failures = ResourceCleanup.close ResourceCleanup.timeout (List.ofSeq resources)

            match storeFailure.Value with
            | Some failure -> return raise failure
            | None -> return ResourceCleanup.combine outcome (cancellationFailure @ failures)
        }

    let private withTransportCore directory drainAfterClientExit create cancellation =
        task {
            try
                AgentDirectory.initialize directory

                let configuredStore =
                    result {
                        let! config = Config.load directory
                        let! owned = Store.tryOpenDirectory (Path.Combine(directory, "store"))
                        return config, owned
                    }

                match configuredStore with
                | Error detail -> return Error detail
                | Ok(_, None) -> return Ok false
                | Ok(config, Some owned) ->
                    use store = owned

                    use transport: ClientTransport = create config
                    let! outcome = runCore directory config store transport drainAfterClientExit cancellation
                    let mutable result = outcome

                    try
                        do! transport.Complete()
                    with
                    | :? StoreFailure as failure -> raise failure
                    // boundary: Transport completion retains failure if the host succeeded without masking an earlier error.
                    | failure ->
                        match result with
                        | Ok() -> result <- Error failure.Message
                        | Error _ -> ()

                    return result |> Result.map (fun () -> true)
            with
            | :? StoreFailure as failure -> return raise failure
            // boundary: Entry point of the host; every non-StoreFailure fault becomes the text that Program reports.
            | failure -> return Error failure.Message
        }

    let internal withTransport directory create cancellation =
        withTransportCore directory true create cancellation

    let standalone directory create cancellation =
        withTransportCore directory false create cancellation

    let start directory ready cancellation =
        withTransportCore
            directory
            false
            (fun config -> HttpInput.create directory config.maxClients ready)
            cancellation

    let serve directory cancellation =
        task {
            let! result = start directory ignore cancellation

            return
                result
                |> Result.bind (fun started ->
                    if started then
                        Ok()
                    else
                        Error "Another backend owns this store.")
        }
