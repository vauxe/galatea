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
    let private limits =
        { maxParts = 32
          maxInlineUtf8Bytes = ClientLimits.maxMessageUtf8Bytes
          maxReferencedBytes = 64L * 1024L * 1024L
          maxPreviewUtf8Bytes = 4096L }

    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp error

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
                        if current.state = "ended" then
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

            let recordFailure (failure: exn) =
                match result with
                | Ok() -> result <- Error failure.Message
                | Error _ -> ()

            try
                cleanHistory ()
                let scheduled = startScheduler schedulerStop.Token
                scheduler <- Some scheduled

                if scheduled.IsCompleted then
                    do! scheduled

                    if not cancellation.IsCancellationRequested then
                        invalidOp "Execution stopped before accepting clients."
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
                            invalidOp "Execution stopped while accepting clients."
                    else
                        try
                            do! serving
                        with :? OperationCanceledException as failure when
                            transportStop.IsCancellationRequested
                            && failure.CancellationToken = transportStop.Token ->
                            ()

                        // EOF waits for immediately executable work, not future timers.
                        // Bounded polling needs no cancellable delay that could turn
                        // a normal external stop into a synthetic host failure.
                        while not cancellation.IsCancellationRequested
                              && not scheduled.IsCompleted
                              && isBusy () do
                            do! Task.Delay 20

                        if scheduled.IsCompleted then
                            do! scheduled

                            if not cancellation.IsCancellationRequested then
                                invalidOp "Execution stopped before client work finished."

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
        idleExit
        (cancellation: CancellationToken)
        =
        task {
            try
                let publish notification = transport.Publish notification

                store.AbandonRunning(limits, Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                |> require

                let resolveMedia session reference =
                    match store.CanReadContent(session, ExactContentRef.digest reference) with
                    | Ok true when ExactContentRef.byteLength reference <= limits.maxReferencedBytes ->
                        store.ReadContent(
                            reference,
                            0L,
                            int (max 1L (ExactContentRef.byteLength reference)),
                            int limits.maxReferencedBytes
                        )
                    | _ -> Error "Media is unavailable or outside this Session's content access."

                let providers = ProviderFactory.Scope()
                let model = providers.Family limits resolveMedia config.model

                let mutable publishSession: SessionId -> unit = ignore

                let notify =
                    function
                    | RuntimeEvent.HistoryLimit report -> publish (historyLimit report)
                    | RuntimeEvent.SessionChanged session -> publishSession session
                    | RuntimeEvent.Control input -> publish (ClientPresentation.control input)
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
                                AttemptId.toText delta.attempt,
                                delta.reasoning,
                                delta.text
                            )
                        )
                    | RuntimeEvent.CallChanged(call, attempt, state) ->
                        publish (Notification.Call(ClientPresentation.call limits call attempt state))
                        publishSession call.session
                    | RuntimeEvent.Reply(call, attempt, bodies) ->
                        ClientPresentation.replies call.session attempt bodies |> List.iter publish

                let excluded = directory :: config.localExcluded
                let notes = AgentContext.activateNotes directory config.notesRoot

                let fileAccess =
                    { workspace =
                        match config.localEnabled, config.localRoot with
                        | false, _ -> WorkspaceAccess.Disabled
                        | true, Some root ->
                            LocalAuthority.tryCreate root excluded
                            |> Result.mapError (sprintf "%A")
                            |> require
                            |> WorkspaceAccess.Root
                        | true, None -> WorkspaceAccess.SessionScopes
                      excluded = excluded
                      notes = notes }

                let prefix = AgentContext.prefix limits directory fileAccess

                let plugins =
                    AgentPlugins.activate (Path.Combine(directory, "plugins")) config.plugins
                    |> Result.mapError (sprintf "%A")
                    |> require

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
                    |> Result.mapError (sprintf "%A")
                    |> require

                for notice in skills.notices do
                    publish (
                        Notification.Problem
                            { id = None
                              session = None
                              text = notice.source + ": " + notice.reason }
                    )

                let mounted = ResizeArray<MountedTools>()

                use _mounts =
                    { new IDisposable with
                        member _.Dispose() =
                            for mount in mounted do
                                mount.close () }

                for options in config.mcp do
                    let! result = McpTools.mount limits store (ClientBinding.workspaceWritable fileAccess) options

                    mounted.Add(require result)

                let shell =
                    config.sandbox
                    |> Option.map (fun configuration ->
                        let local =
                            match fileAccess.workspace with
                            | WorkspaceAccess.Root root -> root
                            | WorkspaceAccess.Disabled -> invalidOp "The sandbox requires local file authority."
                            | WorkspaceAccess.SessionScopes ->
                                LocalAuthority.tryCreate configuration.workspace excluded
                                |> Result.mapError (sprintf "%A")
                                |> require

                        let binding =
                            DockerSandbox.activate directory configuration
                            |> Result.mapError (sprintf "%A")
                            |> require

                        let authority =
                            ShellAuthority.tryCreateDocker binding local
                            |> Result.mapError (sprintf "%A")
                            |> require

                        let bounds =
                            ShellWorkerLimits.tryCreate 65_536L 65_536L limits.maxReferencedBytes 65_536 60_000 64
                            |> Result.mapError (sprintf "%A")
                            |> require

                        Shell.create bounds FileTools.limits limits authority store
                        |> Result.mapError (sprintf "%A")
                        |> require)

                let mutable catalog = []

                let tools =
                    BuiltinTools.create limits store (fun () -> catalog)
                    @ [ RecallTool.create limits store; TimerTool.create limits store ]
                    @ FileTools.create limits store fileAccess
                    @ (shell |> Option.map fst |> Option.toList)
                    @ Option.toList skills.registration
                    @ (mounted |> Seq.collect _.registrations |> Seq.toList)

                let checks =
                    if config.checks.IsEmpty then
                        []
                    else
                        [ CheckTool.create
                              (shell |> Option.map snd)
                              (Some(ReviewCheck.create limits store fileAccess config.presets))
                              limits
                              store
                              (mounted |> Seq.collect _.registrations |> Seq.toList)
                              config.checks ]

                store.ConfigureChecks(config.checks |> Map.keys |> Set.ofSeq)
                let tools = tools @ checks

                let tools = tools @ [ DelegateTool.create limits store tools config.presets ]

                let tools = tools @ [ ToolDiscovery.create limits store tools ]
                catalog <- tools

                let capabilities =
                    ClientCapabilities.catalog skills plugins (List.zip config.mcp (Seq.toList mounted))

                let validateBinding = ClientBinding.validate config.model fileAccess tools

                let execution =
                    Execution(
                        store,
                        { context = config.context
                          contentLimits = limits
                          model = model
                          compactionModel =
                            config.compactionModel
                            |> Option.map (fun selected ->
                                { model = selected.model
                                  reasoningEffort = selected.reasoningEffort
                                  windowTokens = selected.contextWindow
                                  adapter = providers.Create limits resolveMedia selected })
                          tools = tools
                          toolPublication = BuiltinTools.publication
                          prefix = prefix
                          presentation = AgentContext.presentation limits store notes
                          notify = notify
                          clock = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                          attemptTimeout = config.attemptTimeout
                          inlineResultBytes = config.inlineResultBytes
                          resultWindow = config.resultWindow
                          limits = config.limits },
                        ?historyBytes = config.historyBytes
                    )

                let publicationGate = transport.PublicationGate
                let instance = transport.Instance
                let mutable snapshotRevision = 0L

                let snapshot (session: Session) =
                    lock publicationGate (fun () ->
                        // List queries may have sampled this Session before another
                        // client changed it. Read the current projection before stamping it.
                        let status = store.SessionStatus session.id |> require |> Option.get
                        let basic = ClientPresentation.session config.context.windowTokens status
                        let estimate = execution.EstimateContext status.session.id
                        snapshotRevision <- snapshotRevision + 1L

                        { basic with
                            instance = instance
                            revision = snapshotRevision
                            context =
                                { basic.context with
                                    estimated_tokens = estimate } })

                publishSession <-
                    sessionPublisher
                        publicationGate
                        (fun id -> store.Session id |> require |> Option.map snapshot)
                        (Notification.Session >> publish)

                let cleanHistory () =
                    config.historyBytes
                    |> Option.iter (fun maximum ->
                        match store.CleanHistory(maximum, 128) with
                        | Ok _ -> ()
                        | Error detail ->
                            publish (
                                Notification.Problem
                                    { id = None
                                      session = None
                                      text = "History cleanup: " + detail }
                            ))

                let backend: BackendRequests.Backend =
                    { directory = directory
                      config = config
                      limits = limits
                      store = store
                      execution = execution
                      tools = tools
                      capabilities = capabilities
                      fileAccess = fileAccess
                      validateBinding = validateBinding
                      captures = BackendRequests.CaptureGrants()
                      snapshot = snapshot
                      publishSession = publishSession }

                return!
                    runLifecycle
                        (fun token -> execution.Run token)
                        (fun failed token ->
                            transport.Run(
                                { request = ClientHandlers.respond (BackendRequests.handle backend)
                                  failed = failed
                                  snapshots =
                                    fun () ->
                                        [ yield!
                                              store.Sessions()
                                              |> require
                                              |> List.map (snapshot >> Notification.Session)
                                          yield historyLimit execution.HistoryLimit ] },
                                (if idleExit then
                                     Some(fun () -> not execution.HasPendingWork)
                                 else
                                     None),
                                token
                            ))
                        (fun () -> execution.IsBusy)
                        cleanHistory
                        cancellation
            with failure ->
                return Error failure.Message
        }

    let internal withTransport directory idleExit create cancellation =
        task {
            try
                AgentDirectory.initialize directory
                let config = Config.load directory |> require

                match Store.tryOpenDirectory (Path.Combine(directory, "store")) |> require with
                | None -> return Ok false
                | Some owned ->
                    use store = owned

                    use transport: ClientTransport = create config
                    let! outcome = runCore directory config store transport idleExit cancellation
                    let mutable result = outcome

                    try
                        do! transport.Complete()
                    with failure ->
                        match result with
                        | Ok() -> result <- Error failure.Message
                        | Error _ -> ()

                    return result |> Result.map (fun () -> true)
            with failure ->
                return Error failure.Message
        }

    let start directory idleExit cancellation =
        withTransport directory idleExit (fun config -> HttpInput.create directory config.maxClients) cancellation

    let serve directory cancellation =
        task {
            let! result = start directory false cancellation

            return
                result
                |> Result.bind (fun started ->
                    if started then
                        Ok()
                    else
                        Error "Another backend owns this store.")
        }
