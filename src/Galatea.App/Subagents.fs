namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

type private StartRequest =
    { initial: AgentContent
      toolNames: string list }

type private PendingSession =
    { handle: string
      request: StartRequest
      parent: ThreadId
      child: ThreadId }

type private StoredSession = { handle: string; child: ThreadId }

type SubagentHost =
    private
        { contentLimits: ContentLimits
          viewLimits: CurrentViewLimits
          workLimits: AgentWorkLimits
          decisionLimits: DecisionLimits
          maximumContextBytes: int64
          maximumHistoryFacts: int
          maximumActive: int
          modelAttemptTimeout: TimeSpan
          operationAttemptTimeout: TimeSpan
          environment: AgentContent
          decisionFormat: AgentContent
          workingDirectory: NonBlankText
          allowed: Map<string, ToolPublication * CapabilityAdapter>
          store: AgentStore
          clock: unit -> int64
          notify: unit -> unit
          syncRoot: obj
          children: Dictionary<string, string>
          running: Dictionary<string, CancellationTokenSource * Task>
          pending: Queue<PendingSession>
          queued: HashSet<string>
          shutdown: CancellationTokenSource
          mutable model: ModelAdapter option }

[<RequireQualifiedAccess>]
type SubagentsFailure =
    | InvalidContentLimits
    | InvalidConfiguration of string

