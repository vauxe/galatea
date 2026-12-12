namespace Galatea.App.Backend

open Galatea.Core
open System
open System.Buffers.Binary
open System.Runtime.ExceptionServices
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

/// Client requests on the agent core: thin I/O around the pure decisions in `Controls`, `Answers`,
/// `Listing`, `Capabilities`, and `BackendProjection`.
module internal AgentRequests =
    let private text = BackendProjection.sessionText

    let private accepted kind id (session: SessionId) input sequence =
        ServerFrame.Reply(id, HostReply.Accepted(kind, text session, input, sequence))

    let private acknowledge (service: AgentService) id (session: Session) =
        service.PublishSession session.id
        accepted AdmissionKind.Control id session.id ("control-" + id) (service.Store.LatestSequence session.id)

    let private usable (session: Session) =
        check (not session.closed) "The Session is closed."

    let private existingDirectory (service: AgentService) (workdir: AbsolutePath) =
        result {
            do! check (Directory.Exists workdir.value) "workdir must be an existing absolute directory."
            let! path = HostFilePath.resolveRealPath workdir.value
            do! service.ValidateWorkdir path
            return path
        }

    let private prepareSession (service: AgentService) (setup: SessionSetup) =
        result {
            let! full = traverseOption (existingDirectory service) setup.workdir
            let! extraDirs = service.NormalizeExtraDirs(defaultArg setup.extra_dirs [])

            let workspace =
                full
                |> Option.map (fun path -> Workspace.Dir(path, WorkspaceAccess.ReadWrite))
                |> Option.defaultValue Workspace.None

            if setup.worktree <> Some true then
                do! ExtraDir.validate workspace extraDirs

            let! profile = traverseOption service.GetProfile setup.profile
            let! config = service.RefreshConfiguration()

            let! defaults =
                match full with
                | Some path -> Config.projectModel service.Directory path config
                | None -> Ok config.model

            let! applyModel =
                SessionBindings.select
                    service.Configuration
                    config
                    defaults
                    profile
                    {
                        provider = setup.provider
                        model = setup.model
                        effort = Change.toOverride setup.reasoning_effort
                    }

            let choose requested field =
                SessionBindings.fromProfile profile requested field

            let whitelist = choose setup.tools _.tools |> Option.map Set.ofList
            let available = service.RootToolNames

            do!
                check
                    (whitelist |> Option.forall (fun tools -> Set.isSubset tools available))
                    "The tool whitelist contains an unavailable root tool."

            let settings =
                {
                    providerProfile = None
                    instructions = choose setup.instructions (fun role -> Some role.system_prompt)
                    model = ""
                    effort = None
                    workspace = workspace
                    extraDirs = extraDirs
                    profile = setup.profile
                    rawPrompt = choose setup.raw_prompt _.raw_prompt |> Option.defaultValue false
                    tools = defaultArg whitelist available
                    mode =
                        choose setup.permission_mode _.permission_mode
                        |> Option.defaultValue config.permissions.mode
                    escalation =
                        choose setup.escalation _.escalation
                        |> Option.defaultValue config.permissions.escalation
                }

            let title = choose setup.title _.display_name
            return applyModel settings, title, whitelist.IsNone
        }

    let private prepareMember (service: AgentService) spec =
        let key () = Guid.NewGuid().ToString("N")

        let prepare id handle coordinator defaultTools workspace =
            {
                sessionId = id
                handle = handle
                isCoordinator = coordinator
                workspace = workspace
                defaultTools = defaultTools
            }

        result {
            match spec with
            | GroupMemberSpec.ExistingSession(id, requested, memberRole) ->
                let! session =
                    service.Store.Session(SessionId id) |> ofOption "The Session is unavailable."

                do! check (session.parent.IsNone && not session.closed) "Only open root Sessions can join a group."

                let defaultHandle =
                    CollaborationChecks.sessionHandle session.settings.profile session.selector (text session.id)

                let! handle =
                    CollaborationChecks.handle "$.handle" (defaultArg requested defaultHandle)

                return
                    prepare
                        session.id
                        handle
                        memberRole
                        None
                        (MemberWorkspace.Prepared(GroupMemberSession.Existing session.id))
            | GroupMemberSpec.InlineAgent spec ->
                let setup =
                    { SessionSetup.empty with
                        profile = spec.profile
                        instructions = spec.role_prompt
                        workdir = spec.workspace.directory
                        provider = spec.provider
                        model = spec.model
                        reasoning_effort = spec.reasoning_effort
                    }

                let! settings, _, usesDefaults = prepareSession service setup
                let id = SessionId(key ())

                let prepared workspace =
                    Ok(MemberWorkspace.Prepared(GroupMemberSession.Create(id, { settings with workspace = workspace })))

                let! workspace =
                    match spec.workspace.kind, settings.directory with
                    | GroupWorkspace.None, _ -> prepared Workspace.None
                    | GroupWorkspace.DirRo, Some path -> prepared (Workspace.Dir(path, WorkspaceAccess.ReadOnly))
                    | GroupWorkspace.DirRw, Some path -> prepared (Workspace.Dir(path, WorkspaceAccess.ReadWrite))
                    | GroupWorkspace.Worktree, Some path -> Ok(MemberWorkspace.Checkout(settings, path))
                    | _ -> Error "This member requires a directory."

                let defaults =
                    if usesDefaults then
                        Some(fun () -> service.RootToolNames)
                    else
                        None

                return prepare id spec.handle spec.is_coordinator defaults workspace
        }

    // These bytes form part of the persisted schema-v1 idempotency key.
    let private digestOverrides (overrides: IdleOverrides) =
        JsonCodec.writeString JsonCodec.compact (fun writer ->
            writer.WriteStartObject()

            overrides.binding
            |> Option.iter (fun binding ->
                writer.WriteStartObject "binding"

                let text (key: string) =
                    Option.iter (fun (value: string) -> writer.WriteString(key, value))

                text "provider" binding.provider
                text "model" binding.model

                Change.toOverride binding.reasoning_effort
                |> Option.iter (function
                    | Some value -> writer.WriteString("reasoning_effort", value)
                    | None -> writer.WriteNull "reasoning_effort")

                text "workdir" (binding.workdir |> Option.map _.value)

                binding.tools
                |> Option.iter (fun tools ->
                    writer.WritePropertyName "tools"
                    JsonCodec.encode (JsonCodec.list JsonCodec.string) writer tools)

                text "permission_mode" (binding.permission_mode |> Option.map _.key)
                text "escalation" (binding.escalation |> Option.map _.key)

                binding.extra_dirs
                |> Option.iter (fun extras ->
                    writer.WriteStartArray "extra_dirs"

                    for extra in extras do
                        writer.WriteStartObject()
                        writer.WriteString("path", extra.path)
                        writer.WriteString("access", extra.access.key)
                        writer.WriteEndObject()

                    writer.WriteEndArray())

                writer.WriteEndObject())

            overrides.max_budget
            |> Option.iter (fun budget -> writer.WriteNumber("max_budget", budget))

            writer.WriteEndObject())

    /// Hash length-prefixed fields with distinct tags for options and target cases.
    let requestDigest (request: Galatea.Protocol.Message) =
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
            optional stringValue (setup.workdir |> Option.map _.value)
            optional stringValue setup.model
            // Keep existing request digests for omissions and values. Explicit null has its own tag.
            match setup.reasoning_effort with
            | Change.Clear -> number 2
            | effort -> optional stringValue (Change.apply None effort)

            optional stringValue setup.provider
            optional stringValue setup.instructions

            optional stringValue setup.profile
            optional flag setup.raw_prompt

            optional
                (fun tools ->
                    number (List.length tools)
                    List.iter stringValue tools)
                setup.tools

            optional (fun (mode: PermissionMode) -> stringValue mode.key) setup.permission_mode
        | MessageTarget.Session id ->
            number 1
            stringValue id

        stringValue request.text
        number request.attachments.Length
        List.iter stringValue request.attachments
        flag request.context_only

        match request.target with
        | MessageTarget.Selector(_, { max_budget = Some budget }) -> stringValue (string<int64> budget)
        | _ -> ()

        match request.admission with
        | MessageAdmission.RequireIdle overrides ->
            stringValue "require_idle"

            match overrides with
            | Some overrides when overrides.binding.IsSome || overrides.max_budget.IsSome ->
                stringValue (digestOverrides overrides)
            | _ -> ()

        | _ -> ()

        match request.target with
        | MessageTarget.Selector(_, { worktree = Some enabled }) ->
            stringValue "worktree"
            flag enabled
        | _ -> ()

        match request.target with
        | MessageTarget.Selector(_, { extra_dirs = Some extras }) ->
            stringValue "extra_dirs"
            number extras.Length

            for extra in extras do
                stringValue extra.path
                stringValue extra.access.key
        | _ -> ()

        if request.non_interactive then
            stringValue "non_interactive"

        request.json_schema
        |> Option.iter (fun schema ->
            stringValue "json_schema"
            stringValue schema)

        match request.target with
        | MessageTarget.Selector(_, setup) ->
            setup.escalation
            |> Option.iter (fun policy ->
                stringValue "escalation"
                stringValue policy.key)

            setup.title
            |> Option.iter (fun title ->
                stringValue "title"
                stringValue title)
        | MessageTarget.Session _ -> ()

        Convert.ToHexStringLower(hash.GetHashAndReset())

    /// The Session a message names, without checking whether it may receive input.
    let private namedSession (request: Galatea.Protocol.Message) =
        match request.target with
        | MessageTarget.Session id -> SessionId id
        | MessageTarget.Selector(selector, _) -> SessionId(SessionTarget.ofSelector selector)

    let private prepareBinding (service: AgentService) (session: Session) (change: BindingRequest) =
        result {
            do!
                check
                    (change.extra_dirs.IsNone || session.parent.IsNone)
                    "Only root Sessions can change extra directories."

            let! directory = change.workdir |> traverseOption (existingDirectory service)
            let! extraDirs = change.extra_dirs |> traverseOption service.NormalizeExtraDirs

            let! applyBinding =
                Controls.bind
                    (service.ToolCatalog
                        { session with
                            settings =
                                { session.settings with
                                    mode = PermissionMode.Default
                                }
                        }
                     |> Map.keys
                     |> Set.ofSeq)
                    change
                    directory
                    extraDirs

            let! config =
                change.provider |> traverseOption (fun _ -> service.RefreshConfiguration())

            let apply current =
                let updated = applyBinding current

                result {
                    if change.workdir.IsSome && change.extra_dirs.IsNone then
                        do! service.ValidateExtraDirs updated.extraDirs

                    match change.provider, change.model with
                    | None, None -> return updated
                    | _ ->
                        return!
                            SessionBindings.rebind
                                service.Configuration
                                current
                                (fun () -> config |> Option.defaultWith (fun () -> service.Configuration.Current))
                                {
                                    provider = change.provider
                                    model = change.model
                                    effort = Change.toOverride change.reasoning_effort
                                }
                            |> Result.map (fun applyModel ->
                                match applyModel with
                                | Some apply -> apply updated
                                | None -> updated)
                }

            return directory, apply
        }

    let private prepareAdmission
        (service: AgentService)
        id
        (request: Galatea.Protocol.Message)
        (client: ClientRequest)
        =
        result {
            do!
                check
                    (not (String.IsNullOrEmpty request.text) || not request.attachments.IsEmpty)
                    "A message needs text or an attachment."

            let responseSchema = request.json_schema

            do!
                check
                    (not (request.context_only && responseSchema.IsSome))
                    "A response schema requires an isolated user turn."

            let requireIdle, overrides =
                match request.admission with
                | MessageAdmission.RequireIdle overrides -> true, overrides
                | MessageAdmission.Default -> responseSchema.IsSome || request.non_interactive, None

            let existing session =
                result {
                    do! usable session

                    do!
                        check
                            (service.Store.GroupOf session.id).IsNone
                            "This Session belongs to a Group. Post in the Group instead."

                    let! binding =
                        overrides
                        |> Option.bind _.binding
                        |> traverseOption (prepareBinding service session)

                    let workdir = binding |> Option.bind fst |> Option.orElse session.settings.directory

                    return workdir, Option.map snd binding, None
                }

            let! workdir, binding, newRoot =
                match request.target with
                | MessageTarget.Session _ ->
                    service.Store.Session id
                    |> ofOption "Session ID is unavailable."
                    |> Result.bind existing
                | MessageTarget.Selector(selector, setup) ->
                    match service.Store.Session id with
                    | Some session ->
                        check
                            ({ setup with workdir = None } = SessionSetup.empty)
                            "Session creation options are accepted only with a new root selector."
                        |> Result.bind (fun () -> existing session)
                    | None when overrides.IsSome -> Error "Idle overrides require an existing Session."
                    | None ->
                        result {
                            let! settings, title, _ = prepareSession service setup

                            for schema in Option.toList responseSchema do
                                do! JsonSchema.validateSchema schema

                            let! checkout =
                                if setup.worktree = Some true then
                                    result {
                                        let! path =
                                            settings.directory
                                            |> ofOption "A managed worktree requires an explicit workdir."

                                        do!
                                            check
                                                (settings.mode <> PermissionMode.Plan)
                                                "Plan mode cannot create a managed worktree."

                                        return Some path
                                    }
                                else
                                    Ok None

                            return settings.directory, None, Some(settings, selector, title, setup.max_budget, checkout)
                        }

            let! attached = BackendFiles.read workdir request.attachments
            let! plans = BackendContent.plan attached

            let source =
                if request.context_only then
                    Source.System "user-shell"
                else
                    Source.User


            let sendExisting () =
                let owned = ResizeArray<string>()
                let mutable committed = false

                try
                    let files = BackendFiles.save (service.Store.SessionDirectory id) owned plans
                    let parts = BackendContent.messageParts request.text files

                    let sent =
                        if requireIdle then
                            let budget = overrides |> Option.bind _.max_budget

                            service.Host.SendWhenIdle(
                                id,
                                source,
                                parts,
                                client,
                                binding,
                                budget,
                                ?responseSchema = responseSchema
                            )
                        elif request.context_only then
                            service.Host.SendContext(id, source, parts, client)
                        else
                            service.Host.Send(id, parts, client)

                    sent
                    |> Result.map (fun stored ->
                        committed <- true
                        stored)
                finally
                    if not committed then
                        BackendFiles.discard owned |> Option.iter ExceptionDispatchInfo.Throw

            return
                fun cancellation ->
                    match newRoot with
                    | Some(settings, selector, title, budget, checkout) ->
                        let createRoot workspace =
                            let settings = { settings with workspace = workspace }
                            use stage = service.Store.StageSession()
                            let files = BackendFiles.save stage.Path (ResizeArray()) plans
                            let parts = BackendContent.messageParts request.text files

                            let length = service.RootInstructionLength(settings, Set.empty)

                            service.Host.CreateRootInput(
                                settings,
                                id,
                                selector,
                                title,
                                budget,
                                stage,
                                source,
                                parts,
                                client,
                                requireIdle,
                                length,
                                ?responseSchema = responseSchema
                            )

                        match checkout with
                        | Some path -> service.CreateWorktreeRoot(id, path, cancellation, createRoot)
                        | None -> createRoot settings.workspace |> Task.FromResult
                    | None -> sendExisting () |> Task.FromResult
        }

    let private admit service id (request: Galatea.Protocol.Message) client cancellation =
        task {
            match prepareAdmission service id request client with
            | Error reason -> return Error reason
            | Ok store ->
                let! stored =
                    task {
                        try
                            return! store cancellation
                        with
                        | :? IOException
                        | :? UnauthorizedAccessException as error -> return Error error.Message
                    }

                return
                    stored
                    |> Result.map (fun stored ->
                        service.PublishSession id

                        accepted
                            AdmissionKind.Message
                            request.id
                            id
                            (BackendProjection.messageText stored.message.id)
                            stored.sequence)
        }

    /// Redelivery is decided before any state check, so an accepted request keeps its receipt
    /// after the Session closes or its selection settles.
    let private message (service: AgentService) (request: Galatea.Protocol.Message) cancellation =
        let request =
            match request.admission with
            | MessageAdmission.RequireIdle(Some overrides) ->
                let normalized =
                    { overrides with
                        binding = overrides.binding |> Option.filter ((<>) BindingRequest.empty)
                    }

                { request with
                    admission = MessageAdmission.RequireIdle(Some normalized)
                }
            | _ -> request

        let client =
            {
                id = request.command |> Option.map _.commandId |> Option.defaultValue request.id
                digest = requestDigest request
                nonInteractive = request.non_interactive
            }

        let target = namedSession request

        let replay () =
            match service.Store.ReplayReceipt(target, client) with
            | Ok(Some stored) ->
                Some(
                    Ok(
                        accepted
                            AdmissionKind.Message
                            request.id
                            target
                            (BackendProjection.messageText stored.message.id)
                            stored.sequence
                    )
                )
            | Error reason -> Some(Error reason)
            | Ok None -> None

        service.ChangeSessionsAsync(
            [ target ],
            (fun () ->
                match replay () with
                | Some outcome -> Task.FromResult outcome
                | None -> admit service target request client cancellation),
            cancellation = cancellation,
            duringCheckout = (fun refusal -> replay () |> Option.defaultValue (Error refusal) |> Task.FromResult)
        )

    /// Copies the kept messages and stored files of a Session into a new root Session.
    let private fork (service: AgentService) (source: Session) id selector (kept: Galatea.Agent.Message list) =
        result {
            do! check (service.Store.Session id).IsNone "The fork selector already names a Session."

            let! settings =
                match source.settings.workspace with
                | Workspace.Worktree(wt, _) ->
                    Ok
                        { source.settings with
                            workspace =
                                service.Store.GetWorktree wt.id
                                |> Workspace.reviewMount "Worktree unavailable."
                                |> Result.defaultValue Workspace.None
                            extraDirs = []
                        }
                | Workspace.Dir(path, _) ->
                    result {
                        do! service.ValidateWorkdir path
                        do! service.ValidateExtraDirs source.settings.extraDirs
                        return source.settings
                    }
                | Workspace.None -> Ok source.settings

            let! created =
                try
                    service.Host.CreateRootFork(
                        settings,
                        id,
                        selector,
                        source.title,
                        source.activatedTools,
                        source.id,
                        kept
                    )
                with
                | :? InvalidDataException
                | :? IOException
                | :? UnauthorizedAccessException as error -> Error error.Message

            service.PublishSession id
            return created
        }

    let private control (service: AgentService) id request cancellation =
        let change source additional interrupt (apply: Session -> Task<Result<Session, string>>) =
            let run () =
                task {
                    match service.Resolve source with
                    | Error reason -> return Error reason
                    | Ok session ->
                        let! changed = apply session
                        return Result.map (acknowledge service id) changed
                }

            service.ChangeSessionsAsync(
                SessionId source :: additional,
                run,
                ?duringCheckout = (if interrupt then Some(fun _ -> run ()) else None),
                cancellation = cancellation
            )

        let update source apply =
            change source [] false (fun session -> apply session |> Result.map (fun () -> session) |> Task.FromResult)

        match request with
        | ControlRequest.Cancel(source, input) ->
            change source [] true (fun session ->
                service.Host.Interrupt(session.id, ?input = Option.map MessageId input)
                Task.FromResult(Ok session))
        | ControlRequest.Close source ->
            update source (fun session ->
                service.Host.Close session.id
                Ok())
        | ControlRequest.Compact(source, focus) ->
            update source (fun session -> service.Host.Compact(session.id, ?focus = focus))
        | ControlRequest.Rewind(source, before) ->
            change source [] false (fun session ->
                task {
                    match service.Store.ReadRewindTarget(session.id, MessageId before) with
                    | Error reason -> return Error reason
                    | Ok(head, expected) ->
                        let! rewound = service.Host.Rewind(session.id, head, expectedHead = expected)
                        return Result.map (fun () -> session) rewound
                })
        | ControlRequest.Fork(source, selector, before) ->
            let destination = SessionId(SessionTarget.ofSelector selector)

            change source [ destination ] false (fun session ->
                service.Store.ReadForkPath(session.id, Option.map MessageId before)
                |> Result.bind (fun (source, kept) -> fork service source destination selector kept)
                |> Task.FromResult)
        | ControlRequest.Budget(source, tokens) ->
            update source (fun session ->
                service.Host.SetBudget(session.id, if tokens = 0L then None else Some tokens)
                Ok())
        | ControlRequest.Bind(_, binding) when binding = BindingRequest.empty ->
            Task.FromResult(Error "bind requires an execution setting to change.")
        | ControlRequest.Bind(source, binding) ->
            update source (fun session ->
                result {
                    do! usable session
                    let! _, apply = prepareBinding service session binding
                    return! service.Host.Bind(session.id, apply, requiresIdle = binding.extra_dirs.IsSome)
                })

    let private answer (service: AgentService) id selected question reply =
        result {
            let! session = service.Resolve selected

            let tasks, position = service.Store.ObserveUnfinishedTasks session.id
            let! task, approval = Answers.decide service.Context session tasks question reply

            do! service.Answer(task, approval)

            service.PublishSession session.id
            return accepted AdmissionKind.Answer id session.id question position
        }

    let private rename (service: AgentService) id (request: RenameRequest) =
        result {
            let! session = service.Resolve request.session_id

            let title =
                if String.IsNullOrWhiteSpace request.title then
                    None
                else
                    Some request.title

            do! check (service.Store.SetTitle(session.id, title)) "The Session is unavailable."

            service.PublishSession session.id
            return ServerFrame.Reply(id, HostReply.Renamed(text session.id))
        }

    let private sessions (service: AgentService) id (query: SessionsQuery) =
        match service.SessionPage query with
        | Ok page -> ServerFrame.Reply(id, HostReply.Sessions(page))
        | Error reason ->
            ServerFrame.Problem
                {
                    owner = ProblemOwner.Request id
                    code = ProblemCode.InvalidRequest
                    text = reason
                }

    let private history (service: AgentService) id (request: HistoryRead) =
        result {
            let! session = service.Resolve request.session

            let reply value =
                ServerFrame.Reply(id, HostReply.History(text session.id, value))

            match request.view with
            | HistoryReadView.Context ->
                return!
                    service.Host.ContextBreakdown session.id
                    |> ofOption "Session is unavailable."
                    |> Result.map (BackendProjection.contextBreakdown >> HistoryReply.Context >> reply)
            | HistoryReadView.Conversation query ->
                match service.ConversationPage(session.id, query) with
                | Ok page -> return reply (HistoryReply.Conversation page)
                | Error(code, reason) ->
                    return
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = code
                                text = reason
                            }
            | HistoryReadView.RecordText(record, field, range) ->
                let message, call = BackendProjection.recordKey record

                let resultCall =
                    if field = RecordField.Text || field = RecordField.Diff then
                        call
                    else
                        None

                let stored = service.Store.ReadRecord(session.id, message, ?callId = resultCall)
                let! source = BackendProjection.fieldText stored call field

                let rec windows source =
                    result {
                        match source with
                        | FieldText.Inline value ->
                            let bytes = Utf8.encode value

                            return
                                [
                                    int64 bytes.LongLength,
                                    fun offset count ->
                                        Ok(bytes.AsSpan(int offset, min count (bytes.Length - int offset)).ToArray())
                                ]
                        | FieldText.Stored(FileRef reference) ->
                            let! path =
                                BackendFiles.resolve (service.Store.SessionDirectory session.id) reference

                            let! total, _ = BackendFiles.readWindow 0L 0 path

                            return
                                [
                                    total,
                                    fun offset count -> BackendFiles.readWindow offset count path |> Result.map snd
                                ]
                        | FieldText.Parts parts ->
                            let! sources = traverse windows parts
                            return List.concat sources
                    }

                let slice =
                    result {
                        do! BackendProjection.validTextRange range.offset range.maximumBytes
                        let! sources = windows source
                        let total = sources |> List.sumBy fst
                        do! check (range.offset <= total) "Record text offset exceeds its length."
                        let mutable skip = range.offset
                        let mutable remaining = range.maximumBytes + 4
                        let chunks = ResizeArray<byte array>()

                        for length, read in sources do
                            if skip >= length then
                                skip <- skip - length
                            elif remaining > 0 then
                                let! bytes = read skip remaining
                                chunks.Add bytes
                                remaining <- remaining - bytes.Length
                                skip <- 0L

                        let bytes = chunks |> Seq.toArray |> Array.concat

                        return!
                            BackendProjection.sliceWindow
                                record
                                field
                                range.offset
                                range.maximumBytes
                                total
                                bytes
                                0
                                bytes.Length
                    }

                return! Result.map (HistoryReply.RecordText >> reply) slice
            | HistoryReadView.InputDraft record ->
                let stored = service.Store.ReadRecord(session.id, MessageId record.value)

                return!
                    BackendProjection.inputDraft stored record
                    |> Result.map (HistoryReply.InputDraft >> reply)
        }

    let private deleteSession (service: AgentService) id target force cancellation =
        task {
            (cancellation: CancellationToken).ThrowIfCancellationRequested()

            match! service.DeleteSession(target, force, cancellation) with
            | Ok(session, count) -> return Ok(ServerFrame.Reply(id, HostReply.Deleted(text session, count)))
            | Error refusal ->
                let code, detail =
                    match refusal with
                    | DeleteSessionError.NotFound -> ProblemCode.NotFound, "Session is unavailable."
                    | DeleteSessionError.ActiveSubtree ->
                        ProblemCode.ActiveSubtree,
                        "The Session or a descendant is still open or active. Stop it first or pass --force."
                    | DeleteSessionError.StorageFailure reason ->
                        ProblemCode.Unavailable,
                        "Session storage cleanup failed. Retry deletion after fixing the storage error. "
                        + reason
                    | DeleteSessionError.Stopping ->
                        ProblemCode.Unavailable, "The Session is still stopping. Retry deletion once its work exits."

                return
                    Ok(
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = code
                                text = detail
                            }
                    )
        }

    /// Storage and filesystem work stays off the client loop.
    let private dispatch (service: AgentService) request (cancellation: CancellationToken) =
        let runSync (run: unit -> Result<ServerFrame, string>) =
            Task.Run(
                (fun () ->
                    cancellation.ThrowIfCancellationRequested()
                    run ()),
                cancellation
            )

        let runAsync (run: unit -> Task<Result<ServerFrame, string>>) =
            Task.Run<Result<ServerFrame, string>>(run, cancellation)

        let settings id run =
            runAsync (fun () ->
                task {
                    let! outcome = run ()

                    return
                        outcome
                        |> Result.map (fun output -> ServerFrame.Reply(id, HostReply.Settings(output)))
                })

        match request with
        | Request.Message request ->
            match request.command with
            | Some key when key.storeId <> service.Store.StoreId ->
                Task.FromResult(Error "The command belongs to a different store.")
            | _ -> runAsync (fun () -> message service request cancellation)
        | Request.Run(id, operation) ->
            runSync (fun () ->
                result {
                    let! key =
                        match operation with
                        | RunRequest.Lookup key -> Ok key
                        | RunRequest.Resume(storeId, input) ->
                            if storeId <> service.Store.StoreId then
                                Error "The run belongs to a different store."
                            else
                                service.Host.ResumeRun(MessageId input)
                                |> Result.map (fun () -> RunKey.Input input)

                    match service.Store.LookupRun key with
                    | Some run -> return ServerFrame.Reply(id, HostReply.Run run)
                    | None ->
                        return
                            ServerFrame.Problem
                                {
                                    owner = ProblemOwner.Request id
                                    code = ProblemCode.NotFound
                                    text = "No committed submission found."
                                }
                })
        | Request.Answer(id, session, question, reply) -> runSync (fun () -> answer service id session question reply)
        | Request.Control(id, request) -> runAsync (fun () -> control service id request cancellation)
        | Request.Rename(id, request) ->
            runAsync (fun () ->
                service.ChangeSessions(
                    [ SessionId request.session_id ],
                    (fun () -> rename service id request),
                    cancellation = cancellation
                ))
        | Request.GetSession(id, target) ->
            runSync (fun () ->
                match service.ReadDetail(SessionId target) with
                | Some detail -> Ok(ServerFrame.Reply(id, HostReply.SessionDetail(detail)))
                | None ->
                    Ok(
                        ServerFrame.Problem
                            {
                                owner = ProblemOwner.Request id
                                code = ProblemCode.NotFound
                                text = "Session is unavailable."
                            }
                    ))
        | Request.ContinueSession(id, workdir) ->
            runSync (fun () ->
                existingDirectory service workdir
                |> Result.bind (fun directory -> service.ContinueDetail(directory, cancellation))
                |> Result.map (fun detail -> ServerFrame.Reply(id, HostReply.SessionDetail(detail))))
        | Request.Sessions(id, query) -> runSync (fun () -> Ok(sessions service id query))
        | Request.SubscribeSession(id, session) ->
            runSync (fun () -> Ok(ServerFrame.Reply(id, HostReply.Subscribed(Some session))))
        | Request.Subscribe(id, target) ->
            runSync (fun () ->
                let resolved = target |> Option.map service.SubscriptionTarget
                Ok(ServerFrame.Reply(id, HostReply.Subscribed(resolved |> Option.map text))))
        | Request.Worktree(id, request) ->
            runAsync (fun () ->
                task {
                    let! reply = service.WorktreeRequest(request, cancellation)
                    return Result.map (fun value -> ServerFrame.Reply(id, HostReply.Worktree(value))) reply
                })
        | Request.GroupPreset(id, request) ->
            runSync (fun () ->
                service.GroupPresetRequest request
                |> Result.map (fun reply -> ServerFrame.Reply(id, HostReply.GroupPreset(reply))))
        | Request.Profile(id, request) ->
            runSync (fun () ->
                service.ProfileRequest request
                |> Result.map (fun reply -> ServerFrame.Reply(id, HostReply.Profile(reply))))
        | Request.Group(id, request) ->
            runAsync (fun () ->
                task {
                    let! reply = service.GroupRequest(id, request, prepareMember service, cancellation)

                    return
                        reply
                        |> Result.map (fun result -> ServerFrame.Reply(id, HostReply.Group(result)))
                })
        | Request.HostStatus(id, cursor, size) ->
            runSync (fun () ->
                service.HostStatus(cursor, size, cancellation)
                |> Result.map (fun status -> ServerFrame.Reply(id, HostReply.HostStatus(status))))
        | Request.ReadHistory(id, request) -> runSync (fun () -> history service id request)
        | Request.Settings(id, SettingsRequest.Capabilities query) ->
            runSync (fun () ->
                match query.session_id with
                | Some target ->
                    service.Resolve target
                    |> Result.bind (fun session ->
                        Capabilities.page (service.ToolCatalog session) session.settings.tools query
                        |> Result.map (fun page -> CapabilityPage.Session(text session.id, page.entries, page.cursor)))
                | None ->
                    service.DraftToolCatalog query.profile
                    |> Result.bind (fun (catalog, selected) -> Capabilities.page catalog selected query)
                |> Result.map (fun page -> ServerFrame.Reply(id, HostReply.Capabilities(page))))
        | Request.Settings(id, SettingsRequest.Get workdir) ->
            runSync (fun () ->
                service.GetSettings workdir
                |> Result.map (fun output -> ServerFrame.Reply(id, HostReply.Settings(output))))
        | Request.Settings(id, SettingsRequest.Update(expected, edits)) ->
            runAsync (fun () ->
                task {
                    match! service.UpdateSettings(expected, edits, cancellation) with
                    | Ok output -> return Ok(ServerFrame.Reply(id, HostReply.Settings(output)))
                    | Error SettingsWriteError.Conflict ->
                        return
                            Ok(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request id
                                        code = ProblemCode.Conflict
                                        text = SettingsWriteError.Conflict.text
                                    }
                            )
                    | Error(SettingsWriteError.Refused reason) -> return Error reason
                })
        | Request.Settings(id, SettingsRequest.Reload) -> settings id (fun () -> service.ReloadSettings cancellation)
        | Request.Settings(id, SettingsRequest.AvailableModels provider) ->
            let provider = provider |> Option.map _.value

            runAsync (fun () ->
                task {
                    let! models = service.AvailableModels(provider, cancellation)

                    return
                        models
                        |> Result.map (fun models ->
                            ServerFrame.Reply(id, HostReply.AvailableModels({ provider = provider; models = models })))
                })
        | Request.Btw(id, session, question) ->
            let completion = service.SideQuestion(session, question, cancellation)

            task {
                let! answer = completion

                return
                    answer
                    |> Result.map (fun text -> ServerFrame.Reply(id, HostReply.Btw(session, text)))
            }
        | Request.DeleteSession(id, target, force) ->
            runAsync (fun () -> deleteSession service id target force cancellation)
        | Request.QuitAgent id ->
            cancellation.ThrowIfCancellationRequested()
            Task.FromResult(Ok(ServerFrame.Reply(id, HostReply.Quitting)))

    let handle (service: AgentService) request cancellation =
        service.UseRequest(cancellation, dispatch service request)

    let snapshots (service: AgentService) () =
        [
            ServerFrame.Event(
                HostEvent.Host
                    {
                        instance = service.Context.instance
                        storeId = service.Store.StoreId
                    }
            )
            for index, notice in List.indexed service.Notices do
                if not (String.IsNullOrWhiteSpace notice) then
                    ServerFrame.Event(HostEvent.StartupNotice(service.Context.instance, index, notice))
        ]

