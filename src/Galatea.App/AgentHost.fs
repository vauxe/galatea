namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

module internal AgentHost =
    let private limits =
        { maxParts = 32
          maxInlineUtf8Bytes = 65_536L
          maxReferencedBytes = 64L * 1024L * 1024L
          maxPreviewUtf8Bytes = 4096L }

    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp error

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

                let model = ProviderFactory.family limits resolveMedia config.model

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
                        (Path.Combine(directory, "skills") :: plugins.skillDirectories)
                        (if config.materializeSkills then
                             Some(
                                 Path.Combine(
                                     config.localRoot
                                     |> Option.defaultWith (fun () ->
                                         invalidOp "Skill materialization requires tools.local.root."),
                                     ".galatea",
                                     "skills"
                                 )
                             )
                         else
                             None)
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
                              (if fileAuthorities.IsEmpty then
                                   None
                               else
                                   Some(ReviewCheck.create limits store fileAuthorities dynamicExcluded config.presets))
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
                                  adapter = ProviderFactory.create limits resolveMedia selected })
                          tools = tools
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

                let presented =
                    Collections.Concurrent.ConcurrentDictionary<SessionId, SessionSnapshot * InputId list>()

                let snapshot session =
                    let basic = ClientPresentation.session store config.context.windowTokens session

                    { basic with
                        context =
                            { basic.context with
                                estimated_tokens = execution.EstimateContext session.id } }

                publishSession <-
                    fun id ->
                        match store.Session id |> require with
                        | None -> ()
                        | Some session ->
                            let basic = ClientPresentation.session store config.context.windowTokens session

                            let inputs =
                                store.PendingInputs id |> require |> List.map (fun (input: Input) -> input.id)

                            let key = basic, inputs

                            match presented.TryGetValue id with
                            | true, prior when prior = key -> ()
                            | _ ->
                                if basic.state = "ended" then
                                    presented.TryRemove id |> ignore
                                else
                                    presented[id] <- key

                                publish (Notification.Session(snapshot session))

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

                execution.Recover()
                cleanHistory ()
                use schedulerStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation)
                let scheduler = execution.Run schedulerStop.Token

                let processInput (connection: ClientConnection) =
                    task {
                        let source = connection.source
                        let mutable defaultWorkdir: string option = None

                        let visible (session: Session) =
                            connection.isOperator
                            || (session.principal = source.principal && session.channel = source.channel)

                        for session in store.Sessions() |> require |> List.filter visible do
                            connection.send (Notification.Session(snapshot session))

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
                                                SessionId.derive [ source.principal; source.channel; message.session ]
                                                |> Result.mapError (sprintf "%A")
                                                |> require

                                            let existing = store.Session target |> require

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

                                            let binding =
                                                { model = config.model.model
                                                  dialect = ProviderJson.dialect config.model
                                                  reasoningEffort = config.model.reasoningEffort
                                                  workingDirectory = Path.GetFullPath workingDirectory
                                                  tools =
                                                    tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList
                                                  readScope = scope
                                                  writeScope = scope }


                                            store.AdmitMessage(
                                                limits,
                                                { requestId = message.id
                                                  selector = message.session
                                                  requestedWorkdir = message.workdir
                                                  source = source
                                                  binding = binding
                                                  content = body },
                                                attachments = message.attachments,
                                                capture =
                                                    (fun () ->
                                                        if (store.Session target |> require).IsNone then
                                                            if
                                                                not (Path.IsPathFullyQualified workingDirectory)
                                                                || not (Directory.Exists workingDirectory)
                                                            then
                                                                invalidOp
                                                                    "workdir must be an existing absolute directory."

                                                            validateBinding connection.isOperator binding
                                                            |> require
                                                            |> ignore

                                                        let attachmentDirectory =
                                                            store.Session target
                                                            |> require
                                                            |> Option.map _.binding.workingDirectory
                                                            |> Option.defaultValue workingDirectory

                                                        Attachments.capture
                                                            limits
                                                            store
                                                            attachmentDirectory
                                                            body
                                                            message.attachments)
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

                                        let session = store.Session receipt.session |> require |> Option.get

                                        publishSession session.id

                                        execution.Wake()

                                        publishSession session.id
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

                                        let session = store.Session receipt.session |> require |> Option.get

                                        publishSession session.id

                                        match store.Goal session.id |> require with
                                        | Some goal when Goals.isOpen goal && not receipt.duplicate ->
                                            publish (
                                                Notification.Goal(
                                                    SessionId.toText session.id,
                                                    receipt.position,
                                                    GoalPresentation.snapshot goal
                                                )
                                            )
                                        | _ -> ()

                                        execution.Wake()
                                | Ok(Request.Sessions id) ->
                                    let sessions =
                                        store.Sessions()
                                        |> require
                                        |> List.filter (fun session -> session.assignment.IsNone && visible session)
                                        |> List.map snapshot

                                    connection.send (
                                        Notification.Query("sessions", id, JsonSerializer.SerializeToElement sessions)
                                    )
                                | Ok(Request.Recall(id, request)) ->
                                    let result =
                                        try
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


                    }

                let! outcome =
                    task {
                        try
                            do!
                                transport.Run(
                                    processInput,
                                    (if idleExit then
                                         Some(fun () -> not execution.HasPendingWork)
                                     else
                                         None),
                                    cancellation
                                )

                            while execution.IsBusy
                                  && not cancellation.IsCancellationRequested
                                  && not scheduler.IsCompleted do
                                do! Task.Delay(20, cancellation)

                            return Ok()
                        with failure ->
                            return Error failure.Message
                    }

                schedulerStop.Cancel()

                try
                    do! scheduler
                with :? OperationCanceledException ->
                    ()

                do! execution.Drain()
                cleanHistory ()
                return outcome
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
                    let! result = runCore directory config store transport idleExit cancellation
                    do! transport.Complete()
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
