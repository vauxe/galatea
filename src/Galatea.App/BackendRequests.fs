namespace Galatea.App

open System
open System.IO
open System.Collections.Generic
open System.Text.Json
open System.Threading
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol

/// Handles one client request against the running backend.
module internal BackendRequests =

    let private session value =
        SessionId.tryParse value |> Failures.require

    /// Captured workspace content waits for the message that attaches it.
    /// A token is valid only for the same target and directory, and old tokens expire
    /// first when the count or byte bound is reached.
    type CaptureGrants() =
        let gate = obj ()
        let grants = Dictionary<string, SessionId option * string * string * int64>()
        let order = Queue<string>()
        let mutable bytes = 0L

        member _.Issue(target, workdir, digest, byteLength) =
            lock gate (fun () ->
                while order.Count >= 128 || bytes + byteLength > 64L * 1024L * 1024L do
                    if order.Count = 0 then
                        invalidOp "Capture is too large for the pending capture limit."

                    let old = order.Dequeue()

                    match grants.TryGetValue old with
                    | true, (_, _, _, length) ->
                        bytes <- bytes - length
                        grants.Remove old |> ignore
                    | _ -> ()

                let token = Guid.NewGuid().ToString("N")
                grants[token] <- target, workdir, digest, byteLength
                order.Enqueue token
                bytes <- bytes + byteLength
                token)

        member _.Redeem(target, workdir, tokens) =
            lock gate (fun () ->
                tokens
                |> List.map (fun token ->
                    match grants.TryGetValue token with
                    | true, (selected, directory, digest, _) when selected = target && directory = workdir -> digest
                    | _ -> invalidOp "Captured reference is unavailable for this message target."))

    type Backend =
        { directory: string
          config: HostConfiguration
          limits: ContentLimits
          store: Store
          execution: Execution
          tools: ToolAdapter list
          capabilities: ClientCapabilities.Catalog
          fileAccess: FileAuthority
          validateBinding: SessionBinding -> Result<SessionBinding, string>
          captures: CaptureGrants
          snapshot: Session -> SessionSnapshot
          publishSession: SessionId -> unit
          quitAgent: unit -> unit }

    let private message (backend: Backend) (message: Message) =
        let store = backend.store
        let limits = backend.limits

        let requestedWorkdir, requestedModel, requestedEffort =
            match message.target with
            | MessageTarget.Selector(_, workdir, model, effort) -> workdir, model, effort
            | MessageTarget.Session _ -> None, None, None

        let target, explicitTarget =
            match message.target with
            | MessageTarget.Session id ->
                let id = session id
                id, Some id
            | MessageTarget.Selector(selector, _, _, _) -> SessionId.ofSelector selector |> Failures.require, None

        let existing = store.Session target |> Failures.require

        if explicitTarget.IsSome && existing.IsNone then
            invalidOp "Session is unavailable."

        let workingDirectory =
            match existing with
            | Some session -> session.binding.workingDirectory
            | None ->
                requestedWorkdir
                |> Option.defaultWith (fun () -> invalidOp "New Sessions require an explicit workdir.")

        let workspaceScope =
            if backend.config.localEnabled then
                [ Path.GetFullPath workingDirectory ]
            else
                []

        let scope = workspaceScope @ [ LocalAuthority.root backend.fileAccess.notes ]
        let body = Content.text limits message.text |> Failures.require

        let defaults =
            if existing.IsNone then
                Config.projectModel backend.directory workingDirectory backend.config.model
                |> Failures.require
            else
                backend.config.model

        let selectedBinding =
            existing
            |> Option.map _.binding
            |> Option.defaultValue
                { model = requestedModel |> Option.defaultValue defaults.model
                  dialect = ProviderJson.dialect backend.config.model
                  reasoningEffort = requestedEffort |> Option.orElse defaults.reasoningEffort
                  workingDirectory = Path.GetFullPath workingDirectory
                  tools = backend.tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList
                  readScope = scope
                  writeScope = scope }

        let selector =
            match message.target, existing with
            | MessageTarget.Selector(selector, _, _, _), _ -> selector
            | MessageTarget.Session _, Some session -> session.selector
            | MessageTarget.Session _, None -> invalidOp "Session is unavailable."

        // Runs outside Store locks; Runtime repeats the duplicate check before admission.
        let capture () =
            let current = store.Session target |> Failures.require

            if current.IsSome && (requestedModel.IsSome || requestedEffort.IsSome) then
                invalidOp "Model selection is accepted only with a new root selector."

            if current.IsNone then
                if
                    not (Path.IsPathFullyQualified workingDirectory)
                    || not (Directory.Exists workingDirectory)
                then
                    invalidOp "workdir must be an existing absolute directory."

                backend.validateBinding selectedBinding |> Failures.require |> ignore

            let attachmentDirectory =
                current
                |> Option.map _.binding.workingDirectory
                |> Option.defaultValue workingDirectory

            let digests =
                backend.captures.Redeem(explicitTarget, attachmentDirectory, message.captures)

            Attachments.capture limits store attachmentDirectory body message.attachments
            |> Result.bind (fun assembled -> ClientWorkspace.attachCaptured limits store assembled digests)

        let receipt =
            store.AdmitMessage(
                limits,
                { requestId = message.id
                  selector = selector
                  requestedWorkdir = requestedWorkdir
                  binding = selectedBinding
                  content = body },
                attachments = message.attachments,
                captures = message.captures,
                ?requestedModel = requestedModel,
                ?requestedReasoningEffort = requestedEffort,
                ?target = explicitTarget,
                ?contextOnly =
                    (if message.context_only then
                         Some(message.capture |> Option.map _.GetRawText() |> Option.defaultValue "{}")
                     else
                         None),
                capture = capture
            )
            |> Failures.require

        backend.publishSession receipt.session
        backend.execution.Wake()

        Notification.Accepted(
            message.id,
            SessionId.toText receipt.session,
            EntryId.toText receipt.entry,
            receipt.position
        )

    let private sessions (backend: Backend) id (request: SessionsQuery) =
        let page =
            backend.store.ListSessions(
                request.include_ended,
                request.query,
                request.directory,
                (request.state |> Option.map _.key),
                request.cursor,
                defaultArg request.page_size 30,
                attentionOnly = request.attention_only,
                ?sessionId = (request.session_id |> Option.map session)
            )
            |> Failures.require

        Notification.Sessions(
            id,
            { entries =
                page.sessions
                |> List.map (fun entry ->
                    { snapshot = backend.snapshot entry.session
                      activity = entry.activity
                      priority = int64 entry.priority
                      last_activity = entry.lastActivity })
              cursor = page.continuation }
        )

    let private workspace (backend: Backend) id (request: WorkspaceRequest) cancellation =
        let textCapture =
            match request.action with
            | WorkspaceAction.CaptureText _ -> true
            | _ -> false

        if not backend.config.localEnabled && not textCapture then
            invalidOp "Workspace access is disabled."

        let selected =
            match request.target with
            | WorkspaceTarget.Session value ->
                backend.store.Session(session value)
                |> Failures.require
                |> Option.defaultWith (fun () -> invalidOp "Session is unavailable.")
                |> Some
            | WorkspaceTarget.Directory _ -> None

        let workdir =
            match selected, request.target with
            | Some selected, _ -> selected.binding.workingDirectory
            | None, WorkspaceTarget.Directory directory ->
                if not (Path.IsPathFullyQualified directory) then
                    invalidOp "Workspace workdir must be absolute."

                Path.GetFullPath directory
            | _ -> invalidOp "Session is unavailable."

        if not (Directory.Exists workdir) then
            invalidOp "Workspace directory is unavailable."

        // The user's own reads follow the configured root, or the requested directory without one.
        let authority =
            match backend.fileAccess.workspace with
            | WorkspaceAccess.Root root -> root
            | _ -> LocalAuthority.tryCreate workdir backend.fileAccess.excluded |> Failures.require

        let reads =
            selected |> Option.map _.binding.readScope |> Option.defaultValue [ workdir ]

        let writes =
            selected |> Option.map _.binding.writeScope |> Option.defaultValue [ workdir ]

        let output =
            ClientWorkspace.handle
                backend.limits
                backend.store
                authority
                workdir
                reads
                writes
                request.action
                cancellation
            |> Result.map (function
                | WorkspaceReply.Capture captured ->
                    let token =
                        backend.captures.Issue(
                            selected |> Option.map _.id,
                            workdir,
                            captured.digest,
                            captured.byte_length
                        )

                    WorkspaceReply.Capture { captured with token = token }
                | output -> output)
            |> Failures.require

        Notification.Workspace(id, output)

    /// The token ends work that outlives the client request deadline.
    let handle (backend: Backend) request (cancellation: CancellationToken) =
        cancellation.ThrowIfCancellationRequested()

        if backend.store.IsStopping then
            invalidOp "The host is stopping. New requests are refused."

        match request with
        | Request.Diagnostics(id, selected, call) ->
            let details =
                backend.store.ModelDiagnostics(
                    session selected,
                    call |> Option.map (CallId.tryParse >> Failures.require)
                )
                |> Failures.require

            Notification.Diagnostics(id, JsonSerializer.SerializeToElement details)
        | Request.Answer(id, selected, question, answer) ->
            let target = session selected
            let question = CallId.tryParse question |> Failures.require

            let receipt =
                QuestionTool.answer backend.limits backend.store target question answer
                |> Failures.require

            backend.publishSession target
            backend.execution.Wake()
            Notification.Accepted(id, selected, EntryId.toText receipt.entry, receipt.position)
        | Request.QuitAgent id ->
            backend.quitAgent ()
            Notification.Quitting id
        | Request.Message request -> message backend request
        | Request.Rename(id, request) ->
            let target = session request.session_id

            backend.store.SetSessionTitle(target, request.title)
            |> Failures.require
            |> ignore

            backend.publishSession target
            Notification.Renamed(id, SessionId.toText target)
        | Request.Control(id, control) ->
            let receipt =
                ClientControl.admit backend.limits backend.store backend.validateBinding id control
                |> Failures.require

            backend.publishSession receipt.session
            backend.execution.Wake()

            Notification.Accepted(id, SessionId.toText receipt.session, EntryId.toText receipt.entry, receipt.position)
        | Request.Sessions(id, request) -> sessions backend id request
        | Request.ReadHistory(id, request) -> Notification.History(id, ClientHistory.read backend.store request)
        | Request.Workspace(id, request) -> workspace backend id request cancellation
        | Request.Settings(id, SettingsRequest.Capabilities request) ->
            Notification.Capabilities(
                id,
                ClientCapabilities.handle backend.store backend.tools backend.capabilities request
                |> Failures.require
            )
        | Request.Settings(id, request) ->
            Notification.Settings(
                id,
                ClientSettings.handle backend.directory backend.config request
                |> Failures.require
            )
