namespace Galatea.App.Backend

open System
open System.Buffers.Binary
open System.Diagnostics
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
open Galatea.App.Tools
open Galatea.App.Common.ResultWorkflow

/// Owns the core host for one transport and the backend's presentation state. The state is one immutable
/// `Presentation` value in a single cell; every change is a pure transition applied under the publication
/// gate, so samples and publications keep their order. Every durable fact is read from the store.
type internal AgentService
    (
        directory: string,
        configuration: ClientSettings.State,
        store: Store,
        transport: ClientTransport,
        services: Services,
        failed: exn -> unit
    ) as this =
    let channels = ChannelStore.Open store.Directory

    let channelTool =
        ChannelTool.create (fun session target contents -> this.SendChannel(session, target, contents))

    let model, tools = services.model, channelTool :: services.tools
    let gate = transport.PublicationGate
    let sessionChanges = new ReaderWriterLockSlim()
    let mutable presentation = Presentation.empty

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

    let catalog adapters =
        [ for tool in adapters do
              tool.spec.name, (tool.spec, tool.source)
          for spec in Host.BuiltInTools do
              spec.name, (spec, "Galatea") ]
        |> Map.ofList

    let rootCatalog = catalog tools
    let childCatalog = catalog services.childTools
    let writableChildCatalog = catalog services.writableChildTools
    let toolNames catalog = catalog |> Map.keys |> Set.ofSeq

    let stateOf (agent: Host) id =
        agent.State id |> Option.defaultValue SessionState.Idle

    let observeActive (agent: Host) id =
        store.ObserveActive id
        |> Option.map (fun (summary, activePath) ->
            let stepping = agent.IsStepping id

            { summary = summary
              activePath = activePath
              state = Loop.sessionState summary.session summary.unfinishedTasks stepping
              stepping = stepping })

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

    let modelProfile = Config.sessionModel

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

        fun (request: ClassifyRequest) cancellation ->
            let binding =
                match configuration.Current.classifierModel with
                | Some classifier ->
                    { request.settings with
                        providerProfile = Config.snapshotModel (Some classifier)
                        model = classifier.model
                        effort = classifier.reasoningEffort }
                | None -> { request.settings with effort = None }

            match binding.providerProfile with
            | Some _ -> review { request with settings = binding } cancellation
            | None -> Task.FromResult(Error "No classifier model is configured for this Session.")

    let hostConfig =
        { HostConfig.defaults model tools with
            instructions =
                fun session ->
                    AgentInstructions.build
                        directory
                        session.settings.directory
                        session.settings.tools
                        (channels.Profile(BackendProjection.sessionText session.root))
                        session.settings.instructions
            childTools = services.childTools
            writableChildTools = services.writableChildTools
            childDirectory = HostFilePath.childDirectory directory
            stop = services.stop
            onSessionCleared = services.onSessionCleared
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
            rules = fun () -> configuration.Current.permissions.rules
            classifier = Some classify
            contextWindow = contextWindow
            reservedOutput = reservedOutput
            publish = fun event -> this.OnEvent event }

    let agent = new Host(store, hostConfig)
    let mutable disposed = false

    let context: ProjectionContext =
        { instance = transport.Instance
          profile = BackendProjection.sessionText >> channels.Profile >> Option.bind _.name
          // A display subject: the command or path exactly as the call wrote it.
          subject = fun _ arguments -> CallArguments.displaySubject arguments
          suggest = suggest
          estimateContext = fun session path -> agent.EstimateContext(session, path)
          // Compaction runs when the request plus the reserved output reaches the window, so clients
          // measure context against the input budget that remains.
          contextWindow = fun session -> contextWindow session.settings - reservedOutput session.settings }

    let memberStatus key =
        let id = SessionId key

        store.Session id
        |> Option.filter (fun session -> session.parent.IsNone)
        |> Option.bind (fun _ -> agent.State id)
        |> Option.map (fun state ->
            let question =
                match state with
                | SessionState.WaitingForUser tasks ->
                    tasks
                    |> List.tryPick (fun id -> store.Task id |> Option.bind (BackendProjection.question context))
                | _ -> None

            { state = BackendProjection.runState state
              stepping = agent.IsStepping id
              isolatedInput = agent.IsolatedInput id |> Option.map BackendProjection.messageText
              question = question })

    let driver =
        { send =
            fun session contents ->
                agent.SendIsolated(SessionId session, [ Part.Text contents ])
                |> Result.map (fun receipt -> BackendProjection.messageText receipt.message.id)
          cancel = SessionId >> agent.Interrupt
          status = memberStatus
          answer =
            fun _ id approval ->
                let task = TaskId id

                match approval with
                | Approval.Reply text -> agent.Respond(task, text)
                | Approval.Always rules ->
                    agent.Answer(task, true, beforeApprove = (fun () -> configuration.AllowAlways rules))
                | Approval.Once -> agent.Answer(task, true)
                | Approval.Deny -> agent.Answer(task, false) }

    let primaryHandle (session: Session) =
        let id = BackendProjection.sessionText session.id

        (channels.Profile id |> Option.bind _.name)
        |> Option.orElseWith (fun () ->
            session.selector
            |> Option.filter (fun name -> Result.isOk (CollaborationChecks.handle "$.handle" name)))
        |> Option.defaultValue id

    let router =
        new ChannelRouter(
            channels,
            gate,
            driver,
            transport.Publish,
            (fun id ->
                store.Session(SessionId id)
                |> Option.filter (fun session -> session.parent.IsNone && not session.closed)
                |> Option.map primaryHandle),
            (fun handle ->
                store.Sessions()
                |> List.choose (fun session ->
                    if
                        session.parent.IsNone
                        && not session.closed
                        && (ChannelRouting.sameHandle handle (primaryHandle session)
                            || Option.exists (ChannelRouting.sameHandle handle) session.selector)
                    then
                        Some(BackendProjection.sessionText session.id)
                    else
                        None)),
            failed
        )

    do router.Reconcile()

    let publishSession id =
        lock gate (fun () ->
            observeActive agent id
            |> Option.iter (fun observed -> transition (Presentation.session context observed) |> publishAll))

    member private _.OnEvent event =
        lock gate (fun () ->
            let id = Presentation.sessionOf event

            let observed =
                if Presentation.observes event presentation then
                    observeActive agent id
                else
                    None

            transition (Presentation.event context (fileLength id) event observed)
            |> publishAll

            let channelEvent =
                match event with
                | Event.MessageAppended stored ->
                    match stored.message.body with
                    | MessageBody.Input(Source.Harness "hook:stop", _) -> None
                    | MessageBody.Input _ ->
                        Some(ChannelMemberEvent.Input(BackendProjection.messageText stored.message.id))
                    | MessageBody.Assistant turn ->
                        let text =
                            if turn.calls.IsEmpty then
                                Some(BackendProjection.textOf turn.parts)
                            else
                                None

                        Some(ChannelMemberEvent.Assistant text)
                    | MessageBody.Notice _ -> Some ChannelMemberEvent.Notice
                    | _ -> None
                | Event.Delta(_, false, text) -> Some(ChannelMemberEvent.Delta text)
                | Event.TaskChanged _
                | Event.PermissionRequested _ -> Some ChannelMemberEvent.TaskChanged
                | Event.SessionChanged _ -> Some ChannelMemberEvent.StateChanged
                | _ -> None

            channelEvent
            |> Option.iter (fun event -> router.OnEvent(BackendProjection.sessionText id, event)))

    member _.Host = agent

    member _.Store = store

    member _.Configuration = configuration

    member _.Directory = directory

    member _.Context = context

    member _.SessionProfile id =
        channels.Profile(BackendProjection.sessionText id)

    member _.PrimaryHandle session = primaryHandle session

    member _.SendChannel(session, target, contents) : Result<ChannelMessage, string> =
        router.Send(BackendProjection.sessionText session, target, contents)

    member _.ChannelRequest(request, prepareMember) = router.Request(request, prepareMember)

    member _.ChannelWorkReady = router.HasReadyWork

    member _.ProfileRequest request =
        lock gate (fun () ->
            match request with
            | ProfileRequest.List -> Profiles.list directory |> Result.map ProfileReply.Listed
            | ProfileRequest.Get name -> Profiles.get directory name |> Result.map ProfileReply.Found
            | ProfileRequest.Save profile -> Profiles.save directory profile |> Result.map ProfileReply.Saved
            | ProfileRequest.Delete name -> Profiles.delete directory name |> Result.map ProfileReply.Deleted)

    member _.CancelSession id =
        driver.cancel (BackendProjection.sessionText id)

    member _.Answer(session, task, approval) =
        driver.answer (BackendProjection.sessionText session) (BackendProjection.taskText task) approval


    member _.RootToolNames = toolNames rootCatalog

    member _.ToolCatalog(session: Session) =
        match session.parent, session.workspaceWrite with
        | None, _ -> rootCatalog
        | Some _, false -> childCatalog
        | Some _, true -> writableChildCatalog

    member _.Notices =
        [ if configuration.Current.model.IsNone then
              SettingsSnapshot.noModelNotice
          yield! services.notices ]

    member _.CloseSession id =
        agent.Close id
        router.RemoveSession(BackendProjection.sessionText id, false)

    member _.ChangeSession(write: unit -> 'T) =
        sessionChanges.EnterReadLock()

        try
            write ()
        finally
            sessionChanges.ExitReadLock()

    member this.DeleteSession(target, force) =
        sessionChanges.EnterWriteLock()

        try
            this.Resolve target
            |> Result.bind (fun session ->
                agent.Delete(session.id, force)
                |> Result.map (fun ids ->
                    transition (fun current -> (), Presentation.removeSessions ids current)

                    ids
                    |> List.iter (fun id -> router.RemoveSession(BackendProjection.sessionText id, true))

                    session.id, ids.Length))
        finally
            sessionChanges.ExitWriteLock()

    member _.Observe(id) =
        store.Observe id
        |> Option.map (fun (session, log, tasks) -> BackendProjection.ofLog session log tasks)
        |> ofOption "Session is unavailable."

    member _.SendInput(id, parts, client, contextOnly) =
        lock gate (fun () ->
            if contextOnly then
                agent.SendContext(id, parts, client)
            else
                agent.Send(id, parts, client))

    member _.PublishSession id = publishSession id

    member _.ObserveSession id =
        observeActive agent id
        |> Option.map (fun observed -> Listing.row (observed.Snapshot context) observed.state observed.summary)

    /// Current snapshots share one store transaction.
    member _.Snapshots(?includeClosed: bool) =
        let summaries = store.ObserveSummaries(?includeClosed = includeClosed)

        summaries
        |> List.map (fun summary ->
            let session = summary.session
            let stepping = agent.IsStepping session.id
            let state = Loop.sessionState session summary.unfinishedTasks stepping

            let snapshot = BackendProjection.snapshotSummary context state stepping summary

            Listing.row snapshot state summary)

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
                                  | (TaskState.Pending | TaskState.Approved) -> "pending"
                                  | TaskState.Running -> "running"
                                  | TaskState.WaitingForPermission _ -> "waiting_for_permission"
                                  | TaskState.WaitingForAnswer -> "waiting_for_answer"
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

    member _.FindOrCreateSession(settings, profile, id, selector, title, existing: Session -> Result<Session, string>) =
        lock gate (fun () ->
            match store.Session id with
            | Some session -> existing session
            | None ->
                let key = BackendProjection.sessionText id
                profile |> Option.iter (fun binding -> channels.BindProfile(key, binding))

                match agent.CreateSession(settings, id = id, selector = selector, ?title = title) with
                | Ok session ->
                    publishSession id
                    Ok session
                | Error detail ->
                    if profile.IsSome then
                        channels.RemoveSession(key, true) |> ignore

                    Error detail)

    /// Resolves a stored ID or derives the ID of a root selector, even before creation.
    member _.SubscriptionTarget(text: string) =
        match store.Session(SessionId text) with
        | Some session -> session.id
        | None -> Selectors.session text

    member _.Resolve(text: string) =
        match store.Session(SessionId text) with
        | Some session -> Ok session
        | None -> store.Session(Selectors.session text) |> ofOption "Session is unavailable."

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true

                try
                    router.Stop()
                    (agent :> IDisposable).Dispose()
                finally
                    try
                        (router :> IDisposable).Dispose()
                    finally
                        (channels :> IDisposable).Dispose()
                        sessionChanges.Dispose()

/// Client requests on the agent core: thin I/O around the pure decisions in `Controls`, `Answers`,
/// `Listing`, `Capabilities`, and `BackendProjection`.
module internal AgentRequests =
    let private text = BackendProjection.sessionText

    let private accepted id (session: SessionId) input sequence =
        Notification.Accepted(id, text session, input, sequence)

    let private usable (session: Session) =
        check (not session.closed) "The Session is closed."

    let private existingDirectory (workdir: string) =
        result {
            do!
                check
                    (Path.IsPathFullyQualified workdir && Directory.Exists workdir)
                    "workdir must be an existing absolute directory."

            return! HostFilePath.fullPath workdir
        }

    let private prepareSession (service: AgentService) (setup: SessionSetup) =
        result {
            do! SessionSetup.validate setup
            let! workdir = setup.workdir |> ofOption "New Sessions require an explicit workdir."
            let! full = existingDirectory workdir
            let! profile = traverseOption (Profiles.get service.Directory) setup.profile
            let! config = service.Configuration.Reload()
            let! defaults = Config.projectModel service.Directory full config

            let choose requested field =
                requested |> Option.orElseWith (fun () -> profile |> Option.bind field)

            let provider = choose setup.provider _.provider
            let model = choose setup.model _.model
            let effort = choose setup.reasoning_effort _.reasoning_effort
            let! selected = Config.selectModel config defaults provider model (Option.map Some effort)
            let whitelist = choose setup.tools _.tools |> Option.map Set.ofList
            let available = service.RootToolNames

            do!
                check
                    (whitelist |> Option.forall (fun tools -> Set.isSubset tools available))
                    "The tool whitelist contains an unavailable root tool."

            let settings =
                { providerProfile = Config.snapshotModel selected
                  instructions = choose setup.instructions (fun role -> Some role.system_prompt)
                  model = selected |> Option.map _.model |> Option.orElse model |> Option.defaultValue ""
                  effort = selected |> Option.bind _.reasoningEffort |> Option.orElse effort
                  directory = full
                  tools = defaultArg whitelist available
                  mode =
                    choose setup.permission_mode _.permission_mode
                    |> Option.map PermissionModes.toCore
                    |> Option.defaultValue config.permissions.mode }

            let binding =
                if setup.profile.IsSome || setup.raw_prompt = Some true then
                    Some
                        { name = setup.profile
                          rawPrompt =
                            setup.raw_prompt
                            |> Option.orElseWith (fun () -> profile |> Option.bind _.raw_prompt)
                            |> Option.defaultValue false }
                else
                    None

            return settings, binding, (profile |> Option.bind _.display_name)
        }

    let private target (service: AgentService) (request: Galatea.Protocol.Message) =
        match request.target with
        | MessageTarget.Session id -> service.Resolve id
        | MessageTarget.Selector(selector, setup) ->
            result {
                let existing session =
                    check
                        ({ setup with workdir = None } = SessionSetup.empty)
                        "Model, instructions and profile options are accepted only with a new root selector."
                    |> Result.map (fun () -> session)

                let id = Selectors.session selector

                match service.Store.Session id with
                | Some session -> return! existing session
                | None ->
                    let! settings, binding, title = prepareSession service setup
                    return! service.FindOrCreateSession(settings, binding, id, selector, title, existing)
            }

    let private prepareMember (service: AgentService) spec =
        let validate = CollaborationChecks.handle "$.handle"

        result {
            match spec with
            | ChannelMemberSpec.Human handle ->
                let! handle = validate handle

                return
                    ChannelRouting.memberOf ChannelActorKind.Human (handle.ToLowerInvariant()) handle, (fun () -> Ok())
            | ChannelMemberSpec.Session(id, requested) ->
                let! session =
                    service.Store.Session(SessionId id)
                    |> ofOption "The root Session is unavailable."

                do! check (session.parent.IsNone && not session.closed) "Only open root Sessions can join a channel."
                let! handle = validate (defaultArg requested (service.PrimaryHandle session))
                return ChannelRouting.memberOf ChannelActorKind.Session id handle, (fun () -> Ok())
            | ChannelMemberSpec.Profile(profile, workdir, requested, provider, model, effort) ->
                let! handle = validate (defaultArg requested profile)

                let setup =
                    { SessionSetup.empty with
                        profile = Some profile
                        workdir = Some workdir
                        provider = provider
                        model = model
                        reasoning_effort = effort }

                let! settings, binding, title = prepareSession service setup
                let selector = handle + "-" + Guid.NewGuid().ToString("N")
                let id = Selectors.session selector

                let create () =
                    service.FindOrCreateSession(
                        settings,
                        binding,
                        id,
                        selector,
                        title |> Option.orElse (Some handle),
                        (fun _ -> Error "The generated root selector is already in use.")
                    )
                    |> Result.map ignore

                return ChannelRouting.memberOf ChannelActorKind.Session (text id) handle, create
        }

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
        | MessageTarget.Selector(selector, setup) ->
            number 0
            stringValue selector
            optional stringValue setup.workdir
            optional stringValue setup.model
            optional stringValue setup.reasoning_effort
            optional stringValue setup.provider
            optional stringValue setup.instructions

            if
                setup.profile.IsSome
                || setup.raw_prompt.IsSome
                || setup.tools.IsSome
                || setup.permission_mode.IsSome
            then
                number -1
                optional stringValue setup.profile
                optional flag setup.raw_prompt

                optional
                    (fun tools ->
                        number (List.length tools)
                        List.iter stringValue tools)
                    setup.tools

                optional (fun (mode: SessionPermissionMode) -> stringValue mode.key) setup.permission_mode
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
        | MessageTarget.Selector(selector, _) -> Some(Selectors.session selector)

    let private admit (service: AgentService) (request: Galatea.Protocol.Message) (client: ClientRequest) =
        result {
            let! session = target service request
            do! usable session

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

            let! stored = service.SendInput(session.id, parts, client, request.context_only)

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
                service.FindOrCreateSession(
                    source.settings,
                    service.SessionProfile source.id,
                    id,
                    selector,
                    source.title,
                    (fun _ -> Error "The fork selector already names a Session.")
                )

            BackendFiles.copyFolders
                (service.Store.SessionDirectory source.id)
                (service.Store.SessionDirectory created.id)
                [ "files"; "results"; "tasks" ]

            service.Store.AppendBatch(created.id, kept)

            return created
        }

    let private control (service: AgentService) id (request: ControlRequest) =
        result {
            let! named, action = Controls.decide request
            let! session = service.Resolve named
            let agent = service.Host

            let acknowledge (session: Session) =
                service.PublishSession session.id
                accepted id session.id ("control-" + id) (service.Store.LatestSequence session.id)

            match action with
            | ControlAction.Stop ->
                service.CancelSession session.id
                return acknowledge session
            | ControlAction.Close ->
                service.CloseSession session.id
                return acknowledge session
            | ControlAction.Compact ->
                do! agent.Compact session.id
                return acknowledge session
            | ControlAction.Rewind before ->
                let! view = service.Observe session.id
                let! head = Controls.rewindHead view (agent.IsStepping session.id) before
                do! agent.Rewind(session.id, head)
                return acknowledge session
            | ControlAction.Fork(selector, before) ->
                let! view = service.Observe session.id
                let! kept = Controls.forkMessages view before
                let! created = fork service view.session selector kept
                return acknowledge created
            | ControlAction.Budget budget ->
                service.Store.UpdateSession(session.id, fun s -> { s with budget = budget })
                |> ignore

                return acknowledge session
            | ControlAction.Bind change ->
                do! usable session
                let! directory = change.workdir |> traverseOption existingDirectory

                let! applyBinding =
                    Controls.bind (service.ToolCatalog session |> Map.keys |> Set.ofSeq) change directory

                let! provider =
                    change.provider
                    |> traverseOption (fun name ->
                        service.Configuration.Reload() |> Result.map (fun config -> config, name))

                do!
                    agent.Bind(
                        session.id,
                        fun current ->
                            let updated = applyBinding current

                            match provider with
                            | None -> Ok updated
                            | Some(config, name) ->
                                Config.selectProvider
                                    config
                                    (Config.sessionModel current)
                                    name
                                    change.model
                                    change.reasoning_effort
                                |> Result.map (fun model ->
                                    { updated with
                                        providerProfile = Config.snapshotModel (Some model)
                                        model = model.model
                                        effort = model.reasoningEffort })
                    )

                return acknowledge session
        }

    let private answer (service: AgentService) id selected question reply =
        result {
            let! session = service.Resolve selected
            let! view = service.Observe session.id
            let! task, approval = Answers.decide service.Context view question reply

            do! service.Answer(session.id, task, approval)

            service.PublishSession session.id
            return accepted id session.id question view.historyPosition
        }

    let private rename (service: AgentService) id (request: RenameRequest) =
        result {
            let! session = service.Resolve request.session_id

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

    let private sessions (service: AgentService) id (query: SessionsQuery) =
        (match query.session_id with
         | Some id -> service.ObserveSession(SessionId id) |> Option.toList
         | None -> service.Snapshots(includeClosed = query.include_ended))
        |> Listing.page query
        |> Result.map (fun page -> Notification.Sessions(id, page))

    let private history (service: AgentService) (request: HistoryRead) =
        result {
            let! session = service.Resolve request.session
            let! view = service.Observe session.id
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
            | Request.Message request -> return! service.ChangeSession(fun () -> message service request)
            | Request.Answer(id, session, question, reply) ->
                return! service.ChangeSession(fun () -> answer service id session question reply)
            | Request.Control(id, request) -> return! service.ChangeSession(fun () -> control service id request)
            | Request.Rename(id, request) -> return! service.ChangeSession(fun () -> rename service id request)
            | Request.Sessions(id, query) -> return! sessions service id query
            | Request.Subscribe(id, target) ->
                return Notification.Subscribed(id, target |> Option.map (service.SubscriptionTarget >> text))
            | Request.Profile(id, request) ->
                let! reply = service.ProfileRequest request
                return Notification.Profile(id, reply)
            | Request.Channel(id, request) ->
                let! reply = service.ChangeSession(fun () -> service.ChannelRequest(request, prepareMember service))
                return Notification.Channel(id, reply)
            | Request.HostStatus id ->
                let! status = service.HostStatus cancellation
                return Notification.HostStatus(id, status)
            | Request.DeleteSession(id, target, force) ->
                let! session, count = service.DeleteSession(target, force)
                return Notification.Deleted(id, text session, count)
            | Request.ReadHistory(id, request) ->
                return!
                    history service request
                    |> Result.map (fun reply -> Notification.History(id, reply))
            | Request.Settings(id, SettingsRequest.Capabilities query) ->
                let! session = service.Resolve query.session_id

                return!
                    Capabilities.page (service.ToolCatalog session) session query
                    |> Result.map (fun page -> Notification.Capabilities(id, page))
            | Request.Settings(id, SettingsRequest.Get workdir) ->
                return!
                    service.Configuration.Get workdir
                    |> Result.map (fun output -> Notification.Settings(id, output))
            | Request.Settings(id, SettingsRequest.Update(expected, edits)) ->
                return!
                    service.Configuration.Update(expected, edits)
                    |> Result.map (fun output -> Notification.Settings(id, output))
            | Request.QuitAgent id -> return Notification.Quitting id
        }

    /// Storage and filesystem work stays off the client loop.
    let handle service request (cancellation: CancellationToken) =
        match request with
        | Request.QuitAgent _ -> Task.FromResult(handleSync service request cancellation)
        | _ -> Task.Run((fun () -> handleSync service request cancellation), cancellation)

    /// Waits until the host is idle, then reports accepted work that still needs the user.
    let waitForCompletion (service: AgentService) (admitted: string list) (cancellation: CancellationToken) =
        task {
            let mutable idle = admitted.IsEmpty && not service.ChannelWorkReady

            while not idle do
                cancellation.ThrowIfCancellationRequested()
                let! settled = service.Host.WhenStepsIdle(TimeSpan.FromSeconds 1.)
                idle <- settled && not service.ChannelWorkReady

                if settled && not idle then
                    do! Task.Delay(10, cancellation)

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
          yield!
              service.Snapshots(includeClosed = false)
              |> List.map (fun row -> Notification.Session row.snapshot)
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
            let quiet = Stopwatch.StartNew()

            let period =
                TimeSpan.FromMilliseconds(min 1000.0 (max 50.0 (timeout.TotalMilliseconds / 4.0)))

            try
                while not cancellation.IsCancellationRequested do
                    do! Task.Delay(period, cancellation)

                    if transport.Clients > 0 || service.Host.Busy() || service.ChannelWorkReady then
                        quiet.Restart()
                    elif quiet.Elapsed >= timeout then
                        stop ()
            with :? OperationCanceledException ->
                ()
        }

    let private run
        directory
        (factory: ServiceFactory)
        (idleExit: TimeSpan option)
        beforeStart
        create
        (cancellation: CancellationToken)
        =
        task {
            try
                match BackendDiscovery.claimSupervisor directory with
                | Error detail -> return Error detail
                | Ok claim ->
                    use _claim = claim
                    beforeStart ()
                    AgentDirectory.initialize directory

                    match Config.load directory with
                    | Error detail -> return Error detail
                    | Ok config ->
                        let configuration = ClientSettings.State(directory, config)

                        match! factory directory configuration cancellation with
                        | Error detail -> return Error detail
                        | Ok services ->
                            use _services =
                                { new System.IAsyncDisposable with
                                    member _.DisposeAsync() = ValueTask(services.close ()) }

                            use store = Store.Open(Config.storeDirectory directory)
                            use transport: ClientTransport = create config
                            use shutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation

                            let routingFailure = TaskCompletionSource<exn>()

                            use service =
                                new AgentService(
                                    directory,
                                    configuration,
                                    store,
                                    transport,
                                    services,
                                    (fun failure ->
                                        routingFailure.TrySetResult failure |> ignore
                                        shutdown.Cancel())
                                )

                            let handlers =
                                { request = ClientHandlers.respond (AgentRequests.handle service)
                                  failed = fun _ -> shutdown.Cancel()
                                  stop = shutdown.Cancel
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

                            if routingFailure.Task.IsCompletedSuccessfully then
                                return Error routingFailure.Task.Result.Message
                            else
                                return outcome
            with
            // A stop signal during startup (for example while MCP servers start) is an ordinary shutdown.
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> return Ok()
            // boundary: Entry point of the backend; every fault becomes the text that Program reports.
            | failure -> return Error failure.Message
        }

    /// Runs until the client exits; exiting stops the work.
    let standalone factory directory create cancellation =
        run directory factory None ignore create cancellation

    /// A shared host on a Unix socket. With `idleExit`, it stops after that long without clients or active Sessions.
    let start factory directory idleExit beforeStart ready cancellation =
        run
            directory
            factory
            idleExit
            beforeStart
            (fun config -> SocketInput.create directory config.maxClients ready)
            cancellation
