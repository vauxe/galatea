namespace Galatea.App.Backend

open System
open System.Buffers.Binary
open System.Collections.Concurrent
open System.Security.Cryptography
open System.Text
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Agent
open Galatea.App
open Galatea.App.Common
open Galatea.App.Transport
open Galatea.App.Common.ResultWorkflow

/// Owns the core host for one transport and the backend's presentation state. The state is one immutable
/// `Presentation` value in a single cell; every change is a pure transition applied under the publication
/// gate, so samples and publications keep their order. Every durable fact is read from the store.
type internal AgentService
    (
        directory: string,
        config: HostConfiguration,
        store: Store,
        transport: ClientTransport,
        services: Services,
        quit: unit -> unit
    ) as this =
    let model, tools = services.model, services.tools
    let gate = transport.PublicationGate
    let rulesGate = obj ()
    let sessions = store.Sessions()
    let buildInstructions = AgentInstructions.build directory config
    let instructionLengths = ConcurrentDictionary<string, int>()

    let prepareInstructions workdir =
        instructionLengths.GetOrAdd(workdir, fun path -> (buildInstructions path).Length)
        |> ignore

    do
        sessions
        |> List.iter (fun session -> prepareInstructions session.settings.directory)

    // Selectors persist with their Sessions; reload them so names survive a restart.
    let mutable presentation =
        sessions
        |> List.fold
            (fun presentation session ->
                match BackendFiles.readSelector (store.SessionDirectory session.id) with
                | Some selector -> Presentation.remember session.id selector presentation
                | None -> presentation)
            Presentation.empty

    /// Permission rules from the user configuration; an "always allow" answer replaces them with the saved file's
    /// rules. Decisions read the current value.
    let mutable rules = config.permissions.rules

    /// The allow rules that would cover exactly one call of an adapter tool, as configuration text.
    let suggest (session, directory) name arguments =
        tools
        |> List.tryFind (fun adapter -> adapter.spec.name = name)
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

    let toolCatalog =
        [ for tool in tools do
              tool.spec.name, (tool.spec, tool.source)
          for spec in Host.BuiltInTools do
              spec.name, (spec, "Galatea") ]
        |> Map.ofList

    let toolNames = toolCatalog |> Map.keys |> Set.ofSeq

    let liveHosts () =
        try
            BackendDiscovery.list directory
            |> Result.defaultValue []
            |> List.map (fun (record: HostRecord) -> record.Instance)
            |> Set.ofList
        with
        // An unreadable or malformed registry record leaves the owner unknown; snapshots still publish.
        | :? IOException
        | :? InvalidDataException
        | :? UnauthorizedAccessException -> Set.empty

    /// Another live host recorded as running the Session's root, when this host does not run it.
    let ownerOf (agent: Host) (live: Lazy<Set<string>>) (session: Session) =
        if agent.Owns session.root then
            None
        else
            Ownership.Holder(store, session.root)
            |> Option.filter (fun holder -> holder <> transport.Instance && live.Value.Contains holder)

    let stateOf (agent: Host) id =
        agent.State id |> Option.defaultValue SessionState.Idle

    let observe (agent: Host) id =
        store.Observe id
        |> Option.map (fun (session, log, tasks) ->
            let stepping = agent.IsStepping id

            { view = BackendProjection.ofLog session log tasks
              state = Loop.sessionState session tasks stepping
              stepping = stepping
              owner = None })

    let observeOwner agent live id =
        observe agent id
        |> Option.map (fun observed ->
            { observed with
                owner = ownerOf agent live observed.view.session })

    let fileLength id =
        let folder = store.SessionDirectory id
        fun (FileRef relative) -> BackendFiles.length (Path.Combine(folder, relative))

    /// Applies a pure transition to the presentation state.
    let transition (change: Presentation -> 'Result * Presentation) =
        lock gate (fun () ->
            let result, next = change presentation
            presentation <- next
            result)

    let publishAll notifications =
        notifications |> List.iter transport.Publish

    let hostConfig =
        { HostConfig.defaults model tools with
            instructions =
                fun session ->
                    let workdir = session.settings.directory
                    let instructions = buildInstructions workdir
                    instructionLengths[workdir] <- instructions.Length
                    instructions
            rules = fun () -> Volatile.Read(&rules)
            classifier = Some(AutoClassifier.ofModel model)
            contextWindow = fun _ -> config.model.contextWindow
            reservedOutput = config.model.maxOutputTokens
            holder = Some transport.Instance
            publish = fun event -> this.OnEvent event }

    let agent = new Host(store, hostConfig)
    let mutable disposed = false

    let context: ProjectionContext =
        { instance = transport.Instance
          // A display subject: the command or path exactly as the call wrote it.
          subject = fun _ arguments -> CallArguments.displaySubject arguments
          suggest = suggest
          estimateContext =
            fun session path ->
                match instructionLengths.TryGetValue session.settings.directory with
                | true, length -> Some(agent.EstimateContext(session, path, length))
                | false, _ -> None
          // Compaction runs when the request plus the reserved output reaches the window, so clients
          // measure context against the input budget that remains.
          contextWindow = config.model.contextWindow - config.model.maxOutputTokens }

    let publishSession id =
        lock gate (fun () ->
            observeOwner agent (lazy (liveHosts ())) id
            |> Option.iter (fun observed -> transition (Presentation.session context observed) |> publishAll))

    member private _.OnEvent event =
        lock gate (fun () ->
            let id = Presentation.sessionOf event

            let observed =
                if Presentation.observes event presentation then
                    observeOwner agent (lazy (liveHosts ())) id
                else
                    None

            transition (Presentation.event context (fileLength id) event observed)
            |> publishAll)

    member _.Host = agent

    member _.Store = store

    member _.Config = config

    member _.Directory = directory

    member _.Context = context

    /// Saves allow rules in the user configuration and applies the saved rules to later decisions.
    member _.AllowAlways(added: string list) =
        lock rulesGate (fun () ->
            ClientSettings.addAllowRules directory added
            |> Result.map (fun saved -> Volatile.Write(&rules, saved)))

    member _.PrepareInstructions(workdir) = prepareInstructions workdir

    member _.ToolNames = toolNames

    member _.ToolCatalog = toolCatalog

    member _.Notices = services.notices

    member _.CloseSession id =
        agent.Close id
        services.forgetSession id

    member _.Quit() = quit ()

    member _.Observe(id) =
        observe agent id |> ofOption "Session is unavailable."

    member _.PublishSession id = publishSession id

    /// Current snapshots share one read of the host registry.
    member _.Snapshots() =
        let live = lazy (liveHosts ())

        store.Sessions()
        |> List.choose (fun session ->
            lock gate (fun () ->
                observeOwner agent live session.id
                |> Option.map (fun observed -> Presentation.stamp context observed presentation, observed)))

    member _.FileLength id = fileLength id

    member _.State id = stateOf agent id

    member _.Transition(change: Presentation -> 'Result * Presentation) = transition change

    /// Resolves a Session ID or a root selector.
    member _.Resolve(text: string) =
        match store.Session(SessionId text) with
        | Some session -> Ok session
        | None -> store.Session(Selectors.session text) |> ofOption "Session is unavailable."

    /// Claims the Session's root for this host on first use; a root another host owns is refused with
    /// directions to that host.
    member _.Claim(session: Session) =
        if agent.Owns session.root then
            Ok()
        else
            agent.Claim session.root
            |> Result.mapError (fun reason ->
                match ownerOf agent (lazy (liveHosts ())) session with
                | Some holder -> $"Host %s{holder} runs this Session; it is read-only here until that host stops."
                | None -> reason)

    /// Settles roots whose work a stopped host interrupted, so their state is current before clients read it.
    member _.RecoverOrphans() =
        store.Sessions()
        |> List.filter (fun session ->
            store.Tasks session.id
            |> List.exists (fun task ->
                match task.state with
                | TaskState.Done _ -> false
                | _ -> true))
        |> List.map _.root
        |> List.distinct
        |> List.iter (fun root ->
            match store.Session root with
            | Some session when not session.closed && not (agent.Owns root) -> agent.Claim root |> ignore
            | _ -> ())

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                (agent :> IDisposable).Dispose()

/// Client requests on the agent core: thin I/O around the pure decisions in `Controls`, `Answers`,
/// `Listing`, `Capabilities`, and `BackendProjection`.
module internal AgentRequests =
    let private text = BackendProjection.sessionText

    let private accepted id (session: SessionId) input sequence =
        Notification.Accepted(id, text session, input, sequence)

    let private usable (service: AgentService) (session: Session) =
        result {
            do! check (not session.closed) "The Session is closed."
            do! service.Claim session
        }

    let private existingDirectory (workdir: string) =
        result {
            do!
                check
                    (Path.IsPathFullyQualified workdir && Directory.Exists workdir)
                    "workdir must be an existing absolute directory."

            return! HostFilePath.fullPath workdir
        }

    let private newSession (service: AgentService) selector (workdir: string option) model effort =
        result {
            let! workdir = workdir |> ofOption "New Sessions require an explicit workdir."
            let! full = existingDirectory workdir
            service.PrepareInstructions full
            let! defaults = Config.projectModel service.Directory full service.Config.model
            let id = Selectors.session selector

            let settings =
                { model = model |> Option.defaultValue defaults.model
                  effort = effort |> Option.orElse defaults.reasoningEffort
                  directory = full
                  tools = service.ToolNames
                  mode = service.Config.permissions.mode }

            return!
                service.Transition(fun presentation ->
                    let session =
                        service.Store.Session id
                        |> Option.map Ok
                        |> Option.defaultWith (fun () ->
                            service.Host.CreateSession(settings, id = id)
                            |> Result.map (fun created ->
                                BackendFiles.writeSelector (service.Store.SessionDirectory created.id) selector
                                created))

                    session, Presentation.remember id selector presentation)
        }

    let private target (service: AgentService) (request: Galatea.Protocol.Message) =
        match request.target with
        | MessageTarget.Session id -> service.Resolve id
        | MessageTarget.Selector(selector, workdir, model, effort) ->
            RequestChecks.modelOptions model effort
            |> Result.bind (fun () ->
                match service.Store.Session(Selectors.session selector) with
                | Some existing ->
                    check (model.IsNone && effort.IsNone) "Model selection is accepted only with a new root selector."
                    |> Result.map (fun () -> existing)
                | None -> newSession service selector workdir model effort)

    /// Hash length-prefixed fields with distinct tags for options and target cases.
    let private requestDigest (request: Galatea.Protocol.Message) =
        use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256
        let numberBytes = Array.zeroCreate<byte> 4

        let number value =
            BinaryPrimitives.WriteInt32LittleEndian(numberBytes.AsSpan(), value)
            hash.AppendData numberBytes

        let stringValue (value: string) =
            let bytes = Encoding.UTF8.GetBytes value
            number bytes.Length
            hash.AppendData bytes

        let flag value = number (if value then 1 else 0)

        let optional write value =
            flag (Option.isSome value)
            Option.iter write value

        match request.target with
        | MessageTarget.Selector(selector, workdir, model, effort) ->
            number 0
            stringValue selector
            optional stringValue workdir
            optional stringValue model
            optional stringValue effort
        | MessageTarget.Session id ->
            number 1
            stringValue id

        stringValue request.text
        number request.attachments.Length
        List.iter stringValue request.attachments
        flag request.context_only

        Convert.ToHexStringLower(hash.GetHashAndReset())

    /// The Session a message names, without checking whether it may receive input.
    let private namedSession (service: AgentService) (request: Galatea.Protocol.Message) =
        match request.target with
        | MessageTarget.Session id -> service.Resolve id |> Result.toOption |> Option.map _.id
        | MessageTarget.Selector(selector, _, _, _) -> Some(Selectors.session selector)

    let private admit (service: AgentService) (request: Galatea.Protocol.Message) (client: ClientRequest) =
        result {
            let! session = target service request
            do! usable service session

            do!
                check
                    (Text.Encoding.UTF8.GetByteCount request.text
                     <= int ClientLimits.maxMessageUtf8Bytes)
                    "Message text exceeds the message limit."

            let workdir = session.settings.directory
            let! attached = BackendFiles.read workdir request.attachments
            let! plans = BackendContent.plan attached
            let files = BackendFiles.save (service.Store.SessionDirectory session.id) plans
            let! parts = BackendContent.messageParts request.text files

            let! stored =
                if request.context_only then
                    // Context-only input waits for the next step without starting one.
                    service.Store.Queue(
                        session.id,
                        MessageBody.Input(Source.Harness "user-shell", parts),
                        DateTimeOffset.UtcNow,
                        client
                    )
                else
                    service.Host.Send(session.id, parts, client)

            service.PublishSession session.id

            return accepted request.id session.id (BackendProjection.messageText stored.message.id) stored.sequence
        }

    /// Redelivery is decided before any state check, so an accepted request keeps its receipt
    /// after the Session closes or its selection settles.
    let private message (service: AgentService) (request: Galatea.Protocol.Message) =
        let digest = requestDigest request

        match
            namedSession service request
            |> Option.bind (fun id -> service.Store.Received(id, request.id) |> Option.map (fun found -> id, found))
        with
        | Some(id, (stored, recorded)) when recorded = Some digest ->
            Ok(accepted request.id id (BackendProjection.messageText stored.message.id) stored.sequence)
        | Some _ -> Error "This request ID was already used for different content."
        | None -> admit service request { id = request.id; digest = digest }

    /// Copies the kept messages and stored files of a Session into a new root Session.
    let private fork (service: AgentService) (source: Session) selector (kept: Galatea.Agent.Message list) =
        result {
            let id = Selectors.session selector
            do! check (service.Store.Session id).IsNone "The fork selector already names a Session."

            let! created =
                service.Transition(fun presentation ->
                    service.Host.CreateSession(source.settings, ?title = source.title, id = id),
                    Presentation.remember id selector presentation)

            BackendFiles.copyFolders
                (service.Store.SessionDirectory source.id)
                (service.Store.SessionDirectory created.id)
                [ "files"; "results"; "tasks" ]

            BackendFiles.writeSelector (service.Store.SessionDirectory created.id) selector

            service.Store.AppendBatch(created.id, kept)

            return created
        }

    let private control (service: AgentService) id (request: ControlRequest) =
        result {
            let! named, action = Controls.decide request
            let! session = service.Resolve named
            do! service.Claim session
            let agent = service.Host

            let acknowledge (session: Session) =
                service.PublishSession session.id
                accepted id session.id ("control-" + id) (service.Store.LatestSequence session.id)

            match action with
            | ControlAction.Stop ->
                agent.Interrupt session.id
                return acknowledge session
            | ControlAction.Close ->
                service.CloseSession session.id
                return acknowledge session
            | ControlAction.Compact ->
                do! agent.Compact session.id
                return acknowledge session
            | ControlAction.Rewind before ->
                let! observed = service.Observe session.id
                let! head = Controls.rewindHead observed.view (agent.IsStepping session.id) before
                do! agent.Rewind(session.id, head)
                return acknowledge session
            | ControlAction.Fork(selector, before) ->
                let! observed = service.Observe session.id
                let! kept = Controls.forkMessages observed.view before
                let! created = fork service observed.view.session selector kept
                return acknowledge created
            | ControlAction.Budget budget ->
                service.Store.UpdateSession(session.id, fun s -> { s with budget = budget })
                |> ignore

                return acknowledge session
            | ControlAction.Bind change ->
                do! usable service session
                let! directory = change.workdir |> traverseOption existingDirectory
                let! applyBinding = Controls.bind service.ToolNames change directory
                directory |> Option.iter service.PrepareInstructions

                do! agent.Bind(session.id, applyBinding)
                return acknowledge session
        }

    let private answer (service: AgentService) id selected question reply =
        result {
            let! session = service.Resolve selected
            do! service.Claim session
            let! observed = service.Observe session.id
            let! task, approval = Answers.decide service.Context observed.view question reply

            match approval with
            | Approval.Reply text -> do! service.Host.Respond(task, text)
            | Approval.Always rules ->
                do! service.Host.Answer(task, true, beforeApprove = (fun () -> service.AllowAlways rules))
            | Approval.Once -> do! service.Host.Answer(task, true)
            | Approval.Deny -> do! service.Host.Answer(task, false)

            service.PublishSession session.id
            return accepted id session.id question observed.view.historyPosition
        }

    let private rename (service: AgentService) id (request: RenameRequest) =
        result {
            let! session = service.Resolve request.session_id
            do! service.Claim session

            let title =
                if String.IsNullOrWhiteSpace request.title then
                    None
                else
                    Some request.title

            service.Store.UpdateSession(session.id, fun s -> { s with title = title })
            |> ignore

            service.PublishSession session.id
            return Notification.Renamed(id, text session.id)
        }

    let private sessions (service: AgentService) id query =
        service.Snapshots()
        |> List.map (fun (snapshot, observed) -> Listing.row snapshot observed)
        |> Listing.page query
        |> Result.map (fun page -> Notification.Sessions(id, page))

    let private history (service: AgentService) (request: HistoryRead) =
        result {
            let! session = service.Resolve request.session
            let! observed = service.Observe session.id
            let view = observed.view
            let folder = service.Store.SessionDirectory session.id

            match request.view with
            | HistoryReadView.Conversation query ->
                return!
                    BackendProjection.page service.Context (service.FileLength session.id) view query
                    |> Result.map HistoryReply.Conversation
            | HistoryReadView.RecordText(record, field, range) ->
                let! source = BackendProjection.fieldText view record field

                let! full =
                    match source with
                    | FieldText.Inline value -> Ok value
                    | FieldText.Stored(FileRef reference) ->
                        BackendFiles.resolve folder reference |> Result.bind BackendFiles.readText

                return!
                    BackendProjection.slice record field full range.offset range.maximumBytes
                    |> Result.map HistoryReply.RecordText
            | HistoryReadView.InputDraft record ->
                return! BackendProjection.inputDraft view record |> Result.map HistoryReply.InputDraft
        }

    let private handleSync (service: AgentService) request (cancellation: CancellationToken) =
        result {
            cancellation.ThrowIfCancellationRequested()

            match request with
            | Request.Message request -> return! message service request
            | Request.Answer(id, session, question, reply) -> return! answer service id session question reply
            | Request.Control(id, request) -> return! control service id request
            | Request.Rename(id, request) -> return! rename service id request
            | Request.Sessions(id, query) -> return! sessions service id query
            | Request.ReadHistory(id, request) ->
                return!
                    history service request
                    |> Result.map (fun reply -> Notification.History(id, reply))
            | Request.Settings(id, SettingsRequest.Capabilities query) ->
                let! session = service.Resolve query.session_id

                return!
                    Capabilities.page service.ToolCatalog session query
                    |> Result.map (fun page -> Notification.Capabilities(id, page))
            | Request.Settings(id, SettingsRequest.Get workdir) ->
                return!
                    ClientSettings.get service.Directory service.Config workdir
                    |> Result.map (fun output -> Notification.Settings(id, output))
            | Request.Settings(id, SettingsRequest.SetDefaults(expected, edits)) ->
                return!
                    ClientSettings.setDefaults service.Directory service.Config expected edits
                    |> Result.map (fun output -> Notification.Settings(id, output))
            | Request.QuitAgent id ->
                service.Quit()
                return Notification.Quitting id
        }

    /// Storage and filesystem work stays off the client loop.
    let handle service request (cancellation: CancellationToken) =
        match request with
        | Request.QuitAgent _ -> Task.FromResult(handleSync service request cancellation)
        | _ -> Task.Run((fun () -> handleSync service request cancellation), cancellation)

    /// Waits until the host is idle, then reports accepted work that still needs the user.
    let waitForCompletion (service: AgentService) (admitted: string list) (cancellation: CancellationToken) =
        task {
            let mutable idle = admitted.IsEmpty

            while not idle do
                cancellation.ThrowIfCancellationRequested()
                let! settled = service.Host.WhenStepsIdle(TimeSpan.FromSeconds 1.)
                idle <- settled

            let roots =
                admitted
                |> List.choose (service.Resolve >> Result.toOption)
                |> List.map _.root
                |> Set.ofList

            return
                service.Store.Sessions()
                |> List.map (fun session -> session, service.State session.id)
                |> Completion.check roots
        }

    let snapshots (service: AgentService) mode () =
        [ Notification.Host
              { instance = service.Context.instance
                mode = mode }
          yield! service.Snapshots() |> List.map (fst >> Notification.Session)
          for index, notice in List.indexed service.Notices do
              if not (String.IsNullOrWhiteSpace notice) then
                  Notification.StartupNotice(service.Context.instance, index, notice) ]

/// Entry points with the shape of `AgentHost`; the caller supplies the model and the tools.
module internal AgentBackend =
    /// Stops the host after `timeout` with no attached client and no running or waiting Session.
    let private exitWhenIdle
        (service: AgentService)
        (transport: ClientTransport)
        (timeout: TimeSpan)
        stop
        (cancellation: CancellationToken)
        =
        task {
            let mutable quietSince = DateTimeOffset.UtcNow

            let period =
                TimeSpan.FromMilliseconds(min 1000.0 (max 50.0 (timeout.TotalMilliseconds / 4.0)))

            try
                while not cancellation.IsCancellationRequested do
                    do! Task.Delay(period, cancellation)

                    if transport.Clients > 0 || service.Host.Busy() then
                        quietSince <- DateTimeOffset.UtcNow
                    elif DateTimeOffset.UtcNow - quietSince >= timeout then
                        stop ()
            with :? OperationCanceledException ->
                ()
        }

    let private run
        directory
        (factory: ServiceFactory)
        (idleExit: TimeSpan option)
        create
        (cancellation: CancellationToken)
        =
        task {
            try
                AgentDirectory.initialize directory

                match Config.load directory with
                | Error detail -> return Error detail
                | Ok config ->
                    match! factory directory config cancellation with
                    | Error detail -> return Error detail
                    | Ok services ->
                        use _services =
                            { new System.IAsyncDisposable with
                                member _.DisposeAsync() = ValueTask(services.close ()) }

                        use store = Store.Open(Config.storeDirectory directory)
                        use transport: ClientTransport = create config
                        use shutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation

                        use service =
                            new AgentService(directory, config, store, transport, services, fun () -> shutdown.Cancel())

                        // A shared transport publishes its endpoint itself once it listens.
                        let publication =
                            match transport.Mode with
                            | HostMode.Standalone ->
                                BackendDiscovery.publish directory (HostRecord.Standalone transport.Instance)
                                |> Result.map (fun publication -> Some(publication :> IDisposable))
                            | HostMode.Shared -> Ok None

                        match publication with
                        | Error detail -> return Error detail
                        | Ok publication ->
                            use _publication = Option.toObj publication

                            service.RecoverOrphans()

                            let handlers =
                                { request = ClientHandlers.respond (AgentRequests.handle service)
                                  failed = fun _ -> shutdown.Cancel()
                                  waitForCompletion = AgentRequests.waitForCompletion service
                                  snapshots = AgentRequests.snapshots service transport.Mode }

                            use watching = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token

                            let watcher =
                                match idleExit with
                                | Some timeout ->
                                    exitWhenIdle service transport timeout (fun () -> shutdown.Cancel()) watching.Token
                                | None -> Task.FromResult()

                            let! outcome =
                                task {
                                    try
                                        return! transport.Run(handlers, shutdown.Token)
                                    with :? OperationCanceledException when shutdown.IsCancellationRequested ->
                                        return Ok()
                                }

                            watching.Cancel()
                            do! watcher

                            do! transport.Complete()
                            return outcome
            with
            // A stop signal during startup (for example while MCP servers start) is an ordinary shutdown.
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> return Ok()
            // boundary: Entry point of the backend; every fault becomes the text that Program reports.
            | failure -> return Error failure.Message
        }

    /// Runs until the client exits; exiting stops the work.
    let standalone factory directory create cancellation =
        run directory factory None create cancellation

    /// A shared host over HTTP. With `idleExit`, it stops after that long without clients or active Sessions.
    let start factory directory idleExit ready cancellation =
        run directory factory idleExit (fun config -> HttpInput.create directory config.maxClients ready) cancellation