module Subagents =

    [<RequireQualifiedAccess>]
    type private Request =
        | Start of StartRequest
        | Steer of handle: string * message: AgentContent
        | Cancel of handle: string

    let private textContent (limits: ContentLimits) (value: string) =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun text ->
            AgentContent.tryCreate limits [ ContentPart.Text text ]
            |> Result.mapError (sprintf "%A"))

    let private diagnostic (limits: ContentLimits) (status: string) (reason: string) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        root["reason"] <- JsonValue.Create reason

        root.ToJsonString()
        |> textContent limits
        |> Result.defaultWith (fun _ ->
            textContent limits "{\"status\":\"unavailable\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid subagent diagnostic: " + failure)))
        |> Problem.create

    let private unknown (accepted: Set<string>) (root: JsonElement) =
        root.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name accepted))
        |> Option.map _.Name

    let private required (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> Ok value
        | false, _ -> Error(sprintf "field '%s' is required" name)

    let private stringValue name (value: JsonElement) =
        JsonValue.toResult (sprintf "field '%s' must be a string" name) value

    let private optional (name: string) parse (root: JsonElement) =
        match root.TryGetProperty name with
        | false, _ -> Ok None
        | true, value -> parse name value |> Result.map Some

    let private strings name (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            Error(sprintf "field '%s' must be an array" name)
        else
            let values = value.EnumerateArray() |> Seq.toList

            let rec collect parsed =
                function
                | [] -> Ok(List.rev parsed)
                | head :: tail -> stringValue name head |> Result.bind (fun item -> collect (item :: parsed) tail)

            collect [] values

    let private parseStart (host: SubagentHost) (root: JsonElement) =
        match unknown (set [ "operation"; "prompt"; "material"; "tools" ]) root with
        | Some field -> Error(sprintf "subagent start does not accept field '%s'" field)
        | None ->
            match
                required "prompt" root |> Result.bind (stringValue "prompt"),
                optional "material" strings root,
                optional "tools" strings root
            with
            | Ok prompt, Ok material, Ok tools ->
                let names = Option.defaultValue [] tools

                if names.Length <> (names |> List.distinct |> List.length) then
                    Error "field 'tools' must not contain duplicate names"
                elif names |> List.exists (fun name -> not (Map.containsKey name host.allowed)) then
                    Error "field 'tools' selects a tool outside the configured child surface"
                else
                    let parts = prompt :: Option.defaultValue [] material

                    let rec content collected =
                        function
                        | [] ->
                            AgentContent.tryCreate host.contentLimits (List.rev collected)
                            |> Result.mapError (sprintf "%A")
                        | value :: tail ->
                            ExactText.tryCreate host.contentLimits.maxInlineUtf8Bytes value
                            |> Result.mapError (sprintf "%A")
                            |> Result.bind (fun text -> content (ContentPart.Text text :: collected) tail)

                    content [] parts
                    |> Result.map (fun initial -> Request.Start { initial = initial; toolNames = names })
            | Error failure, _, _
            | _, Error failure, _
            | _, _, Error failure -> Error failure

    let private parseHandle value =
        stringValue "handle" value
        |> Result.bind (fun handle ->
            OperationId.tryParse handle
            |> Result.map OperationId.toText
            |> Result.mapError (fun _ -> "field 'handle' is invalid"))

    let private parseSteer (host: SubagentHost) (root: JsonElement) =
        match unknown (set [ "operation"; "handle"; "message" ]) root with
        | Some field -> Error(sprintf "subagent steer does not accept field '%s'" field)
        | None ->
            match required "handle" root |> Result.bind parseHandle, required "message" root with
            | Ok handle, Ok message ->
                stringValue "message" message
                |> Result.bind (textContent host.contentLimits)
                |> Result.map (fun content -> Request.Steer(handle, content))
            | Error failure, _
            | _, Error failure -> Error failure

    let private parseCancel (root: JsonElement) =
        match unknown (set [ "operation"; "handle" ]) root with
        | Some field -> Error(sprintf "subagent cancel does not accept field '%s'" field)
        | None -> required "handle" root |> Result.bind parseHandle |> Result.map Request.Cancel

    let private parse (host: SubagentHost) input =
        ToolJson.singleText "subagent" input
        |> Result.bind (MachineJson.parseObject "subagent arguments")
        |> Result.bind (fun root ->
            required "operation" root
            |> Result.bind (stringValue "operation")
            |> Result.bind (function
                | "start" -> parseStart host root
                | "steer" -> parseSteer host root
                | "cancel" -> parseCancel root
                | _ -> Error "field 'operation' must be start, steer, or cancel"))

    let private childThread handle =
        ThreadId.derive [ handle; "scratch" ] |> Result.mapError (sprintf "%A")

    let private terminalId handle =
        EventId.derive [ handle; "subagent-terminal" ] |> Result.mapError (sprintf "%A")

    let private eventSource handle channel =
        let principal =
            AuthenticatedPrincipal.tryCreate handle "galatea-subagent-session"
            |> Result.mapError (sprintf "%A")

        principal
        |> Result.bind (fun value ->
            EventSource.tryCreate "subagent" channel (Some value)
            |> Result.mapError (sprintf "%A"))

    let private storedSessions store =
        AgentStore.activeThreadsByFirstEventAdapter "subagent" store
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun threads ->
            threads
            |> List.fold
                (fun result (threadId, source) ->
                    result
                    |> Result.bind (fun sessions ->
                        match EventSource.authenticatedPrincipal source with
                        | Some principal when
                            String.Equals(
                                AuthenticatedPrincipal.assurance principal,
                                "galatea-subagent-session",
                                StringComparison.Ordinal
                            )
                            ->
                            let handle = AuthenticatedPrincipal.identity principal

                            match OperationId.tryParse handle, childThread handle with
                            | Ok _, Ok expected when ThreadId.toText expected = threadId ->
                                if
                                    sessions
                                    |> List.exists (fun (session: StoredSession) -> session.handle = handle)
                                then
                                    Error "one subagent handle owns more than one child thread"
                                else
                                    Ok({ handle = handle; child = expected } :: sessions)
                            | _ -> Error "a stored subagent source does not match its child thread"
                        | _ -> Error "a stored subagent source has no valid session principal"))
                (Ok [])
            |> Result.map List.rev)

    let private terminalExists (host: SubagentHost) (handle: string) =
        terminalId handle
        |> Result.bind (fun id ->
            AgentStore.tryReadEvent host.store (EventId.toText id)
            |> Result.mapError (sprintf "%A"))
        |> Result.map Option.isSome

    let private terminalContent (host: SubagentHost) (status: string) (handle: string) (report: string option) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        root["handle"] <- JsonValue.Create handle
        report |> Option.iter (fun value -> root["report"] <- JsonValue.Create value)
        root.ToJsonString() |> textContent host.contentLimits

    let private emitTerminal
        (host: SubagentHost)
        (parentThread: ThreadId)
        (handle: string)
        (status: string)
        (report: string option)
        =
        match terminalId handle, eventSource handle "terminal", terminalContent host status handle report with
        | Error failure, _, _
        | _, Error failure, _
        | _, _, Error failure -> Error failure
        | Ok id, Ok source, Ok content ->
            match
                AgentInbox.admitDerivedWithDisposition
                    host.contentLimits
                    host.store
                    id
                    parentThread
                    source
                    EventKind.CapabilityResult
                    (AgentContent.content content)
                    (host.clock ())
            with
            | Ok(_, created) ->
                host.notify ()
                Ok created
            | Error failure ->
                terminalExists host handle
                |> Result.bind (fun exists -> if exists then Ok false else Error(sprintf "%A" failure))

    let private reportText content =
        match AgentContent.content content with
        | [ ContentPart.Text text ] -> Ok(ExactText.value text)
        | _ -> Error "a scratch report must be one text reply"

    let private publicationName publication =
        publication
        |> ToolPublication.contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value

    let private selected (host: SubagentHost) (names: string list) =
        names |> List.choose (fun name -> Map.tryFind name host.allowed)

    let private capabilities selectedTools =
        let values =
            [ DecisionPermission.Call Capability.Reply; DecisionPermission.Continue ]
            @ (selectedTools
               |> List.map (fst >> ToolPublication.contract >> Capability.Tool >> DecisionPermission.Call))

        DecisionPermissions.tryCreate values.Length values
        |> Result.mapError (sprintf "%A")

    let private isolatedViews (host: SubagentHost) =
        CurrentViews.tryCreate host.viewLimits (Profile.create host.environment) [] []
        |> Result.mapError (sprintf "%A")

    let private childContext
        (host: SubagentHost)
        (selectedTools: (ToolPublication * CapabilityAdapter) list)
        (reply: CapabilityAdapter)
        (state: AgentState)
        (event: AgentEvent)
        =
        match isolatedViews host, capabilities selectedTools with
        | Error failure, _
        | _, Error failure -> Error failure
        | Ok views, Ok allowed ->
            let fingerprints =
                (Capability.Reply, reply.fingerprint)
                :: (selectedTools
                    |> List.map (fun (publication, adapter) ->
                        Capability.Tool(ToolPublication.contract publication), adapter.fingerprint))
                |> Map.ofList

            let settings: AgentContextSettings =
                { contentLimits = host.contentLimits
                  maximumUtf8Bytes = host.maximumContextBytes
                  maximumHistoryFacts = host.maximumHistoryFacts
                  decisionLimits = host.decisionLimits
                  instruction = host.environment
                  decisionFormat = host.decisionFormat
                  permissions = allowed
                  capabilityFingerprints = fingerprints }

            AgentContext.buildWithViews settings views host.store state event
            |> Result.mapError (sprintf "%A")

    let private completionHandler (host: SubagentHost) (parentThread: ThreadId) (handle: string) =
        { adapter = "subagent:reply"
          fingerprint = CapabilityFingerprint.derive [ "subagent:reply"; ThreadId.toText parentThread; handle ]
          replayPolicy = ReplayPolicy.Repeatable
          createsResultEvent = false
          exclusionKey = fun _ _ -> Ok None
          reconcile =
            Some(fun _ call _ ->
                let result =
                    match call with
                    | CapabilityCall.Reply content ->
                        match reportText content with
                        | Error failure -> CallOutcome.Refused(diagnostic host.contentLimits "refused" failure)
                        | Ok report ->
                            match emitTerminal host parentThread handle "completed" (Some report) with
                            | Ok _ -> CallOutcome.Returned None
                            | Error failure ->
                                CallOutcome.Indeterminate(diagnostic host.contentLimits "indeterminate" failure)
                    | _ ->
                        CallOutcome.Refused(diagnostic host.contentLimits "refused" "scratch reply handler mismatch")

                Task.FromResult result)
          execute =
            fun _ call _ ->
                let result =
                    match call with
                    | CapabilityCall.Reply content ->
                        match reportText content with
                        | Error failure -> CallOutcome.Refused(diagnostic host.contentLimits "refused" failure)
                        | Ok report ->
                            match emitTerminal host parentThread handle "completed" (Some report) with
                            | Ok _ -> CallOutcome.Returned None
                            | Error failure ->
                                CallOutcome.Indeterminate(diagnostic host.contentLimits "indeterminate" failure)
                    | _ -> CallOutcome.Refused(diagnostic host.contentLimits "refused" "scratch reply handler mismatch")

                Task.FromResult result }

    let private sessionSettings
        (host: SubagentHost)
        (parentThread: ThreadId)
        (handle: string)
        (selectedTools: (ToolPublication * CapabilityAdapter) list)
        (model: ModelAdapter)
        =
        let byContract =
            selectedTools
            |> List.map (fun (publication, handler) -> ToolPublication.contract publication, handler)
            |> Map.ofList

        let reply = completionHandler host parentThread handle

        let childModel =
            { adapter = model.adapter + ":subagent"
              decide =
                fun operationId context cancellation ->
                    task {
                        let! outcome = model.decide operationId context cancellation

                        return
                            match outcome with
                            | CallOutcome.Returned response ->
                                let decision = response.decision
                                let calls = Decision.calls decision

                                let hasReply =
                                    calls
                                    |> List.exists (function
                                        | CapabilityCall.Reply _ -> true
                                        | _ -> false)

                                if
                                    hasReply
                                    && (calls.Length <> 1
                                        || not (List.isEmpty (Decision.changes decision))
                                        || Option.isSome (Decision.continuation decision))
                                then
                                    CallOutcome.Refused(
                                        diagnostic
                                            host.contentLimits
                                            "refused"
                                            "a scratch reply must be the complete decision"
                                    )
                                else
                                    CallOutcome.Returned response
                            | other -> other
                    } }

        { contentLimits = host.contentLimits
          viewLimits = host.viewLimits
          workLimits = host.workLimits
          decisionBlocker = terminalId handle |> Result.map Some |> Result.defaultWith invalidOp
          modelAttemptTimeout = host.modelAttemptTimeout
          operationAttemptTimeout = host.operationAttemptTimeout
          clock = host.clock
          buildContext = childContext host selectedTools reply
          model = childModel
          resolveCapability =
            function
            | CapabilityCall.Reply _ -> Some reply
            | CapabilityCall.Tool tool -> Map.tryFind (ToolRequest.contract tool) byContract
            | _ -> None }

    let private ensureSession (host: SubagentHost) (handle: string) (request: StartRequest) =
        match childThread handle, AgentOperation.thread host.store handle with
        | Error failure, _ -> Error failure
        | _, Error failure -> Error(sprintf "%A" failure)
        | Ok child, Ok parent ->
            AgentSession.ensureThread child host.workingDirectory host.store
            |> Result.mapError (sprintf "%A")
            |> Result.map (fun result ->
                lock host.syncRoot (fun () ->
                    match host.children.TryGetValue handle with
                    | true, existing when existing <> ThreadId.toText child ->
                        invalidOp "one subagent handle resolved to two child threads"
                    | _ -> host.children[handle] <- ThreadId.toText child)

                result)
            |> Result.bind (fun (_, threadCreated) ->
                EventId.derive [ handle; "subagent-initial" ]
                |> Result.mapError (sprintf "%A")
                |> Result.bind (fun eventId ->
                    eventSource handle "initial"
                    |> Result.bind (fun source ->
                        AgentInbox.admitDerivedWithDisposition
                            host.contentLimits
                            host.store
                            eventId
                            child
                            source
                            EventKind.Input
                            (AgentContent.content request.initial)
                            (host.clock ())
                        |> Result.mapError (sprintf "%A")
                        |> Result.map (fun (_, eventCreated) ->
                            ThreadContext.id parent, child, threadCreated || eventCreated))))

    let private startRequestFor (host: SubagentHost) (handle: string) =
        AgentOperation.call host.store handle
        |> Result.mapError (sprintf "%A")
        |> Result.bind (function
            | CapabilityCall.Tool tool ->
                parse host (ToolRequest.input tool)
                |> Result.bind (function
                    | Request.Start request -> Ok request
                    | _ -> Error "the handle does not identify a subagent start")
            | _ -> Error "the handle does not identify a tool call")

    let private fail (host: SubagentHost) (parent: ThreadId) (handle: string) (reason: string) =
        emitTerminal host parent handle "failed" (Some reason) |> ignore

    let rec private cleanTerminalThread settings (host: SubagentHost) child =
        task {
            if host.shutdown.IsCancellationRequested then
                return ()
            else
                match AgentStore.closeThreadModelWork host.store (ThreadId.toText child) (host.clock ()) with
                | Error _ ->
                    do! Task.Delay(20, host.shutdown.Token)
                    return! cleanTerminalThread settings host child
                | Ok _ ->
                    let! advanced = AgentLoop.advanceCapabilityInThread settings host.store child host.shutdown.Token

                    match advanced with
                    | Error _ ->
                        do! Task.Delay(20, host.shutdown.Token)
                        return! cleanTerminalThread settings host child
                    | Ok AgentLoopStep.Idle -> return ()
                    | Ok AgentLoopStep.RetryLater ->
                        do! Task.Delay(20, host.shutdown.Token)
                        return! cleanTerminalThread settings host child
                    | Ok AgentLoopStep.OperationProcessed -> return! cleanTerminalThread settings host child
        }

    let rec private runSession
        (host: SubagentHost)
        (handle: string)
        (request: StartRequest)
        (parent: ThreadId)
        (child: ThreadId)
        (cancellation: CancellationToken)
        =
        task {
            let mutable cleanupComplete = false

            try
                let model =
                    host.model
                    |> Option.defaultWith (fun () -> invalidOp "the subagent model is not active")

                let tools = selected host request.toolNames
                let settings = sessionSettings host parent handle tools model

                try
                    let mutable running = true

                    while running && not cancellation.IsCancellationRequested do
                        match terminalExists host handle with
                        | Error failure ->
                            fail host parent handle failure
                            running <- false
                        | Ok true -> running <- false
                        | Ok false ->
                            let! advanced = AgentLoop.advanceThread settings host.store child cancellation

                            match advanced with
                            | Error failure ->
                                fail host parent handle (sprintf "%A" failure)
                                running <- false
                            | Ok AgentLoopStep.Idle ->
                                fail host parent handle "the scratch context ended without a reply"
                                running <- false
                            | Ok AgentLoopStep.RetryLater -> do! Task.Delay(20, cancellation)
                            | Ok AgentLoopStep.OperationProcessed -> ()
                with
                | :? OperationCanceledException -> ()
                | failure ->
                    match AgentOperation.thread host.store handle with
                    | Ok parent ->
                        fail host (ThreadContext.id parent) handle ("scratch runner failed: " + failure.Message)
                    | Error _ -> ()

                match terminalExists host handle with
                | Ok true when not host.shutdown.IsCancellationRequested ->
                    try
                        do! cleanTerminalThread settings host child
                        cleanupComplete <- true
                    with :? OperationCanceledException ->
                        ()
                | _ -> ()
            finally
                completeRunning host handle (if cleanupComplete then Some child else None)
        }

    and private launchLocked (host: SubagentHost) (session: PendingSession) =
        let cancellation =
            CancellationTokenSource.CreateLinkedTokenSource(host.shutdown.Token)

        let work =
            Task.Run(fun () ->
                runSession host session.handle session.request session.parent session.child cancellation.Token :> Task)

        host.running.Add(session.handle, (cancellation, work))

    and private completeRunning (host: SubagentHost) (handle: string) completedChild =
        lock host.syncRoot (fun () ->
            match host.running.TryGetValue handle with
            | true, (cancellation, _) ->
                host.running.Remove handle |> ignore
                cancellation.Dispose()
            | _ -> ()

            match completedChild with
            | Some child ->
                match host.children.TryGetValue handle with
                | true, existing when existing = ThreadId.toText child -> host.children.Remove handle |> ignore
                | true, _ -> invalidOp "one subagent handle resolved to two child threads"
                | false, _ -> ()
            | None -> ()

            while not host.shutdown.IsCancellationRequested
                  && host.running.Count < host.maximumActive
                  && host.pending.Count > 0 do
                let pending = host.pending.Dequeue()
                host.queued.Remove pending.handle |> ignore

                if not (host.running.ContainsKey pending.handle) then
                    launchLocked host pending)

    and private schedule (host: SubagentHost) (session: PendingSession) =
        lock host.syncRoot (fun () ->
            if host.running.ContainsKey session.handle || host.queued.Contains session.handle then
                Ok false
            elif host.shutdown.IsCancellationRequested then
                Error "the subagent host is stopping"
            elif host.running.Count < host.maximumActive then
                launchLocked host session
                Ok true
            else
                host.pending.Enqueue session
                host.queued.Add session.handle |> ignore
                Ok true)

    let private startOrResume (host: SubagentHost) (handle: string) (request: StartRequest) =
        terminalId handle
        |> Result.bind (fun terminal ->
            AgentStore.bindOperationSubject host.store handle (EventId.toText terminal)
            |> Result.mapError (sprintf "%A"))
        |> Result.bind (fun () ->
            terminalExists host handle
            |> Result.bind (fun terminal ->
                if terminal then
                    Ok(false, false)
                else
                    ensureSession host handle request
                    |> Result.bind (fun (parent, child, created) ->
                        schedule
                            host
                            { handle = handle
                              request = request
                              parent = parent
                              child = child }
                        |> Result.map (fun started -> created, started))))

    let private steer (host: SubagentHost) (operationId: string) (handle: string) (message: AgentContent) =
        startRequestFor host handle
        |> Result.bind (fun request ->
            terminalExists host handle
            |> Result.bind (fun terminal ->
                if terminal then
                    Ok false
                else
                    childThread handle
                    |> Result.bind (fun child ->
                        EventId.derive [ operationId; "subagent-steer" ]
                        |> Result.mapError (sprintf "%A")
                        |> Result.bind (fun eventId ->
                            eventSource handle "steer"
                            |> Result.bind (fun source ->
                                AgentInbox.admitDerivedWithDisposition
                                    host.contentLimits
                                    host.store
                                    eventId
                                    child
                                    source
                                    EventKind.Input
                                    (AgentContent.content message)
                                    (host.clock ())
                                |> Result.mapError (sprintf "%A")
                                |> Result.bind (fun _ ->
                                    ensureSession host handle request
                                    |> Result.bind (fun (parent, child, _) ->
                                        schedule
                                            host
                                            { handle = handle
                                              request = request
                                              parent = parent
                                              child = child }
                                        |> Result.map (fun _ -> true))))))))

    let private cancel (host: SubagentHost) (handle: string) =
        startRequestFor host handle
        |> Result.bind (fun _ ->
            AgentOperation.thread host.store handle
            |> Result.mapError (sprintf "%A")
            |> Result.map ThreadContext.id
            |> Result.bind (fun parent ->
                terminalExists host handle
                |> Result.bind (fun terminal ->
                    if terminal then
                        Ok false
                    else
                        emitTerminal host parent handle "cancelled" None
                        |> Result.map (fun _ ->
                            lock host.syncRoot (fun () ->
                                match host.running.TryGetValue handle with
                                | true, (cancellation, _) -> cancellation.Cancel()
                                | _ -> ())

                            true))))

    let private response (host: SubagentHost) (status: string) (handle: string) (extra: (string * string) option) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        root["handle"] <- JsonValue.Create handle
        extra |> Option.iter (fun (name, value) -> root[name] <- JsonValue.Create value)
        root.ToJsonString() |> textContent host.contentLimits

    let private execute (host: SubagentHost) (operationId: string) (call: CapabilityCall) =
        match call with
        | CapabilityCall.Tool tool ->
            match parse host (ToolRequest.input tool) with
            | Error failure -> CallOutcome.Refused(diagnostic host.contentLimits "refused" failure)
            | Ok(Request.Start request) ->
                match startOrResume host operationId request with
                | Error failure -> CallOutcome.Refused(diagnostic host.contentLimits "refused" failure)
                | Ok(created, started) ->
                    let status =
                        if created then "started"
                        elif started then "resumed"
                        else "terminal"

                    match childThread operationId with
                    | Error failure -> CallOutcome.Indeterminate(diagnostic host.contentLimits "indeterminate" failure)
                    | Ok child ->
                        match response host status operationId (Some("child_thread", ThreadId.toText child)) with
                        | Ok content -> CallOutcome.Returned(Some content)
                        | Error failure ->
                            CallOutcome.Indeterminate(diagnostic host.contentLimits "indeterminate" failure)
            | Ok(Request.Steer(handle, message)) ->
                match steer host operationId handle message with
                | Error failure -> CallOutcome.Refused(diagnostic host.contentLimits "refused" failure)
                | Ok active ->
                    match response host (if active then "accepted" else "inactive") handle None with
                    | Ok content -> CallOutcome.Returned(Some content)
                    | Error failure -> CallOutcome.Indeterminate(diagnostic host.contentLimits "indeterminate" failure)
            | Ok(Request.Cancel handle) ->
                match cancel host handle with
                | Error failure -> CallOutcome.Refused(diagnostic host.contentLimits "refused" failure)
                | Ok active ->
                    match response host (if active then "accepted" else "inactive") handle None with
                    | Ok content -> CallOutcome.Returned(Some content)
                    | Error failure -> CallOutcome.Indeterminate(diagnostic host.contentLimits "indeterminate" failure)
        | _ -> CallOutcome.Refused(diagnostic host.contentLimits "refused" "subagent handles only tool calls")

    let create
        contentLimits
        viewLimits
        workLimits
        decisionLimits
        maximumContextBytes
        maximumHistoryFacts
        maximumActive
        modelAttemptMilliseconds
        operationAttemptMilliseconds
        environment
        workingDirectory
        allowedNames
        (available: ToolRegistry)
        clock
        notify
        store
        =
        if contentLimits.maxParts < 1 || contentLimits.maxInlineUtf8Bytes < 512L then
            Error SubagentsFailure.InvalidContentLimits
        elif
            maximumContextBytes < 1L
            || maximumHistoryFacts < 0
            || maximumActive < 1
            || modelAttemptMilliseconds < 1
            || operationAttemptMilliseconds < 1
            || String.IsNullOrWhiteSpace environment
            || String.IsNullOrWhiteSpace workingDirectory
            || not (Directory.Exists workingDirectory)
        then
            Error(SubagentsFailure.InvalidConfiguration "subagent host settings are invalid")
        else
            let publications = ToolRegistry.publications available

            let availableByName =
                publications
                |> List.choose (fun publication ->
                    ToolRegistry.resolve (ToolPublication.contract publication) available
                    |> Option.map (fun handler -> publicationName publication, (publication, handler)))
                |> Map.ofList

            match
                allowedNames
                |> List.tryFind (fun name -> not (Map.containsKey name availableByName))
            with
            | Some name -> Error(SubagentsFailure.InvalidConfiguration(sprintf "child tool '%s' is unavailable" name))
            | None ->
                let directory =
                    ExactText.tryCreate 16_384L workingDirectory
                    |> Result.mapError (sprintf "%A")
                    |> Result.bind (fun text -> NonBlankText.tryCreate text |> Result.mapError (sprintf "%A"))

                match
                    textContent contentLimits environment,
                    textContent contentLimits DecisionProjection.format,
                    directory
                with
                | Error failure, _, _
                | _, Error failure, _ -> Error(SubagentsFailure.InvalidConfiguration failure)
                | _, _, Error failure -> Error(SubagentsFailure.InvalidConfiguration(sprintf "%A" failure))
                | Ok environmentContent, Ok decisionFormat, Ok directory ->
                    let children = Dictionary<string, string>(StringComparer.Ordinal)

                    match storedSessions store with
                    | Error failure -> Error(SubagentsFailure.InvalidConfiguration failure)
                    | Ok sessions ->
                        sessions
                        |> List.iter (fun session -> children.Add(session.handle, ThreadId.toText session.child))

                        let host =
                            { contentLimits = contentLimits
                              viewLimits = viewLimits
                              workLimits = workLimits
                              decisionLimits = decisionLimits
                              maximumContextBytes = maximumContextBytes
                              maximumHistoryFacts = maximumHistoryFacts
                              maximumActive = maximumActive
                              modelAttemptTimeout = TimeSpan.FromMilliseconds(float modelAttemptMilliseconds)
                              operationAttemptTimeout = TimeSpan.FromMilliseconds(float operationAttemptMilliseconds)
                              environment = environmentContent
                              decisionFormat = decisionFormat
                              workingDirectory = directory
                              allowed =
                                allowedNames
                                |> List.choose (fun name ->
                                    Map.tryFind name availableByName |> Option.map (fun value -> name, value))
                                |> Map.ofList
                              store = store
                              clock = clock
                              notify = notify
                              syncRoot = obj ()
                              children = children
                              running = Dictionary(StringComparer.Ordinal)
                              pending = Queue()
                              queued = HashSet(StringComparer.Ordinal)
                              shutdown = new CancellationTokenSource()
                              model = None }

                        let handler =
                            let fingerprintMaterial =
                                [ yield "subagent"
                                  yield "environment=" + environment
                                  yield "working-directory=" + workingDirectory

                                  for name, (publication, adapter) in Map.toList host.allowed do
                                      yield "tool=" + name

                                      yield
                                          "contract="
                                          + (publication
                                             |> ToolPublication.contract
                                             |> ToolContractKey.digest
                                             |> ContentDigest.toText)

                                      yield
                                          "adapter="
                                          + (adapter.fingerprint |> CapabilityFingerprint.digest |> ContentDigest.toText) ]

                            { adapter = "subagent"
                              fingerprint = CapabilityFingerprint.derive fingerprintMaterial
                              replayPolicy = ReplayPolicy.Repeatable
                              createsResultEvent = true
                              exclusionKey = fun _ _ -> Ok None
                              reconcile =
                                Some(fun context call cancellation ->
                                    cancellation.ThrowIfCancellationRequested()
                                    Task.FromResult(execute host (OperationId.toText context.operationId) call))
                              execute =
                                fun context call cancellation ->
                                    cancellation.ThrowIfCancellationRequested()
                                    Task.FromResult(execute host (OperationId.toText context.operationId) call) }

                        let names = host.allowed |> Map.keys |> Seq.toArray |> JsonSerializer.Serialize

                        Ok(
                            host,
                            { name = "subagent"
                              description =
                                "Start, steer, or cancel one isolated scratch context. It receives explicit material and a selected subset of the configured child tools, then reports through a stable handle."
                              inputSchema =
                                "{\"oneOf\":[{\"type\":\"object\",\"additionalProperties\":false,\"required\":[\"operation\",\"prompt\"],\"properties\":{\"operation\":{\"const\":\"start\"},\"prompt\":{\"type\":\"string\"},\"material\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"tools\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"enum\":"
                                + names
                                + "}}}},{\"type\":\"object\",\"additionalProperties\":false,\"required\":[\"operation\",\"handle\",\"message\"],\"properties\":{\"operation\":{\"const\":\"steer\"},\"handle\":{\"type\":\"string\"},\"message\":{\"type\":\"string\"}}},{\"type\":\"object\",\"additionalProperties\":false,\"required\":[\"operation\",\"handle\"],\"properties\":{\"operation\":{\"const\":\"cancel\"},\"handle\":{\"type\":\"string\"}}}]}"
                              handler = handler }
                        )

    let activate (host: SubagentHost) (model: ModelAdapter) =
        lock host.syncRoot (fun () ->
            if host.model.IsSome then
                Error "the subagent host is already active"
            else
                host.model <- Some model
                Ok())

    let resume (host: SubagentHost) =
        let rec runOpen =
            function
            | [] -> Ok()
            | handle :: tail ->
                startRequestFor host handle
                |> Result.bind (fun request -> startOrResume host handle request |> Result.bind (fun _ -> runOpen tail))

        let rec cleanTerminal =
            function
            | [] -> Ok()
            | (handle, child) :: tail ->
                terminalExists host handle
                |> Result.bind (function
                    | false -> cleanTerminal tail
                    | true ->
                        AgentStore.closeThreadModelWork host.store child (host.clock ())
                        |> Result.mapError (sprintf "%A")
                        |> Result.bind (fun _ ->
                            AgentStore.hasCapabilityWorkInThread host.store child (host.clock ())
                            |> Result.mapError (sprintf "%A"))
                        |> Result.bind (function
                            | false -> cleanTerminal tail
                            | true ->
                                match
                                    startRequestFor host handle,
                                    AgentOperation.thread host.store handle,
                                    ThreadId.tryParse child
                                with
                                | Ok request, Ok parent, Ok childThread ->
                                    schedule
                                        host
                                        { handle = handle
                                          request = request
                                          parent = ThreadContext.id parent
                                          child = childThread }
                                    |> Result.bind (fun _ -> cleanTerminal tail)
                                | Error failure, _, _ -> Error failure
                                | _, Error failure, _ -> Error(sprintf "%A" failure)
                                | _, _, Error failure -> Error(sprintf "%A" failure)))

        AgentStore.unresolvedOperationIdsByAdapter "subagent" host.store
        |> Result.mapError (sprintf "%A")
        |> Result.bind runOpen
        |> Result.bind (fun () ->
            lock host.syncRoot (fun () -> host.children |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.toList)
            |> cleanTerminal)

    let protectedOperationIds (host: SubagentHost) =
        AgentStore.unresolvedOperationIdsByAdapter "subagent" host.store
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun unresolved ->
            let children =
                lock host.syncRoot (fun () ->
                    host.children |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.toList)

            children
            |> List.fold
                (fun result (handle, child) ->
                    result
                    |> Result.bind (fun protectedIds ->
                        AgentStore.threadNeedsTerminalCleanup host.store child
                        |> Result.mapError (sprintf "%A")
                        |> Result.map (fun needed -> if needed then handle :: protectedIds else protectedIds)))
                (Ok unresolved)
            |> Result.map List.distinct)

    let childThreadIds (host: SubagentHost) =
        lock host.syncRoot (fun () -> host.children.Values |> Seq.distinct |> Seq.toList)

    let close (host: SubagentHost) =
        let tasks =
            lock host.syncRoot (fun () ->
                if not host.shutdown.IsCancellationRequested then
                    host.shutdown.Cancel()

                host.pending.Clear()
                host.queued.Clear()

                host.running.Values |> Seq.map snd |> Seq.toArray)

        if tasks.Length > 0 then
            try
                Task.WhenAll(tasks).GetAwaiter().GetResult()
            with
            | :? OperationCanceledException -> ()
            | :? AggregateException -> ()

        host.shutdown.Dispose()
