namespace Galatea.App

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Protocol
open Galatea.Agent
open ResultWorkflow

/// Owns the core host for one transport and the backend's presentation state. The state is one immutable
/// `Presentation` value in a single cell; every change is a pure transition applied under the publication
/// gate, so samples and publications keep their order. Every durable fact is read from the store.
type internal AgentService
    (
        directory: string,
        config: HostConfiguration,
        store: Store,
        transport: ClientTransport,
        model: Settings -> ModelAdapter,
        tools: Galatea.Agent.ToolAdapter list,
        quit: unit -> unit
    ) =
    let gate = transport.PublicationGate
    // Selectors persist with their Sessions; reload them so names survive a restart.
    let mutable presentation =
        store.Sessions()
        |> List.fold
            (fun presentation session ->
                match BackendFiles.readSelector (store.SessionDirectory session.id) with
                | Some selector -> Presentation.remember session.id selector presentation
                | None -> presentation)
            Presentation.empty

    let mutable current: Host option = None

    /// Permission rules from the user configuration; an "always allow" answer replaces them with the saved file's
    /// rules. Decisions read the current value.
    let mutable rules = config.permissions.rules

    /// The allow rules that would cover exactly one call of an adapter tool, as configuration text.
    let suggest (session: Session) name arguments =
        tools
        |> List.tryFind (fun adapter -> adapter.spec.name = name)
        |> Option.bind (fun adapter ->
            adapter.target
                { directory = session.settings.directory
                  sessionDirectory = store.SessionDirectory session.id }
                arguments
            |> Result.toOption
            |> Option.bind (fun target ->
                Permissions.suggest
                    { tool = name
                      kind = adapter.kind
                      target = target }))
        |> Option.map (List.map Permissions.format)

    /// Every tool a Session can select: configured adapters and the core's built-in tools.
    let toolNames =
        (tools |> List.map _.spec.name)
        @ [ "agent"; "agent_send"; "task_stop"; "ask_user" ]
        |> Set.ofList

    let context: ProjectionContext =
        { instance = transport.Instance
          // A display subject: the command or path exactly as the call wrote it.
          subject = fun _ arguments -> CallArguments.displaySubject arguments
          suggest = suggest
          // Compaction runs when the request plus the reserved output reaches the window, so clients
          // measure context against the input budget that remains.
          contextWindow = config.model.contextWindow - config.model.maxOutputTokens }

    let host () =
        current
        |> Option.defaultWith (fun () -> invalidOp "The agent host is not ready.")

    /// Another live host recorded as running the Session's root, when this host does not run it.
    let ownerOf (session: Session) =
        if (host ()).Owns session.root then
            None
        else
            let live holder =
                try
                    BackendDiscovery.list directory
                    |> Result.defaultValue []
                    |> List.exists (fun (record: HostRecord) -> record.Instance = holder)
                with
                // An unreadable or malformed registry record leaves the owner unknown; snapshots still publish.
                | :? IOException
                | :? InvalidDataException
                | :? UnauthorizedAccessException -> false

            Ownership.Holder(store, session.root)
            |> Option.filter (fun holder -> holder <> transport.Instance && live holder)

    let observe (session: Session) : Observed =
        let log = store.Log session.id
        let folder = store.SessionDirectory session.id

        let files =
            log
            |> List.collect (_.message >> BackendProjection.fileRefs)
            |> List.distinct
            |> List.choose (fun (FileRef relative as file) ->
                BackendFiles.length (Path.Combine(folder, relative))
                |> Option.map (fun length -> file, length))
            |> Map.ofList

        { view = BackendProjection.ofLog session log (store.Tasks session.id) files
          state = (host ()).State session.id |> Option.defaultValue SessionState.Idle
          owner = ownerOf session }

    /// Applies a pure transition to the presentation state.
    let transition (change: Presentation -> 'Result * Presentation) =
        lock gate (fun () ->
            let result, next = change presentation
            presentation <- next
            result)

    let publishAll notifications =
        notifications |> List.iter transport.Publish

    let onEvent event =
        lock gate (fun () ->
            let observed =
                if Presentation.observes event presentation then
                    store.Session(Presentation.sessionOf event) |> Option.map observe
                else
                    None

            transition (Presentation.event context event observed) |> publishAll)

    let publishSession id =
        lock gate (fun () ->
            store.Session id
            |> Option.iter (fun session -> transition (Presentation.session context (observe session)) |> publishAll))

    let hostConfig =
        { HostConfig.defaults model tools with
            instructions = AgentInstructions.build directory config
            rules = fun () -> rules
            classifier = Some(AutoClassifier.ofModel model)
            contextWindow = fun _ -> config.model.contextWindow
            reservedOutput = config.model.maxOutputTokens
            holder = Some transport.Instance
            publish = onEvent }

    do current <- Some(new Host(store, hostConfig))

    member _.Host = host ()

    member _.Store = store

    member _.Config = config

    member _.Directory = directory

    member _.Context = context

    /// Saves allow rules in the user configuration and applies the saved rules to later decisions.
    member _.AllowAlways(added: string list) =
        ClientSettings.addAllowRules directory added
        |> Result.map (fun saved -> lock gate (fun () -> rules <- saved))

    member _.ToolNames = toolNames

    member _.Quit() = quit ()

    member _.Observe(session: Session) = observe session

    member _.PublishSession id = publishSession id

    /// A freshly stamped snapshot of a Session with the facts it was built from.
    member _.Snapshot(session: Session) =
        lock gate (fun () ->
            let observed = observe session
            transition (Presentation.stamp context observed), observed)

    member _.Transition(change: Presentation -> 'Result * Presentation) = transition change

    /// Resolves a Session ID or a root selector.
    member _.Resolve(text: string) =
        match store.Session(SessionId text) with
        | Some session -> Ok session
        | None -> store.Session(Selectors.session text) |> ofOption "Session is unavailable."

    /// Claims the Session's root for this host on first use; a root another host owns is refused with
    /// directions to that host.
    member _.Claim(session: Session) =
        let agent = host ()

        if agent.Owns session.root then
            Ok()
        else
            agent.Claim session.root
            |> Result.mapError (fun reason ->
                match ownerOf session with
                | Some holder ->
                    $"Host %s{holder} runs this Session; it is read-only here. "
                    + $"If that host is shared, attach with galatea open %s{holder}."
                | None -> reason)

    /// Settles roots whose work a stopped host interrupted, so their state is current before clients read it.
    member _.RecoverOrphans() =
        let agent = host ()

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
            match current with
            | Some agent ->
                // Work that ends during disposal still publishes through the host, so it is cleared afterwards.
                (agent :> IDisposable).Dispose()
                current <- None
            | None -> ()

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
            match service.Store.Session(Selectors.session selector) with
            | Some existing ->
                check (model.IsNone && effort.IsNone) "Model selection is accepted only with a new root selector."
                |> Result.map (fun () -> existing)
            | None -> newSession service selector workdir model effort

    /// A digest of a message request's content, so a redelivered identity with changed content is a conflict.
    let private requestDigest (request: Galatea.Protocol.Message) =
        ClientProtocol.encode (Request.Message request)
        |> Text.Encoding.UTF8.GetBytes
        |> Security.Cryptography.SHA256.HashData
        |> Convert.ToHexStringLower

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

            let! captured =
                service.Transition(fun presentation ->
                    match CaptureDrafts.redeem request.captures (Some session.id) workdir presentation.captures with
                    | Ok(contents, drafts) -> Ok contents, { presentation with captures = drafts }
                    | Error reason -> Error reason, presentation)

            let! plans = BackendContent.plan (attached @ captured)
            let files = BackendFiles.save (service.Store.SessionDirectory session.id) plans
            let! parts = BackendContent.messageParts request.text files

            let! stored =
                if request.context_only then
                    // Context-only input waits for the next step without starting one.
                    Ok(
                        service.Store.Queue(
                            session.id,
                            MessageBody.Input(Source.Harness "user-shell", parts),
                            DateTimeOffset.UtcNow,
                            client
                        )
                    )
                else
                    service.Host.Send(session.id, parts, client)

            service.PublishSession session.id

            let sequence =
                service.Store.Log session.id
                |> List.tryFind (fun entry -> entry.message.id = stored.id)
                |> Option.map _.sequence
                |> Option.defaultValue 0L

            return accepted request.id session.id (BackendProjection.messageText stored.id) sequence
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

            for message in kept do
                service.Store.Append(created.id, message.body, message.at) |> ignore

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
                accepted id session.id ("control-" + id) (service.Observe session).view.historyPosition

            match action with
            | ControlAction.Stop ->
                agent.Interrupt session.id
                agent.StopAll session.id
                return acknowledge session
            | ControlAction.Close ->
                agent.Close session.id
                return acknowledge session
            | ControlAction.Compact ->
                do! agent.Compact session.id
                return acknowledge session
            | ControlAction.Rewind before ->
                let observed = service.Observe session
                let! head = Controls.rewindHead observed.view observed.state before
                do! agent.Rewind(session.id, head)
                return acknowledge session
            | ControlAction.Fork(selector, before) ->
                let! kept = Controls.forkMessages (service.Observe session).view before
                let! created = fork service session selector kept
                return acknowledge created
            | ControlAction.Budget budget ->
                service.Store.UpdateSession(session.id, fun s -> { s with budget = budget })
                |> ignore

                return acknowledge session
            | ControlAction.Bind change ->
                do! usable service session
                let! directory = change.workdir |> traverseOption existingDirectory
                let! settings = Controls.bind service.ToolNames session.settings change directory

                service.Store.UpdateSession(session.id, fun s -> { s with settings = settings })
                |> ignore

                return acknowledge session
        }

    let private answer (service: AgentService) id selected question reply =
        result {
            let! session = service.Resolve selected
            do! service.Claim session
            let observed = service.Observe session
            let! task, approval = Answers.decide service.Context observed.view question reply

            match approval with
            | Approval.Reply text -> do! service.Host.Respond(task, text)
            | Approval.Always rules ->
                do! service.AllowAlways rules
                do! service.Host.Answer(task, true)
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
        service.Store.Sessions()
        |> List.map (fun session ->
            let snapshot, observed = service.Snapshot session
            Listing.row snapshot observed)
        |> Listing.page query
        |> Result.map (fun page -> Notification.Sessions(id, page))

    let private history (service: AgentService) (request: HistoryRead) =
        result {
            let! session = service.Resolve request.session
            let view = (service.Observe session).view
            let folder = service.Store.SessionDirectory session.id

            match request.view with
            | HistoryReadView.Conversation query ->
                return!
                    BackendProjection.page service.Context view query
                    |> Result.map HistoryReply.Conversation
            | HistoryReadView.RecordText(record, entry, field, range) ->
                let! entryId = BackendProjection.entryOf service.Context view record entry
                let! source = BackendProjection.fieldText service.Context view record entry field

                let! full =
                    match source with
                    | FieldText.Inline value -> Ok value
                    | FieldText.Stored(FileRef reference) ->
                        BackendFiles.resolve folder reference
                        |> Result.bind (fun path ->
                            File.ReadAllBytes path
                            |> BackendContent.decode
                            |> ofOption "Saved content is not valid UTF-8.")

                return!
                    BackendProjection.slice entryId field full range.offset range.maximumBytes
                    |> Result.map HistoryReply.RecordText
            | HistoryReadView.ContentBytes(reference, range) ->
                let! path = BackendFiles.resolve folder reference
                do! check (range.maximumBytes <= 16_384) "Content read bounds are invalid."
                let! bytes, length = BackendFiles.range path range.offset range.maximumBytes

                return
                    HistoryReply.ContentBytes(
                        BackendProjection.content
                            reference
                            (BackendProjection.mediaOf view reference)
                            range.offset
                            bytes
                            length
                    )
            | HistoryReadView.InputDraft record ->
                return! BackendProjection.inputDraft view record |> Result.map HistoryReply.InputDraft
        }

    let private workspace (service: AgentService) id (request: WorkspaceRequest) cancellation =
        result {
            let! session, workdir =
                match request.target with
                | WorkspaceTarget.Session value ->
                    service.Resolve value
                    |> Result.map (fun session -> Some session.id, session.settings.directory)
                | WorkspaceTarget.Directory directory ->
                    result {
                        do! check (Path.IsPathFullyQualified directory) "Workspace workdir must be absolute."
                        let! full = HostFilePath.fullPath directory
                        return None, full
                    }

            do! check (Directory.Exists workdir) "Workspace directory is unavailable."

            let! authority =
                HostFileAuthority.tryCreate
                    (service.Config.localRoot |> Option.defaultValue workdir)
                    (service.Directory :: service.Config.localExcluded)
                |> Result.mapError _.Message

            match request.action with
            | WorkspaceAction.CaptureFile _
            | WorkspaceAction.CaptureText _ ->
                let! media, bytes, origin =
                    ClientWorkspace.readSelection CaptureDrafts.maximumBytes authority workdir request.action

                let name =
                    match origin with
                    | CaptureOrigin.File(path, _, _) ->
                        Path.GetFileName path |> Option.ofObj |> Option.defaultValue path
                    | CaptureOrigin.Text source -> source.id

                let token = Guid.NewGuid().ToString("N")

                let capture =
                    { content =
                        { name = name
                          media = media
                          bytes = bytes }
                      session = session
                      workdir = workdir }

                service.Transition(fun presentation ->
                    (),
                    { presentation with
                        captures = CaptureDrafts.issue token capture presentation.captures })

                let preview, truncated = ClientWorkspace.capturePreview bytes

                return
                    Notification.Workspace(
                        id,
                        WorkspaceReply.Capture
                            { token = token
                              digest = BackendContent.digest bytes
                              media_type = media
                              byte_length = bytes.LongLength
                              preview = preview
                              preview_truncated = truncated
                              origin = origin }
                    )
            | action ->
                let! reply = ClientWorkspace.handleFiles authority workdir action cancellation
                return Notification.Workspace(id, reply)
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
            | Request.Workspace(id, request) -> return! workspace service id request cancellation
            | Request.Settings(id, SettingsRequest.Capabilities query) ->
                let! session = service.Resolve query.session_id
                let snapshot, _ = service.Snapshot session

                return!
                    Capabilities.page service.ToolNames session snapshot.binding query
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
                |> List.map (fun session -> session, (service.Observe session).state)
                |> Completion.check roots
        }

    let snapshots (service: AgentService) mode () =
        [ Notification.Host
              { instance = service.Context.instance
                mode = mode }
          yield!
              service.Store.Sessions()
              |> List.map (fun session -> Notification.Session(fst (service.Snapshot session))) ]

/// Entry points with the shape of `AgentHost`; the caller supplies the model and the tools.
module internal AgentBackend =
    let storeDirectory directory = Composition.storeDirectory directory

    let private drain (service: AgentService) (cancellation: CancellationToken) =
        task {
            let mutable idle = false

            while not idle && not cancellation.IsCancellationRequested do
                let! settled = service.Host.WhenStepsIdle(TimeSpan.FromSeconds 1.)
                idle <- settled
        }

    let private run directory (factory: ServiceFactory) drainAfterClientExit create (cancellation: CancellationToken) =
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

                        let model, tools = services.model, services.tools
                        use store = Store.Open(storeDirectory directory)
                        use transport: ClientTransport = create config
                        use shutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation

                        use service =
                            new AgentService(
                                directory,
                                config,
                                store,
                                transport,
                                model,
                                tools,
                                fun () -> shutdown.Cancel()
                            )

                        // A shared transport publishes its endpoint itself once it listens.
                        use _publication =
                            match transport.Mode with
                            | HostMode.Standalone ->
                                BackendDiscovery.publish directory (HostRecord.Standalone transport.Instance)
                                |> Result.map (fun publication -> publication :> IDisposable)
                                |> Result.defaultWith failwith
                            | HostMode.Shared ->
                                { new IDisposable with
                                    member _.Dispose() = () }

                        service.RecoverOrphans()

                        let handlers =
                            { request = ClientHandlers.respond (AgentRequests.handle service)
                              failed = fun _ -> shutdown.Cancel()
                              waitForCompletion = AgentRequests.waitForCompletion service
                              snapshots = AgentRequests.snapshots service transport.Mode }

                        let! outcome =
                            task {
                                try
                                    return! transport.Run(handlers, shutdown.Token)
                                with :? OperationCanceledException when shutdown.IsCancellationRequested ->
                                    return Ok()
                            }

                        if drainAfterClientExit && outcome = Ok() then
                            do! drain service shutdown.Token

                        do! transport.Complete()
                        return outcome
            with
            // A stop signal during startup (for example while MCP servers start) is an ordinary shutdown.
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> return Ok()
            // boundary: Entry point of the backend; every fault becomes the text that Program reports.
            | failure -> return Error failure.Message
        }

    /// Runs until the client exits, then waits for accepted work.
    let withTransport factory directory create cancellation =
        run directory factory true create cancellation

    /// Runs until the client exits; exiting stops the work.
    let standalone factory directory create cancellation =
        run directory factory false create cancellation

    /// A shared host over HTTP.
    let start factory directory ready cancellation =
        run directory factory false (fun config -> HttpInput.create directory config.maxClients ready) cancellation

    let serve factory directory cancellation =
        start factory directory ignore cancellation
