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
                    | RuntimeEvent.Problem(_, detail) -> publish (Notification.Problem { id = None; text = detail })
                    | RuntimeEvent.GoalChanged(session, position, goal) ->
                        publish (Notification.Goal(SessionId.toText session, position, GoalPresentation.snapshot goal))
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

                let reply (call: Call) (attempt: Attempt) body _ =
                    task {
                        let origin =
                            store.OriginAttempt(call.parent) |> require |> Option.map AttemptId.toText

                        match call.target with
                        | CallTarget.Reply(_, Some goal) ->
                            publish (
                                Notification.Goal(
                                    SessionId.toText call.session,
                                    attempt.position,
                                    GoalPresentation.snapshot goal
                                )
                            )
                        | _ ->
                            publish (
                                Notification.Reply(
                                    SessionId.toText call.session,
                                    CallId.toText call.id,
                                    attempt.position,
                                    Content.preview body,
                                    call.parent |> Option.map CallId.toText,
                                    origin
                                )
                            )

                        return CallOutcome.Returned None
                    }

                let localAuthority =
                    if config.localEnabled && config.localRoot.IsSome then
                        Some(
                            LocalAuthority.tryCreate config.localRoot.Value (directory :: config.localExcluded)
                            |> Result.mapError (sprintf "%A")
                            |> require
                        )
                    else
                        None

                let notes = AgentContext.activateNotes directory config.notesRoot
                let fileAuthorities = Option.toList localAuthority @ [ notes ]

                let dynamicExcluded =
                    if config.localEnabled && config.localRoot.IsNone then
                        Some(directory :: config.localExcluded)
                    else
                        None

                let prefix =
                    AgentContext.prefix limits directory localAuthority dynamicExcluded (LocalAuthority.root notes)

                let plugins =
                    AgentPlugins.activate (Path.Combine(directory, "plugins")) config.plugins
                    |> Result.mapError (sprintf "%A")
                    |> require

                for notice in plugins.notices do
                    publish (
                        Notification.Problem
                            { id = None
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
                              text = notice.source + ": " + notice.reason }
                    )

                let mounted = ResizeArray<MountedTools>()

                use _mounts =
                    { new IDisposable with
                        member _.Dispose() =
                            for mount in mounted do
                                mount.close () }

                for options in config.mcp do
                    let! result =
                        McpTools.mount
                            limits
                            store
                            (ClientBinding.workspaceWritable localAuthority dynamicExcluded notes)
                            options

                    mounted.Add(require result)

                let shell =
                    config.sandbox
                    |> Option.map (fun configuration ->
                        let local =
                            localAuthority
                            |> Option.defaultWith (fun () ->
                                if not config.localEnabled then
                                    invalidOp "The sandbox requires local file authority."

                                LocalAuthority.tryCreate configuration.workspace (directory :: config.localExcluded)
                                |> Result.mapError (sprintf "%A")
                                |> require)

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
                    @ FileTools.create limits store fileAuthorities dynamicExcluded
                    @ (shell |> Option.map fst |> Option.toList)
                    @ Option.toList skills.registration
                    @ (mounted |> Seq.collect _.registrations |> Seq.toList)

                let checks =
                    if config.checks.IsEmpty then
                        []
                    else
                        [ CheckTool.create
                              (shell |> Option.map snd)
                              (Some(ReviewCheck.create limits store fileAuthorities dynamicExcluded config.presets))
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

                let validateBinding =
                    ClientBinding.validate config.model localAuthority fileAuthorities dynamicExcluded tools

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
                          reply = reply
                          notify = notify
                          clock = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                          attemptTimeout = config.attemptTimeout
                          inlineResultBytes = config.inlineResultBytes
                          resultWindow = config.resultWindow
                          limits = config.limits },
                        ?historyBytes = config.historyBytes
                    )

                let captureGate = obj ()

                let captureGrants =
                    Dictionary<string, InputSource * SessionId option * string * string * int64>()

                let captureOrder = Queue<string>()
                let mutable capturedBytes = 0L

                let issueCapture source target workdir digest byteLength =
                    lock captureGate (fun () ->
                        while captureOrder.Count >= 128 || capturedBytes + byteLength > 64L * 1024L * 1024L do
                            if captureOrder.Count = 0 then
                                invalidOp "Capture is too large for the pending capture limit."

                            let old = captureOrder.Dequeue()

                            match captureGrants.TryGetValue old with
                            | true, (_, _, _, _, length) ->
                                capturedBytes <- capturedBytes - length
                                captureGrants.Remove old |> ignore
                            | _ -> ()

                        let token = Guid.NewGuid().ToString("N")
                        captureGrants[token] <- source, target, workdir, digest, byteLength
                        captureOrder.Enqueue token
                        capturedBytes <- capturedBytes + byteLength
                        token)

                let redeemCaptures source target workdir tokens =
                    lock captureGate (fun () ->
                        tokens
                        |> List.map (fun token ->
                            match captureGrants.TryGetValue token with
                            | true, (owner, selected, directory, digest, _) when
                                owner = source && selected = target && directory = workdir
                                ->
                                digest
                            | _ -> invalidOp "Captured reference is unavailable for this message target."))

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
                                      text = "History cleanup: " + detail }
                            ))

                let processRequest request =
                    let source = ClientTransports.operatorSource

                    match request with
                    | Request.Message message ->
                        let receipt =
                            let target =
                                match message.session_id, message.session with
                                | Some text, None ->
                                    SessionId.tryParse text |> Result.mapError (sprintf "%A") |> require
                                | None, Some selector ->
                                    SessionId.derive [ source.principal; source.channel; selector ]
                                    |> Result.mapError (sprintf "%A")
                                    |> require
                                | _ -> invalidOp "Exactly one message target is required."

                            let existing = store.Session target |> require

                            if message.session_id.IsSome then
                                match existing with
                                | Some _ -> ()
                                | _ -> invalidOp "Session is unavailable."

                            let workingDirectory =
                                match existing with
                                | Some session -> session.binding.workingDirectory
                                | None ->
                                    message.workdir
                                    |> Option.defaultWith (fun () ->
                                        invalidOp "New Sessions require an explicit workdir.")

                            let workspaceScope =
                                if config.localEnabled then
                                    [ Path.GetFullPath workingDirectory ]
                                else
                                    []

                            let scope = workspaceScope @ [ LocalAuthority.root notes ]

                            let body = Content.text limits message.text |> require

                            let defaults =
                                if existing.IsNone then
                                    Config.projectModel directory workingDirectory config.model |> require
                                else
                                    config.model

                            let binding =
                                { model = message.model |> Option.defaultValue defaults.model
                                  dialect = ProviderJson.dialect config.model
                                  reasoningEffort = message.reasoning_effort |> Option.orElse defaults.reasoningEffort
                                  workingDirectory = Path.GetFullPath workingDirectory
                                  tools = tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList
                                  readScope = scope
                                  writeScope = scope }

                            let selectedBinding =
                                existing |> Option.map _.binding |> Option.defaultValue binding

                            let selector =
                                message.session
                                |> Option.orElse (existing |> Option.map _.selector)
                                |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

                            store.AdmitMessage(
                                limits,
                                { requestId = message.id
                                  selector = selector
                                  requestedWorkdir = message.workdir
                                  source = source
                                  binding = selectedBinding
                                  content = body },
                                attachments = message.attachments,
                                captures = message.captures,
                                ?requestedModel = message.model,
                                ?requestedReasoningEffort = message.reasoning_effort,
                                ?target = (if message.session_id.IsSome then Some target else None),
                                ?contextOnly =
                                    (if message.context_only then
                                         Some(message.capture |> Option.map _.GetRawText() |> Option.defaultValue "{}")
                                     else
                                         None),
                                capture =
                                    (fun () ->
                                        let current = store.Session target |> require

                                        if
                                            current.IsSome && (message.model.IsSome || message.reasoning_effort.IsSome)
                                        then
                                            invalidOp "Model selection is accepted only with a new root selector."

                                        if current.IsNone then
                                            if
                                                not (Path.IsPathFullyQualified workingDirectory)
                                                || not (Directory.Exists workingDirectory)
                                            then
                                                invalidOp "workdir must be an existing absolute directory."

                                            validateBinding selectedBinding |> require |> ignore

                                        let attachmentDirectory =
                                            current
                                            |> Option.map _.binding.workingDirectory
                                            |> Option.defaultValue workingDirectory

                                        let digests =
                                            redeemCaptures
                                                source
                                                (if message.session_id.IsSome then Some target else None)
                                                attachmentDirectory
                                                message.captures

                                        Attachments.capture limits store attachmentDirectory body message.attachments
                                        |> Result.bind (fun assembled ->
                                            ClientWorkspace.attachCaptured limits store assembled digests))
                            )
                            |> require

                        publishSession receipt.session

                        execution.Wake()

                        Notification.Accepted(
                            message.id,
                            SessionId.toText receipt.session,
                            InputId.toText receipt.input,
                            receipt.position
                        )

                    | Request.Rename(id, request) ->
                        let target =
                            request.session_id
                            |> SessionId.tryParse
                            |> Result.mapError (sprintf "%A")
                            |> require

                        store.SetSessionTitle(target, request.title) |> require |> ignore

                        publishSession target

                        Notification.Query(
                            "renamed",
                            id,
                            JsonSerializer.SerializeToElement {| session = SessionId.toText target |}
                        )
                    | Request.Control(id, control) ->
                        let receipt =
                            ClientControl.admit limits store source validateBinding id control |> require

                        publishSession receipt.session

                        match store.Goal receipt.session |> require with
                        | Some goal when Goals.isOpen goal && not receipt.duplicate ->
                            publish (
                                Notification.Goal(
                                    SessionId.toText receipt.session,
                                    receipt.position,
                                    GoalPresentation.snapshot goal
                                )
                            )
                        | _ -> ()

                        execution.Wake()

                        Notification.Accepted(
                            id,
                            SessionId.toText receipt.session,
                            InputId.toText receipt.input,
                            receipt.position
                        )
                    | Request.Execute(_, RequestOperation.Control _, _) -> invalidOp "Controls require typed requests."
                    | Request.Sessions(id, request) ->
                        let page =
                            store.ListSessions(
                                source.principal,
                                source.channel,
                                true,
                                request.include_ended,
                                request.query,
                                request.directory,
                                request.state,
                                request.cursor,
                                defaultArg request.page_size 30,
                                attentionOnly = request.attention_only,
                                ?sessionId =
                                    (request.session_id
                                     |> Option.map (fun value ->
                                         SessionId.tryParse value |> Result.mapError (sprintf "%A") |> require))
                            )
                            |> require

                        let result =
                            JsonSerializer.SerializeToElement
                                {| entries =
                                    page.sessions
                                    |> List.map (fun entry ->
                                        let node =
                                            JsonSerializer.SerializeToNode(snapshot entry.session)
                                            |> Option.ofObj
                                            |> Option.defaultWith (fun () ->
                                                invalidOp "Session snapshot is unavailable.")

                                        let item = node :?> JsonObject

                                        item["activity"] <- JsonValue.Create(entry.activity)
                                        item["priority"] <- JsonValue.Create(entry.priority)
                                        item["last_activity"] <- JsonValue.Create(entry.lastActivity)
                                        item)
                                   cursor = page.continuation |}

                        Notification.Query("sessions", id, result)
                    | Request.ReadHistory(id, request) ->
                        Notification.Query("recall", id, ClientRecall.read store request)
                    | Request.Execute(id, RequestOperation.Recall, request) ->
                        Notification.Query("recall", id, ClientRecall.handle store source request)
                    | Request.Execute(id, RequestOperation.Workspace operation, request) ->
                        let output =
                            let textCapture =
                                operation = WorkspaceOperation.Capture && fst (request.TryGetProperty "text")

                            if not config.localEnabled && not textCapture then
                                invalidOp "Workspace access is disabled."

                            let session =
                                ProviderJson.optionalString request "session_id"
                                |> Option.map (fun value ->
                                    let target = SessionId.tryParse value |> Result.mapError (sprintf "%A") |> require

                                    store.Session target
                                    |> require
                                    |> Option.defaultWith (fun () -> invalidOp "Session is unavailable."))

                            let workdir =
                                session
                                |> Option.map _.binding.workingDirectory
                                |> Option.orElse (ProviderJson.optionalString request "workdir")
                                |> Option.defaultWith (fun () ->
                                    invalidOp "Workspace requires a Session or draft workdir.")
                                |> fun value ->
                                    if not (Path.IsPathFullyQualified value) then
                                        invalidOp "Workspace workdir must be absolute."

                                    Path.GetFullPath value

                            if not (Directory.Exists workdir) then
                                invalidOp "Workspace directory is unavailable."

                            let authority =
                                localAuthority
                                |> Option.defaultWith (fun () ->
                                    LocalAuthority.tryCreate workdir (directory :: config.localExcluded)
                                    |> Result.mapError (sprintf "%A")
                                    |> require)

                            let reads =
                                session |> Option.map _.binding.readScope |> Option.defaultValue [ workdir ]

                            let writes =
                                session |> Option.map _.binding.writeScope |> Option.defaultValue [ workdir ]

                            ClientWorkspace.handle limits store authority workdir reads writes operation request
                            |> Result.map (fun output ->
                                if operation = WorkspaceOperation.Capture then
                                    let digest = ProviderJson.stringField output "digest"
                                    let length = output.GetProperty("byte_length").GetInt64()

                                    let token = issueCapture source (session |> Option.map _.id) workdir digest length

                                    let data =
                                        System.Text.Json.Nodes.JsonNode.Parse(output.GetRawText())
                                        |> Option.ofObj
                                        |> Option.defaultWith (fun () -> invalidOp "Capture response is empty.")
                                        |> _.AsObject()

                                    data["token"] <- System.Text.Json.Nodes.JsonValue.Create token
                                    JsonSerializer.SerializeToElement data
                                else
                                    output)
                            |> require

                        Notification.Query("workspace", id, output)
                    | Request.Execute(id, RequestOperation.Settings operation, request) ->
                        let result =
                            if operation = SettingsOperation.Capabilities then
                                ClientCapabilities.handle store tools capabilities request
                            else
                                ClientSettings.handle directory config operation request

                        Notification.Query("settings", id, require result)

                return!
                    runLifecycle
                        (fun token -> execution.Run token)
                        (fun failed token ->
                            transport.Run(
                                { request = ClientHandlers.respond processRequest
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

                    for principal, channel in store.SessionSources() |> require do
                        let owner = ClientTransports.operatorSource

                        if principal <> owner.principal || channel <> owner.channel then
                            invalidOp
                                "This store contains unsupported Session sources. Use a separate application directory for single-user operation."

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
