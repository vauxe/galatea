namespace Galatea.App

open System
open System.IO
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open System.Text.Json.Nodes
open System.Text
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
                    | true, prior when prior = current -> ()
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
        (startTransport: CancellationToken -> Task<unit>)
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
                    let serving = startTransport transportStop.Token
                    transport <- Some serving
                    let! completed = Task.WhenAny(scheduled, serving)

                    if obj.ReferenceEquals(completed, scheduled) then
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
                let publish notification =
                    let identity =
                        match notification with
                        | Notification.Session value -> Some value.session
                        | Notification.Call value -> Some value.session
                        | Notification.Reply(session, _, _, _, _, _)
                        | Notification.Goal(session, _, _)
                        | Notification.Delta(session, _, _, _, _) -> Some session
                        | _ -> None

                    let source =
                        identity
                        |> Option.bind (fun value -> SessionId.tryParse value |> Result.toOption)
                        |> Option.bind (fun id -> store.Session id |> require)
                        |> Option.map (fun session ->
                            { principal = session.principal
                              channel = session.channel
                              origin = InputOrigin.Principal })

                    transport.Publish(source, notification)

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
                    | RuntimeEvent.SessionChanged session -> publishSession session
                    | RuntimeEvent.Problem(session, detail) ->
                        let source =
                            store.Session session
                            |> require
                            |> Option.map (fun value ->
                                { principal = value.principal
                                  channel = value.channel
                                  origin = InputOrigin.Principal })

                        transport.Publish(source, Notification.Problem { id = None; text = detail })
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
                    let! result = McpTools.mount limits store options
                    let mount = require result

                    mounted.Add(
                        { mount with
                            registrations =
                                mount.registrations
                                |> List.map (fun tool ->
                                    { tool with
                                        isAvailable =
                                            fun binding ->
                                                not options.writes
                                                || ClientBinding.workspaceWritable
                                                    localAuthority
                                                    dynamicExcluded
                                                    notes
                                                    binding }) }
                    )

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

                let tools =
                    tools
                    @ [ DelegateTool.create limits store tools config.presets localAuthority dynamicExcluded ]

                let tools = tools @ [ ToolDiscovery.create limits store tools ]
                catalog <- tools

                let capabilities =
                    ClientCapabilities.catalog skills plugins (List.zip config.mcp (Seq.toList mounted))

                let validateBinding isOperator =
                    ClientBinding.validate
                        config.model
                        localAuthority
                        fileAuthorities
                        (if isOperator then dynamicExcluded else None)
                        tools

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
                          limits = config.limits }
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

                let snapshot session =
                    let basic = ClientPresentation.session store config.context.windowTokens session

                    { basic with
                        context =
                            { basic.context with
                                estimated_tokens = execution.EstimateContext session.id } }

                let publicationGate = obj ()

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

                let processInput (connection: ClientConnection) =
                    task {
                        let source = connection.source
                        let mutable defaultWorkdir: string option = None

                        let optionalText (request: JsonElement) name =
                            match request.TryGetProperty(name: string) with
                            | true, value when value.ValueKind <> JsonValueKind.Null ->
                                if value.ValueKind <> JsonValueKind.String then
                                    invalidOp (name + " must be text.")

                                Some(value.GetString() |> Option.ofObj |> Option.defaultValue "")
                            | _ -> None

                        let number (request: JsonElement) name fallback =
                            match request.TryGetProperty(name: string) with
                            | true, value -> value.GetInt32()
                            | _ -> fallback

                        let visible (session: Session) =
                            connection.isOperator
                            || (session.principal = source.principal && session.channel = source.channel)

                        for session in store.Sessions() |> require |> List.filter visible do
                            lock publicationGate (fun () ->
                                store.Session session.id
                                |> require
                                |> Option.iter (snapshot >> Notification.Session >> connection.send))

                        let reader = LineReader(connection.input, 1_048_576)
                        let mutable reading = true

                        while reading do
                            let! line = reader.Read connection.cancellation

                            match line with
                            | None -> reading <- false
                            | Some(Error detail) -> connection.send (Notification.Problem { id = None; text = detail })
                            | Some(Ok line) ->
                                let request = Protocol.decode 1_048_576 line

                                match request with
                                | Error problem -> connection.send (Notification.Problem problem)
                                | Ok(Request.Initialize(id, workdir)) ->
                                    try
                                        if not connection.isOperator then
                                            invalidOp "Only a local client may initialize its workdir."

                                        if defaultWorkdir.IsSome then
                                            invalidOp "This connection is already initialized."

                                        if
                                            not (Path.IsPathFullyQualified workdir) || not (Directory.Exists workdir)
                                        then
                                            invalidOp "workdir must be an existing absolute directory."

                                        let selected = Path.GetFullPath workdir
                                        defaultWorkdir <- Some selected

                                        connection.send (
                                            Notification.Query(
                                                "ready",
                                                id,
                                                JsonSerializer.SerializeToElement([||]: string array)
                                            )
                                        )
                                    with failure ->
                                        connection.send (Notification.Problem { id = Some id; text = failure.Message })
                                | Ok(Request.Message message) ->
                                    let admitted =
                                        try
                                            if not connection.isOperator && not message.attachments.IsEmpty then
                                                invalidOp "HTTP input cannot upload local file paths."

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
                                                | Some session when visible session -> ()
                                                | _ -> invalidOp "Session is unavailable."

                                            let workingDirectory =
                                                match existing with
                                                | Some session -> session.binding.workingDirectory
                                                | None when connection.isOperator ->
                                                    message.workdir
                                                    |> Option.orElse defaultWorkdir
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "New local Sessions require the client's workdir.")
                                                | None -> config.localRoot |> Option.defaultValue directory

                                            let workspaceScope =
                                                if not config.localEnabled then
                                                    []
                                                elif connection.isOperator then
                                                    [ Path.GetFullPath workingDirectory ]
                                                else
                                                    localAuthority
                                                    |> Option.map (LocalAuthority.root >> List.singleton)
                                                    |> Option.defaultValue []

                                            let scope = workspaceScope @ [ LocalAuthority.root notes ]

                                            let body = Content.text limits message.text |> require

                                            let defaults =
                                                if existing.IsNone && connection.isOperator then
                                                    Config.projectModel directory workingDirectory config.model
                                                    |> require
                                                else
                                                    config.model

                                            let binding =
                                                { model = message.model |> Option.defaultValue defaults.model
                                                  dialect = ProviderJson.dialect config.model
                                                  reasoningEffort =
                                                    message.reasoning_effort |> Option.orElse defaults.reasoningEffort
                                                  workingDirectory = Path.GetFullPath workingDirectory
                                                  tools =
                                                    tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList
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
                                                         Some(
                                                             message.capture
                                                             |> Option.map _.GetRawText()
                                                             |> Option.defaultValue "{}"
                                                         )
                                                     else
                                                         None),
                                                capture =
                                                    (fun () ->
                                                        let current = store.Session target |> require

                                                        if
                                                            current.IsSome
                                                            && (message.model.IsSome || message.reasoning_effort.IsSome)
                                                        then
                                                            invalidOp
                                                                "Model selection is accepted only with a new root selector."

                                                        if current.IsNone then
                                                            if
                                                                not (Path.IsPathFullyQualified workingDirectory)
                                                                || not (Directory.Exists workingDirectory)
                                                            then
                                                                invalidOp
                                                                    "workdir must be an existing absolute directory."

                                                            validateBinding connection.isOperator selectedBinding
                                                            |> require
                                                            |> ignore

                                                        let attachmentDirectory =
                                                            current
                                                            |> Option.map _.binding.workingDirectory
                                                            |> Option.defaultValue workingDirectory

                                                        let digests =
                                                            redeemCaptures
                                                                source
                                                                (if message.session_id.IsSome then
                                                                     Some target
                                                                 else
                                                                     None)
                                                                attachmentDirectory
                                                                message.captures

                                                        Attachments.capture
                                                            limits
                                                            store
                                                            attachmentDirectory
                                                            body
                                                            message.attachments
                                                        |> Result.bind (fun assembled ->
                                                            ClientWorkspace.attachCaptured
                                                                limits
                                                                store
                                                                assembled
                                                                digests))
                                            )
                                        with failure ->
                                            Error failure.Message

                                    match admitted with
                                    | Error detail ->
                                        connection.send (Notification.Problem { id = Some message.id; text = detail })
                                    | Ok receipt ->
                                        connection.send (
                                            Notification.Accepted(
                                                message.id,
                                                SessionId.toText receipt.session,
                                                InputId.toText receipt.input,
                                                receipt.position
                                            )
                                        )

                                        publishSession receipt.session

                                        execution.Wake()

                                | Ok(Request.Rename(id, request)) ->
                                    try
                                        let target =
                                            ProviderJson.stringField request "session_id"
                                            |> SessionId.tryParse
                                            |> Result.mapError (sprintf "%A")
                                            |> require

                                        let session =
                                            store.Session target
                                            |> require
                                            |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")

                                        if not (visible session) then
                                            invalidOp "Session is unavailable."

                                        store.SetSessionTitle(target, ProviderJson.stringField request "title")
                                        |> require
                                        |> ignore

                                        publishSession target

                                        connection.send (
                                            Notification.Query(
                                                "renamed",
                                                id,
                                                JsonSerializer.SerializeToElement
                                                    {| session = SessionId.toText target |}
                                            )
                                        )
                                    with failure ->
                                        connection.send (Notification.Problem { id = Some id; text = failure.Message })
                                | Ok(Request.Control(id, request)) ->
                                    match
                                        ClientControl.admit
                                            limits
                                            store
                                            source
                                            connection.isOperator
                                            (validateBinding connection.isOperator)
                                            id
                                            request
                                    with
                                    | Error detail ->
                                        connection.send (Notification.Problem { id = Some id; text = detail })
                                    | Ok receipt ->
                                        connection.send (
                                            Notification.Accepted(
                                                id,
                                                SessionId.toText receipt.session,
                                                InputId.toText receipt.input,
                                                receipt.position
                                            )
                                        )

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
                                | Ok(Request.Sessions(id, request)) ->
                                    try
                                        let page =
                                            store.ListSessions(
                                                source.principal,
                                                source.channel,
                                                connection.isOperator,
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
                                                         SessionId.tryParse value
                                                         |> Result.mapError (sprintf "%A")
                                                         |> require))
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

                                                        item["state"] <- JsonValue.Create(entry.state)
                                                        item["activity"] <- JsonValue.Create(entry.activity)
                                                        item["priority"] <- JsonValue.Create(entry.priority)
                                                        item["last_activity"] <- JsonValue.Create(entry.lastActivity)
                                                        item)
                                                   cursor = page.continuation |}

                                        connection.send (Notification.Query("sessions", id, result))
                                    with failure ->
                                        connection.send (Notification.Problem { id = Some id; text = failure.Message })
                                | Ok(Request.Recall(id, request)) ->
                                    let result =
                                        try
                                            if optionalText request "view" = Some "content_bytes" then
                                                let target =
                                                    optionalText request "session_id"
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Content read requires session_id.")
                                                    |> SessionId.tryParse
                                                    |> Result.mapError (sprintf "%A")
                                                    |> require

                                                let session =
                                                    store.Session target
                                                    |> require
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Session is unavailable.")

                                                if not (visible session) then
                                                    invalidOp "Session is unavailable."

                                                let digest =
                                                    optionalText request "digest"
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Content read requires digest.")
                                                    |> ContentDigest.tryParse
                                                    |> Result.mapError (sprintf "%A")
                                                    |> require

                                                if not (store.CanReadContent(session.id, digest) |> require) then
                                                    invalidOp "Content is unavailable to this Session."

                                                let reference =
                                                    store.ContentReference digest
                                                    |> require
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Content is unavailable to this Session.")

                                                let offset = number request "offset" 0
                                                let maximum = number request "maximum_bytes" 16_384

                                                if offset < 0 || maximum < 1 || maximum > 16_384 then
                                                    invalidOp "Content read bounds are invalid."

                                                let bytes =
                                                    store.ReadContent(reference, int64 offset, maximum, 16_384)
                                                    |> require

                                                let decode bytes =
                                                    try
                                                        Some(Utf8.decode bytes)
                                                    with :? Text.DecoderFallbackException ->
                                                        None

                                                let mutable page = bytes
                                                let mutable text = decode page

                                                if
                                                    text.IsNone
                                                    && int64 offset + int64 bytes.Length < ExactContentRef.byteLength
                                                        reference
                                                then
                                                    for trim in 1 .. min 3 (bytes.Length - 1) do
                                                        if text.IsNone then
                                                            let candidate = bytes[0 .. bytes.Length - trim - 1]

                                                            match decode candidate with
                                                            | Some value ->
                                                                page <- candidate
                                                                text <- Some value
                                                            | None -> ()

                                                let ending = int64 offset + int64 page.Length

                                                JsonSerializer.SerializeToElement
                                                    {| digest = ContentDigest.toText digest
                                                       media_type = ExactContentRef.mediaType reference
                                                       byte_length = ExactContentRef.byteLength reference
                                                       range_start = int64 offset
                                                       range_end = ending
                                                       complete = ending = ExactContentRef.byteLength reference
                                                       text = text
                                                       base64 = Convert.ToBase64String page |}
                                                |> Ok
                                            elif optionalText request "view" = Some "record_text" then
                                                let target =
                                                    optionalText request "session_id"
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Record text requires session_id.")
                                                    |> SessionId.tryParse
                                                    |> Result.mapError (sprintf "%A")
                                                    |> require

                                                let session =
                                                    store.Session target
                                                    |> require
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Session is unavailable.")

                                                if not (visible session) then
                                                    invalidOp "Session is unavailable."

                                                let identity =
                                                    optionalText request "record"
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Record text requires record.")

                                                let raw =
                                                    if identity.StartsWith("stream:", StringComparison.Ordinal) then
                                                        let parts = identity.Split(':')

                                                        if parts.Length < 3 then
                                                            invalidOp "Record identity is malformed."

                                                        parts[2]
                                                    elif
                                                        identity.StartsWith("input:", StringComparison.Ordinal)
                                                        || identity.StartsWith("call:", StringComparison.Ordinal)
                                                        || identity.StartsWith("attempt:", StringComparison.Ordinal)
                                                    then
                                                        identity.Substring(identity.IndexOf(':') + 1)
                                                    else
                                                        identity

                                                let record =
                                                    store.ConversationRecord(session.id, raw)
                                                    |> require
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Conversation record is unavailable.")

                                                let projections =
                                                    ClientPresentation.conversationEntries session.id true record
                                                    @ ClientPresentation.conversationEntries session.id false record

                                                let selected =
                                                    match optionalText request "entry" with
                                                    | Some entry ->
                                                        projections
                                                        |> List.tryFind (fun item -> item.id = entry)
                                                        |> Option.defaultWith (fun () ->
                                                            invalidOp "Conversation entry is unavailable.")
                                                    | None -> projections.Head

                                                let field = optionalText request "field" |> Option.defaultValue "text"

                                                let readReference (part: HistoryPart) offset count =
                                                    let digest =
                                                        part.digest
                                                        |> Option.defaultWith (fun () ->
                                                            invalidOp "Content digest is missing.")
                                                        |> ContentDigest.tryParse
                                                        |> Result.mapError (sprintf "%A")
                                                        |> require

                                                    if not (store.CanReadContent(session.id, digest) |> require) then
                                                        invalidOp "Content is unavailable to this Session."

                                                    let reference =
                                                        store.ContentReference digest
                                                        |> require
                                                        |> Option.defaultWith (fun () ->
                                                            invalidOp "Content is unavailable.")

                                                    if
                                                        part.byte_length <> Some(ExactContentRef.byteLength reference)
                                                    then
                                                        invalidOp "Retained content length does not match the record."

                                                    store.ReadContent(reference, offset, count, 16_384) |> require

                                                ClientPresentation.recordText
                                                    readReference
                                                    selected
                                                    field
                                                    (int64 (number request "offset" 0))
                                                    (number request "maximum_bytes" 16_384)
                                                |> JsonSerializer.SerializeToElement
                                                |> Ok
                                            elif optionalText request "view" = Some "conversation" then
                                                let target =
                                                    optionalText request "session_id"
                                                    |> Option.orElse (optionalText request "session")
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Conversation requires session_id.")
                                                    |> SessionId.tryParse
                                                    |> Result.mapError (sprintf "%A")
                                                    |> require

                                                let session =
                                                    store.Session target
                                                    |> require
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp "Session is unavailable.")

                                                if not (visible session) then
                                                    invalidOp "Session is unavailable."

                                                let page =
                                                    let anchor =
                                                        optionalText request "around"
                                                        |> Option.map (fun value ->
                                                            if
                                                                value.StartsWith("stream:", StringComparison.Ordinal)
                                                            then
                                                                let parts = value.Split(':')

                                                                if parts.Length < 3 then
                                                                    invalidOp "Conversation anchor is malformed."

                                                                parts[2]
                                                            elif
                                                                value.StartsWith("input:", StringComparison.Ordinal)
                                                                || value.StartsWith("call:", StringComparison.Ordinal)
                                                                || value.StartsWith(
                                                                    "attempt:",
                                                                    StringComparison.Ordinal
                                                                )
                                                                || value.StartsWith("reply:", StringComparison.Ordinal)
                                                            then
                                                                value.Substring(value.IndexOf(':') + 1)
                                                            else
                                                                value)

                                                    let requested = number request "page_size" 20

                                                    if requested < 1 || requested > 32 then
                                                        invalidOp "Conversation page size must be between 1 and 32."

                                                    let mutable size = requested
                                                    let mutable selected = None

                                                    while selected.IsNone do
                                                        let page =
                                                            store.ConversationPage(
                                                                session.id,
                                                                optionalText request "query",
                                                                anchor,
                                                                optionalText request "record",
                                                                optionalText request "cursor",
                                                                size
                                                            )
                                                            |> require

                                                        let detail = optionalText request "record" |> Option.isSome

                                                        let entries =
                                                            page.entries
                                                            |> List.collect (
                                                                ClientPresentation.conversationEntries session.id detail
                                                            )

                                                        let payload =
                                                            JsonSerializer.SerializeToElement
                                                                {| snapshot = page.snapshot
                                                                   entries = entries
                                                                   cursor = page.continuation |}

                                                        if
                                                            Encoding.UTF8.GetByteCount(payload.GetRawText()) <= 900_000
                                                        then
                                                            selected <- Some payload
                                                        elif size > 1 then
                                                            size <- max 1 (size / 2)
                                                        else
                                                            let compact =
                                                                entries
                                                                |> List.map ClientPresentation.compactConversation

                                                            let payload =
                                                                JsonSerializer.SerializeToElement
                                                                    {| snapshot = page.snapshot
                                                                       entries = compact
                                                                       cursor = page.continuation |}

                                                            if
                                                                Encoding.UTF8.GetByteCount(payload.GetRawText()) > 900_000
                                                            then
                                                                invalidOp
                                                                    "Conversation record cannot fit within the notification limit."

                                                            selected <- Some payload

                                                    selected.Value

                                                Ok page
                                            else
                                                let selected = ProviderJson.stringField request "session"
                                                let session = ClientControl.resolveSession store source selected

                                                if not (visible session) then
                                                    invalidOp "Session is unavailable."

                                                RecallTool.query store session.id request
                                        with failure ->
                                            Error failure.Message

                                    match result with
                                    | Ok result -> connection.send (Notification.Query("recall", id, result))
                                    | Error reason ->
                                        connection.send (Notification.Problem { id = Some id; text = reason })
                                | Ok(Request.Workspace(id, request)) ->
                                    let result =
                                        try
                                            if not connection.isOperator then
                                                invalidOp "Workspace requires a local operator."

                                            let textCapture =
                                                optionalText request "operation" = Some "capture"
                                                && fst (request.TryGetProperty "text")

                                            if not config.localEnabled && not textCapture then
                                                invalidOp "Workspace access is disabled."

                                            let session =
                                                optionalText request "session_id"
                                                |> Option.map (fun value ->
                                                    let target =
                                                        SessionId.tryParse value
                                                        |> Result.mapError (sprintf "%A")
                                                        |> require

                                                    let found =
                                                        store.Session target
                                                        |> require
                                                        |> Option.defaultWith (fun () ->
                                                            invalidOp "Session is unavailable.")

                                                    if not (visible found) then
                                                        invalidOp "Session is unavailable."

                                                    found)

                                            let workdir =
                                                session
                                                |> Option.map _.binding.workingDirectory
                                                |> Option.orElse (optionalText request "workdir")
                                                |> Option.orElse defaultWorkdir
                                                |> Option.defaultWith (fun () ->
                                                    invalidOp "Workspace requires a Session or draft workdir.")
                                                |> Path.GetFullPath

                                            if not (Directory.Exists workdir) then
                                                invalidOp "Workspace directory is unavailable."

                                            let authority =
                                                localAuthority
                                                |> Option.defaultWith (fun () ->
                                                    LocalAuthority.tryCreate
                                                        workdir
                                                        (directory :: config.localExcluded)
                                                    |> Result.mapError (sprintf "%A")
                                                    |> require)

                                            let reads =
                                                session
                                                |> Option.map _.binding.readScope
                                                |> Option.defaultValue [ workdir ]

                                            let writes =
                                                session
                                                |> Option.map _.binding.writeScope
                                                |> Option.defaultValue [ workdir ]

                                            ClientWorkspace.handle limits store authority workdir reads writes request
                                            |> Result.map (fun output ->
                                                if optionalText request "operation" = Some "capture" then
                                                    let digest = ProviderJson.stringField output "digest"
                                                    let length = output.GetProperty("byte_length").GetInt64()

                                                    let token =
                                                        issueCapture
                                                            source
                                                            (session |> Option.map _.id)
                                                            workdir
                                                            digest
                                                            length

                                                    let data =
                                                        System.Text.Json.Nodes.JsonNode.Parse(output.GetRawText())
                                                        |> Option.ofObj
                                                        |> Option.defaultWith (fun () ->
                                                            invalidOp "Capture response is empty.")
                                                        |> _.AsObject()

                                                    data["token"] <- System.Text.Json.Nodes.JsonValue.Create token
                                                    JsonSerializer.SerializeToElement data
                                                else
                                                    output)
                                        with failure ->
                                            Error failure.Message

                                    match result with
                                    | Ok output -> connection.send (Notification.Query("workspace", id, output))
                                    | Error detail ->
                                        connection.send (Notification.Problem { id = Some id; text = detail })
                                | Ok(Request.Settings(id, request)) ->
                                    let result =
                                        try
                                            if not connection.isOperator then
                                                Error "Settings require a local operator."
                                            elif optionalText request "operation" = Some "capabilities" then
                                                ClientCapabilities.handle
                                                    store
                                                    tools
                                                    capabilities
                                                    source.principal
                                                    source.channel
                                                    connection.isOperator
                                                    request
                                            else
                                                ClientSettings.handle directory config request
                                        with failure ->
                                            Error failure.Message

                                    match result with
                                    | Ok output -> connection.send (Notification.Query("settings", id, output))
                                    | Error detail ->
                                        connection.send (Notification.Problem { id = Some id; text = detail })


                    }

                return!
                    runLifecycle
                        (fun token -> execution.Run token)
                        (fun token ->
                            transport.Run(
                                processInput,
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

    let private withTransport directory idleExit create cancellation =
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

    let run directory input output cancellation =
        task {
            let! result =
                withTransport directory false (fun _ -> ClientTransports.stdio input output cancellation) cancellation

            return
                result
                |> Result.bind (fun started ->
                    if started then
                        Ok()
                    else
                        Error "Another backend owns this store.")
        }

    let start directory idleExit cancellation =
        withTransport
            directory
            idleExit
            (fun config ->
                let local = ClientTransports.socket directory config.maxClients

                match config.httpInput with
                | None -> local
                | Some http ->
                    try
                        HttpInput.combine local (HttpInput.create http config.maxClients)
                    with failure ->
                        local.Dispose()
                        raise failure)
            cancellation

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