/// Entry points with the shape of `AgentHost`; the caller supplies the model and the tools.
module internal AgentBackend =
    let private exitWhenIdle
        (clock: TimeProvider)
        (service: AgentService)
        (admissions: SocketInput.Admissions)
        (listening: Task<int64>)
        (grace: TimeSpan)
        stop
        (cancellation: CancellationToken)
        =
        task {
            try
                let! started = listening.WaitAsync cancellation
                let mutable stopping = false

                while not stopping do
                    let count, admitted, changed = admissions.Snapshot()

                    if count > 0 then
                        do! changed.WaitAsync cancellation
                    else
                        let remaining =
                            if admitted then
                                TimeSpan.Zero
                            else
                                grace - clock.GetElapsedTime started

                        if
                            remaining <= TimeSpan.Zero
                            && service.TrySealIfDrained(fun () -> admissions.TrySeal changed)
                        then
                            stopping <- true
                            stop ()
                        else
                            // Connection changes wake immediately. Without clients, also sample the draining work.
                            let wait =
                                if remaining > TimeSpan.Zero then
                                    remaining
                                else
                                    TimeSpan.FromMilliseconds 50.

                            try
                                do! changed.WaitAsync(wait, clock, cancellation)
                            with :? TimeoutException ->
                                ()
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> ()
            // boundary: An idle watcher fault must stop and join its transport.
            | failure ->
                stop ()
                ExceptionDispatchInfo.Throw failure
        }

    /// A background host may exit after its first connection, or after the initial listening grace.
    let startWithClock
        (clock: TimeProvider)
        maximumClients
        (factory: ServiceFactory)
        directory
        idleExit
        beforeStart
        ready
        (cancellation: CancellationToken)
        =
        let admissions = SocketInput.Admissions()

        let listening =
            TaskCompletionSource<int64>(TaskCreationOptions.RunContinuationsAsynchronously)

        let onListen () =
            listening.SetResult(clock.GetTimestamp())
            ready ()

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

                        use shutdown = CancellationTokenSource.CreateLinkedTokenSource cancellation

                        match! factory directory configuration shutdown.Token with
                        | Error detail -> return Error detail
                        | Ok services ->
                            use _services =
                                { new System.IAsyncDisposable with
                                    member _.DisposeAsync() = ValueTask(services.close ())
                                }

                            use store =
                                Store.Open(Config.storeDirectory directory, cancellation = shutdown.Token)

                            let transport =
                                new SocketInput.SocketTransport(
                                    directory,
                                    maximumClients,
                                    onListen,
                                    admissions,
                                    shutdown.Token
                                )

                            use _transport = transport :> IAsyncDisposable

                            let! service =
                                AgentService.Open(directory, configuration, store, transport, services, shutdown.Token)

                            use _service = service :> IAsyncDisposable

                            let snapshot read =
                                // The admission and read are synchronous inside the publication order.
                                service
                                    .UseRequest(shutdown.Token, fun _ -> Task.FromResult(read ()))
                                    .GetAwaiter()
                                    .GetResult()

                            let handlers =
                                {
                                    request = ClientHandlers.respond (AgentRequests.handle service)
                                    failed = fun _ -> shutdown.Cancel()
                                    stop = shutdown.Cancel
                                    sessionSnapshot =
                                        fun request target ->
                                            snapshot (fun () -> service.SubscribeSession request target)
                                    groupSnapshot = fun target -> snapshot (fun () -> service.SubscribeGroup target)
                                    snapshots = AgentRequests.snapshots service
                                }

                            use watching = CancellationTokenSource.CreateLinkedTokenSource shutdown.Token

                            let watcher =
                                match idleExit with
                                | Some grace ->
                                    exitWhenIdle
                                        clock
                                        service
                                        admissions
                                        listening.Task
                                        grace
                                        shutdown.Cancel
                                        watching.Token
                                | None -> Task.FromResult()

                            let running =
                                task {
                                    try
                                        try
                                            return! transport.Run handlers
                                        with :? OperationCanceledException when shutdown.IsCancellationRequested ->
                                            return Ok()
                                    finally
                                        watching.Cancel()
                                }

                            do! Task.WhenAll(running :> Task, watcher :> Task)

                            return running.Result
            with
            // A stop signal during startup (for example while MCP servers start) is an ordinary shutdown.
            | :? OperationCanceledException when cancellation.IsCancellationRequested -> return Ok()
            // boundary: Entry point of the backend; every fault becomes the text that Program reports.
            | failure -> return Error failure.Message
        }

    let start factory =
        startWithClock TimeProvider.System HostLimits.maxClients factory
