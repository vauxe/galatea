namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.Protocol
open ResultWorkflow

/// Handles one client request against the running backend.
module internal BackendRequests =
    let private session value =
        SessionId.tryParse value |> Result.mapError _.Message

    type Backend =
        { directory: string
          config: HostConfiguration
          limits: ContentLimits
          store: Store
          execution: Execution
          tools: ToolAdapter list
          summarize: ToolRequest -> string option -> CallSummary
          capabilities: ClientCapabilities.Catalog
          fileAccess: HostFileAccess
          validateBinding: SessionBinding -> Result<SessionBinding, string>
          snapshot: Session -> SessionSnapshot
          publishSession: SessionId -> unit
          quitAgent: unit -> unit }

    let private message (backend: Backend) (message: Message) =
        result {
            let store = backend.store
            let limits = backend.limits

            let requestedWorkdir, requestedModel, requestedEffort =
                match message.target with
                | MessageTarget.Selector(_, workdir, model, effort) -> workdir, model, effort
                | MessageTarget.Session _ -> None, None, None

            let! target, explicitTarget =
                match message.target with
                | MessageTarget.Session id -> session id |> Result.map (fun id -> id, Some id)
                | MessageTarget.Selector(selector, _, _, _) ->
                    SessionId.ofSelector selector
                    |> Result.mapError _.Message
                    |> Result.map (fun id -> id, None)

            let! existing = store.Session target
            do! check (explicitTarget.IsNone || existing.IsSome) "Session is unavailable."

            let! workingDirectory =
                match existing with
                | Some session -> Ok session.binding.workingDirectory
                | None -> requestedWorkdir |> ofOption "New Sessions require an explicit workdir."

            let! body = Content.text limits message.text

            let! selectedBinding =
                match existing with
                | Some session -> Ok session.binding
                | None ->
                    result {
                        let! defaults = Config.projectModel backend.directory workingDirectory backend.config.model
                        let! working = HostFilePath.fullPath workingDirectory

                        return
                            { model = requestedModel |> Option.defaultValue defaults.model
                              dialect = ProviderJson.dialect backend.config.model
                              reasoningEffort = requestedEffort |> Option.orElse defaults.reasoningEffort
                              workingDirectory = working
                              tools = backend.tools |> List.map (fun tool -> tool.declaration.name) |> Set.ofList }
                    }

            let! selector =
                match message.target, existing with
                | MessageTarget.Selector(selector, _, _, _), _ -> Ok selector
                | MessageTarget.Session _, Some session -> Ok session.selector
                | MessageTarget.Session _, None -> Error "Session is unavailable."

            // Capture runs outside Store locks; admission rechecks the current state transactionally.
            let capture () =
                result {
                    let! current = store.Session target

                    do!
                        check
                            (current.IsNone || (requestedModel.IsNone && requestedEffort.IsNone))
                            "Model selection is accepted only with a new root selector."

                    if current.IsNone then
                        do!
                            check
                                (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory)
                                "workdir must be an existing absolute directory."

                        do! backend.validateBinding selectedBinding |> Result.map ignore

                    let attachmentDirectory =
                        current
                        |> Option.map _.binding.workingDirectory
                        |> Option.defaultValue workingDirectory

                    let! digests = store.RedeemCaptures(explicitTarget, attachmentDirectory, message.captures)
                    let! assembled = Attachments.capture limits store attachmentDirectory body message.attachments
                    return! ClientWorkspace.attachCaptured limits store assembled digests
                }

            let! receipt =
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
                             Some(message.capture |> Option.map HostJson.serialize |> Option.defaultValue "{}")
                         else
                             None),
                    capture = capture
                )

            backend.publishSession receipt.session
            backend.execution.Wake()

            return
                Notification.Accepted(
                    message.id,
                    SessionId.toText receipt.session,
                    EntryId.toText receipt.entry,
                    receipt.position
                )
        }

    let private sessions (backend: Backend) id (request: SessionsQuery) =
        result {
            let! selected = traverseOption session request.session_id

            let! stateFilter =
                match request.state |> Option.map (fun state -> state.toRuntime) with
                | Some None -> Error "Unknown Session state filter."
                | Some(Some state) -> Ok(Some state)
                | None -> Ok None

            let! page =
                backend.store.ListSessions(
                    request.include_ended,
                    request.query,
                    request.directory,
                    stateFilter,
                    request.cursor,
                    defaultArg request.page_size 30,
                    attentionOnly = request.attention_only,
                    ?sessionId = selected
                )

            return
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
        }

    let private workspace (backend: Backend) id (request: WorkspaceRequest) cancellation =
        result {
            let textCapture =
                match request.action with
                | WorkspaceAction.CaptureText _ -> true
                | _ -> false

            do! check (backend.config.localEnabled || textCapture) "Workspace access is disabled."

            let! selected =
                match request.target with
                | WorkspaceTarget.Session value ->
                    result {
                        let! target = session value
                        let! selected = backend.store.Session target
                        let! selected = selected |> ofOption "Session is unavailable."
                        return Some selected
                    }
                | WorkspaceTarget.Directory _ -> Ok None

            let! workdir =
                match selected, request.target with
                | Some selected, _ -> Ok selected.binding.workingDirectory
                | None, WorkspaceTarget.Directory directory ->
                    result {
                        do! check (Path.IsPathFullyQualified directory) "Workspace workdir must be absolute."
                        return! HostFilePath.fullPath directory
                    }
                | _ -> Error "Session is unavailable."

            do! check (Directory.Exists workdir) "Workspace directory is unavailable."
            // User reads follow the configured root, or the requested directory without one.
            let! authority =
                match backend.fileAccess.workspace with
                | WorkspaceAccess.Root root -> Ok root
                | _ ->
                    HostFileAuthority.tryCreate workdir backend.fileAccess.excluded
                    |> Result.mapError _.Message

            let! output =
                ClientWorkspace.handle
                    backend.limits
                    backend.store
                    authority
                    workdir
                    (fun digest byteLength ->
                        backend.store.IssueCapture(selected |> Option.map _.id, workdir, digest, byteLength))
                    request.action
                    cancellation

            return Notification.Workspace(id, output)
        }

    /// The token ends work that outlives the client request deadline.
    let private handleSync (backend: Backend) request (cancellation: CancellationToken) =
        result {
            cancellation.ThrowIfCancellationRequested()
            do! check (not backend.store.IsStopping) "The host is stopping. New requests are refused."

            match request with
            | Request.Diagnostics(id, selected, call) ->
                let! target = session selected
                let! call = traverseOption (CallId.tryParse >> Result.mapError _.Message) call
                let! details = backend.store.ModelDiagnostics(target, call)
                return Notification.Diagnostics(id, HostJson.serializeToElement details)
            | Request.Answer(id, selected, question, answer) ->
                let! target = session selected
                let! question = CallId.tryParse question |> Result.mapError _.Message
                let! receipt = QuestionTool.answer backend.limits backend.store target question answer
                backend.publishSession target
                backend.execution.Wake()
                return Notification.Accepted(id, selected, EntryId.toText receipt.entry, receipt.position)
            | Request.QuitAgent id ->
                backend.quitAgent ()
                return Notification.Quitting id
            | Request.Message request -> return! message backend request
            | Request.Rename(id, request) ->
                let! target = session request.session_id
                do! backend.store.SetSessionTitle(target, request.title) |> Result.map ignore
                backend.publishSession target
                return Notification.Renamed(id, SessionId.toText target)
            | Request.Control(id, control) ->
                let! receipt = ClientControl.admit backend.limits backend.store backend.validateBinding id control
                backend.publishSession receipt.session
                backend.execution.Wake()

                return
                    Notification.Accepted(
                        id,
                        SessionId.toText receipt.session,
                        EntryId.toText receipt.entry,
                        receipt.position
                    )
            | Request.Sessions(id, request) -> return! sessions backend id request
            | Request.ReadHistory(id, request) ->
                return!
                    ClientHistory.read backend.store backend.summarize request
                    |> Result.map (fun output -> Notification.History(id, output))
            | Request.Workspace(id, request) -> return! workspace backend id request cancellation
            | Request.Settings(id, SettingsRequest.Capabilities request) ->
                return!
                    ClientCapabilities.handle backend.store backend.tools backend.capabilities request
                    |> Result.map (fun output -> Notification.Capabilities(id, output))
            | Request.Settings(id, request) ->
                return!
                    ClientSettings.handle backend.directory backend.config request
                    |> Result.map (fun output -> Notification.Settings(id, output))
        }

    /// Keep synchronous storage and filesystem work off the client loop. Transport admission retains
    /// its slot until this physical task ends, even when its cancellation deadline has passed.
    let handle backend request (cancellation: CancellationToken) =
        match request with
        | Request.QuitAgent _ -> task { return handleSync backend request cancellation }
        | _ -> Task.Run((fun () -> handleSync backend request cancellation), cancellation)
