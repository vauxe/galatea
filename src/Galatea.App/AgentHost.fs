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

module internal AgentHost =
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
            let state = SessionRunState.ofRuntime status.state

            belongs status.session
            && (status.question.IsSome
                || state = SessionRunState.Paused
                || state = SessionRunState.Stopped
                || state = SessionRunState.Blocked
                || (status.goal |> Option.exists Goal.isOpen)
                || (status.session.assignment.IsSome && state <> SessionRunState.Ended)))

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
        (startTransport: (exn -> unit) -> CancellationToken -> Task<unit>)
        (isBusy: unit -> bool)
        (cleanHistory: unit -> unit)
        (cancellation: CancellationToken)
        =
        task {
            use schedulerStop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            use transportStop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            let mutable scheduler: Task<unit> option = None
            let mutable transport: Task<unit> option = None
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
                        try
                            do! serving
                        with :? OperationCanceledException as failure when
                            transportStop.IsCancellationRequested
                            && failure.CancellationToken = transportStop.Token ->
                            ()

                        // EOF waits for immediately executable work.
                        // Bounded polling needs no cancellable delay that could turn
                        // a normal external stop into a synthetic host failure.
                        while not cancellation.IsCancellationRequested
                              && not scheduled.IsCompleted
                              && isBusy () do
                            do! Task.Delay 20

                        if scheduled.IsCompleted then
                            do! scheduled

                            if not cancellation.IsCancellationRequested then
                                recordError "Execution stopped before client work finished."

            with failure ->
                recordFailure failure

            // Cancel can invoke throwing adapter callbacks. Still join both owners.
            try
                transportStop.Cancel()
            with failure ->
                recordFailure failure

            try
                schedulerStop.Cancel()
            with failure ->
                recordFailure failure

            match transport with
            | Some serving ->
                try
                    do! serving
                with
                | :? OperationCanceledException as failure when
                    transportStop.IsCancellationRequested
                    && failure.CancellationToken = transportStop.Token
                    ->
                    ()
                | failure -> recordFailure failure
            | None -> ()

            match scheduler with
            | Some scheduled ->
                try
                    // Runtime handles expected loop cancellation itself. Any error
                    // here, including cancellation from Drain, remains observable.
                    do! scheduled
                with failure ->
                    recordFailure failure
            | None -> ()

            try
                cleanHistory ()
            with failure ->
                recordFailure failure

            return result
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
                        let publish notification = transport.Publish notification

                        store.AbandonRunning(limits, Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                        |> Result.defaultWith invalidOp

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

                        use providers = new ProviderFactory.Scope(config.limits.maxProviderTurns)
                        let model = providers.Family limits resolveMedia config.model

                        let mutable publishSession: SessionId -> unit = ignore

                        let mutable summarize: ToolRequest -> string option -> CallSummary =
                            CallSummary.generic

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
                            | RuntimeEvent.Reply(call, _, _) when
                                not (store.IsCurrentPathCall call |> Result.defaultWith invalidOp)
                                ->
                                ()
                            | RuntimeEvent.CallChanged(call, observation, state) ->
                                publish (
                                    Notification.Call(
                                        ClientProjection.call limits summarize call observation state
                                        |> ClientProjection.withApproval (
                                            store.ToolApproval call.id |> Result.defaultWith invalidOp
                                        )
                                    )
                                )

                            | RuntimeEvent.Reply(call, observation, bodies) ->
                                ClientProjection.replies call.session observation bodies |> List.iter publish

                        let excluded = directory :: config.localExcluded
                        let notes = AgentContext.activateNotes directory config.notesRoot

                        let fileAccess =
                            { workspace =
                                match config.localEnabled, config.localRoot with
                                | false, _ -> WorkspaceAccess.Disabled
                                | true, Some root ->
                                    HostFileAuthority.tryCreate root excluded
                                    |> Result.mapError _.Message
                                    |> Result.defaultWith invalidOp
                                    |> WorkspaceAccess.Root
                                | true, None -> WorkspaceAccess.WorkingDirectory
                              excluded = excluded
                              notes = notes }

                        let sandbox =
                            config.sandbox
                            |> Option.map (fun configuration ->
                                DockerSandbox.activate directory configuration
                                |> Result.mapError _.Message
                                |> Result.defaultWith invalidOp)

                        let prefix (session: Session) =
                            AgentContext.prefix
                                limits
                                directory
                                fileAccess
                                (sandbox |> Option.map DockerSandbox.workspace)
                                (store.RootWorkingDirectory session.id |> Result.defaultWith invalidOp)
                                session

                        let plugins =
                            AgentPlugins.activate (Path.Combine(directory, "plugins")) config.plugins
                            |> Result.mapError _.Message
                            |> Result.defaultWith invalidOp

                        for notice in plugins.notices do
                            publish (
                                Notification.Problem
                                    { id = None
                                      session = None
                                      text = notice.selection + "/" + notice.subject + ": " + notice.reason }
                            )

                        let skills =
                            Skills.activate
                                (Path.Combine(directory, "skills")
                                 :: (plugins.plugins |> List.choose _.skillsDirectory))
                                limits
                                store
                            |> Result.mapError _.Message
                            |> Result.defaultWith invalidOp

                        for notice in skills.notices do
                            publish (
                                Notification.Problem
                                    { id = None
                                      session = None
                                      text = notice.source + ": " + notice.reason }
                            )

                        let mounted = ResizeArray<MountedTools>()
                        let activatedMounts = ResizeArray<McpMountOptions * MountedTools>()
                        let unavailableMounts = ResizeArray<McpMountOptions * string>()

                        for options in config.mcp do
                            cancellation.ThrowIfCancellationRequested()

                            let! result = McpTools.mount limits store options cancellation

                            match result with
                            | Ok mount ->
                                registerMount resources cancellation options.prefix mount
                                mounted.Add mount
                                activatedMounts.Add(options, mount)
                            | Error _ when cancellation.IsCancellationRequested ->
                                cancellation.ThrowIfCancellationRequested()
                            | Error reason when options.required ->
                                invalidOp ("Required MCP " + options.prefix + ": " + reason)
                            | Error reason -> unavailableMounts.Add(options, reason)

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

                        let approvalChanged id =
                            let call, observation, state, approval =
                                store.ToolExecutionStatus id |> Result.defaultWith invalidOp

                            publish (
                                Notification.Call(
                                    ClientProjection.call limits summarize call (Some observation) state
                                    |> ClientProjection.withApproval approval
                                )
                            )

                            publishSession call.session

                        let authorization = ToolAuthorizationCoordinator(store, reviewer, approvalChanged)

                        let shellMount =
                            if sandbox.IsSome || config.hostExecution then
                                let environment = sandbox |> Option.map ExecutionEnvironment.createDocker

                                let bounds =
                                    { ShellLimits.defaults with
                                        bufferedOutputBytes = limits.maxReferencedBytes }

                                let mount =
                                    Shell.createWithHost bounds limits environment config.hostExecution reviewer store
                                    |> Result.mapError _.Message
                                    |> Result.defaultWith invalidOp

                                mount.approvalChanged.Add approvalChanged

                                resources.Add("shell", mount.close)
                                Some(mount, environment)
                            else
                                None

                        let workspaceTools =
                            shellMount
                            |> Option.map (fun (mount, environment) ->
                                mount.adapter
                                :: (environment
                                    |> Option.map (fun value -> ViewImageTool.create limits store value config.model)
                                    |> Option.toList))
                            |> Option.defaultValue []

                        let tools =
                            [ ContentTool.create limits store ]
                            @ workspaceTools
                            @ Option.toList skills.registration
                            @ (mounted |> Seq.collect _.registrations |> Seq.toList)

                        let tools =
                            tools
                            @ [ DelegateTool.create limits store config.presets
                                QuestionTool.create limits store ]

                        let externalAuthorities =
                            activatedMounts
                            |> Seq.collect (fun (options, mounted) ->
                                mounted.registrations
                                |> Seq.map (fun adapter ->
                                    let boundary =
                                        match options.transport with
                                        | McpMountTransport.Http(_, url) ->
                                            let endpoint =
                                                UriBuilder(
                                                    url,
                                                    UserName = "",
                                                    Password = "",
                                                    Query = "",
                                                    Fragment = ""
                                                )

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

                        for KeyValue(name, _) in config.toolAccess do
                            if not (tools |> List.exists (fun tool -> tool.declaration.name = name)) then
                                invalidOp ("Authorization policy names an unavailable tool: " + name)

                        let tools =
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
                                        ContentDigest.compute (
                                            Utf8.encode (binding + "\n" + declarationIdentity adapter.declaration)
                                        )
                                        |> ContentDigest.toText }

                                ToolAuthorizationPolicy.protect limits store authorization access authority adapter)

                        let capabilities =
                            ClientCapabilities.catalog
                                skills
                                plugins
                                (Seq.toList activatedMounts)
                                (Seq.toList unavailableMounts)

                        let validateBinding = BindingValidation.validate config.model tools
                        summarize <- ToolAdapter.summarizer tools

                        store.ConfigureContent config.contentBytes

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
                                closeChild =
                                    (match shellMount with
                                     | Some(mount, _) -> mount.closeOwner
                                     | None -> fun _ _ -> Task.FromResult(Ok()))
                            )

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

                        publishSession <-
                            sessionPublisher
                                publicationGate
                                (fun id ->
                                    let current = snapshotById id

                                    if current.state = SessionRunState.Ended then
                                        providers.ForgetSession id

                                    Some current)
                                (Notification.Session >> publish)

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
                                (fun failed token ->
                                    transport.Run(
                                        { request = ClientHandlers.respond (BackendRequests.handle backend)
                                          failed = failed
                                          waitForCompletion =
                                            fun admitted cancellation ->
                                                task {
                                                    let accepted = Set.ofList admitted

                                                    while not accepted.IsEmpty && execution.IsBusy do
                                                        do! Task.Delay(20, cancellation)

                                                    cancellation.ThrowIfCancellationRequested()

                                                    let unfinished =
                                                        store.Sessions()
                                                        |> Result.defaultWith invalidOp
                                                        |> List.map (fun session ->
                                                            store.SessionStatus session.id
                                                            |> Result.defaultWith invalidOp
                                                            |> Option.get)
                                                        |> acceptedWorkIncomplete accepted

                                                    return
                                                        if
                                                            unfinished
                                                            || (not accepted.IsEmpty && execution.HasPendingWork)
                                                        then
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
                                    ))
                                (fun () -> drainAfterClientExit && execution.IsBusy)
                                cleanHistory
                                cancellation
                    with
                    | :? OperationCanceledException as failure when
                        cancellation.IsCancellationRequested && failure.CancellationToken = cancellation
                        ->
                        return Ok()
                    | failure -> return Error(boundary failure)
                }

            let! cancellationFailure =
                task {
                    try
                        let pending = lock quitGate (fun () -> quitCancellation)
                        do! pending.WaitAsync ResourceCleanup.timeout
                        return []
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
                let config = Config.load directory |> Result.defaultWith invalidOp

                match
                    Store.tryOpenDirectory (Path.Combine(directory, "store"))
                    |> Result.defaultWith invalidOp
                with
                | None -> return Ok false
                | Some owned ->
                    use store = owned

                    use transport: ClientTransport = create config
                    let! outcome = runCore directory config store transport drainAfterClientExit cancellation
                    let mutable result = outcome

                    try
                        do! transport.Complete()
                    with
                    | :? StoreFailure as failure -> raise failure
                    | failure ->
                        match result with
                        | Ok() -> result <- Error failure.Message
                        | Error _ -> ()

                    return result |> Result.map (fun () -> true)
            with
            | :? StoreFailure as failure -> return raise failure
            // Entry point of the host: every other failure becomes the text that Program reports.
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
