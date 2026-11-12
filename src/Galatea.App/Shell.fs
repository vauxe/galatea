namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

[<RequireQualifiedAccess; StructuredFormatDisplay("{Message}")>]
type ShellFailure =
    | UnavailableCommandProgram
    | InvalidContentLimits
    | InvalidObservationLimit

    member this.Message =
        match this with
        | ShellFailure.UnavailableCommandProgram -> "The shell command launcher /usr/bin/setsid is unavailable."
        | ShellFailure.InvalidContentLimits -> "The shell content limits are invalid."
        | ShellFailure.InvalidObservationLimit -> "The shell observation limit is invalid."

module Shell =

    let private operations: ToolContracts.Operation list =
        [ { name = "run"
            required = [ "command" ]
            optional = [ "cwd"; "wait_ms"; "target"; "reason"; "permissions" ] }
          { name = "interact"
            required = [ "session" ]
            optional = [ "input"; "eof"; "wait_ms"; "reason" ] }
          { name = "terminate"
            required = [ "session" ]
            optional = [ "wait_ms" ] } ]

    type private Request =
        | RunHost of HostExecutionRequest * waitMilliseconds: int
        | Run of command: string * workingDirectory: string option * waitMilliseconds: int
        | Interact of session: string * input: byte[] option * eof: bool * waitMilliseconds: int
        | Terminate of session: string * waitMilliseconds: int

    let private diagnostic (limits: ContentLimits) (status: string) (reason: string) =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        root["transport"] <- JsonValue.Create "pipe"
        root["tool"] <- JsonValue.Create "shell"

        root["next_action"] <-
            JsonValue.Create(
                if status = "indeterminate" then
                    "Inspect the known session handle and external state before repeating an action; effects may already have occurred."
                else
                    "Review the reason and current session state before choosing another action."
            )

        root["reason"] <- JsonValue.Create(UnicodeText.prefixUtf8Bytes 384L reason)

        root.ToJsonString()
        |> Content.text limits
        |> Result.defaultWith (fun _ ->
            Content.text limits "{\"status\":\"unavailable\"}"
            |> Result.defaultWith (fun failure -> invalidOp ("invalid shell diagnostic: " + failure)))
        |> Problem.create

    let private required (name: string) (root: JsonElement) =
        match root.TryGetProperty name with
        | true, value -> Ok value
        | false, _ -> Error(sprintf "field '%s' is required" name)

    let private stringValue name (value: JsonElement) =
        JsonValue.toResult (sprintf "field '%s' must be a string" name) value

    let private nonBlank name value =
        stringValue name value
        |> Result.bind (fun text ->
            if String.IsNullOrWhiteSpace text then
                Error(sprintf "field '%s' must not be blank" name)
            else
                Ok text)

    let private boolean name (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.True -> Ok true
        | JsonValueKind.False -> Ok false
        | _ -> Error(sprintf "field '%s' must be a boolean" name)

    let private integer32 name (value: JsonElement) =
        let mutable parsed = 0

        if
            value.ValueKind = JsonValueKind.Number
            && value.TryGetInt32(&parsed)
            && parsed >= 0
            && parsed <= 60000
        then
            Ok parsed
        else
            Error(sprintf "field '%s' must be an integer from 0 through 60000" name)

    let private optional (name: string) parse (root: JsonElement) =
        match root.TryGetProperty name with
        | false, _ -> Ok None
        | true, value -> parse name value |> Result.map Some

    let private parseRun (root: JsonElement) =
        match
            required "command" root |> Result.bind (nonBlank "command"),
            optional "cwd" stringValue root,
            optional "wait_ms" integer32 root
        with
        | Ok command, Ok directory, Ok wait -> Ok(Run(command, directory, Option.defaultValue 0 wait))
        | Error failure, _, _
        | _, Error failure, _
        | _, _, Error failure -> Error failure

    let private parseInteract (root: JsonElement) =
        match
            required "session" root |> Result.bind (nonBlank "session"),
            optional "input" stringValue root,
            optional "eof" boolean root,
            optional "wait_ms" integer32 root
        with
        | Ok session, Ok input, Ok eof, Ok wait when ShellHandle.valid session ->
            try
                Ok(
                    Interact(
                        session,
                        input |> Option.map Utf8.encode,
                        Option.defaultValue false eof,
                        Option.defaultValue 0 wait
                    )
                )
            with :? EncoderFallbackException ->
                Error "field 'input' must be valid UTF-8"
        | Ok _, Ok _, Ok _, Ok _ -> Error "field 'session' is not a shell session identity"
        | Error failure, _, _, _
        | _, Error failure, _, _
        | _, _, Error failure, _
        | _, _, _, Error failure -> Error failure

    let private parseTerminate (root: JsonElement) =
        match required "session" root |> Result.bind (nonBlank "session"), optional "wait_ms" integer32 root with
        | Ok session, Ok wait when ShellHandle.valid session -> Ok(Terminate(session, Option.defaultValue 0 wait))
        | Ok _, Ok _ -> Error "field 'session' is not a shell session identity"
        | Error failure, _
        | _, Error failure -> Error failure

    let private parse input =
        ToolContracts.parseOperation "shell" operations input
        |> Result.bind (fun root ->
            match required "operation" root |> Result.bind (nonBlank "operation") with
            | Ok "run" ->
                match optional "target" stringValue root with
                | Ok(Some "host") ->
                    match HostExecutionRequest.decodeForExecution input, optional "wait_ms" integer32 root with
                    | Ok request, Ok wait -> Ok(RunHost(request, defaultArg wait 0))
                    | Error error, _
                    | _, Error error -> Error error
                | Ok None
                | Ok(Some "sandbox") ->
                    if
                        (root.TryGetProperty("reason") |> fst)
                        || (root.TryGetProperty("permissions") |> fst)
                    then
                        Error "reason and permissions require target host."
                    else
                        parseRun root
                | Ok _ -> Error "target must be sandbox or host."
                | Error error -> Error error
            | Ok "interact" -> parseInteract root
            | Ok "terminate" -> parseTerminate root
            | Ok _ -> Error "Unsupported shell operation"
            | Error failure -> Error failure)

    let private commandState =
        function
        | ShellCommandState.Running -> "running"
        | ShellCommandState.Exited _ -> "exited"
        | ShellCommandState.Terminated _ -> "terminated"
        | ShellCommandState.Lost _ -> "lost"

    let private metadata
        target
        (approval: ToolApproval option)
        (scope: HostExecutionAction option)
        (snapshot: ShellSnapshot)
        (delivery: string)
        =
        let root = JsonObject()
        let state = snapshot.commandState
        root["status"] <- JsonValue.Create "ok"
        root["transport"] <- JsonValue.Create "pipe"
        root["session"] <- JsonValue.Create(snapshot.session)
        root["execution_target"] <- JsonValue.Create(target: string)

        approval
        |> Option.iter (fun review ->
            root["approval"] <-
                JsonSerializer.SerializeToNode
                    {| reviewer = review.reviewer
                       status = review.status
                       rationale = review.rationale |})

        scope
        |> Option.iter (fun action ->
            root["execution_scope"] <-
                JsonSerializer.SerializeToNode
                    {| workspace = action.workspace
                       permissions = action.request.permissions |})

        root["command_state"] <- JsonValue.Create(commandState state)

        match state with
        | ShellCommandState.Exited code
        | ShellCommandState.Terminated(Some code) -> root["exit_code"] <- JsonValue.Create code
        | ShellCommandState.Lost reason ->
            root["state_reason"] <- JsonValue.Create(UnicodeText.prefixUtf8Bytes 384L reason)
        | ShellCommandState.Running
        | ShellCommandState.Terminated None -> ()

        match snapshot.captureState with
        | ShellCaptureState.Complete -> root["capture_state"] <- JsonValue.Create "complete"
        | ShellCaptureState.Incomplete(offset, reason) ->
            root["capture_state"] <- JsonValue.Create "incomplete"
            root["first_missing_byte"] <- JsonValue.Create offset
            root["capture_reason"] <- JsonValue.Create(UnicodeText.prefixUtf8Bytes 384L reason)

        root["input_closed"] <- JsonValue.Create(snapshot.inputClosed)
        root["output_start"] <- JsonValue.Create(snapshot.outputStart)
        root["output_end"] <- JsonValue.Create(snapshot.outputEnd)
        root["more_output"] <- JsonValue.Create(snapshot.moreOutput)
        root["ownership_complete"] <- JsonValue.Create(snapshot.ownershipComplete)

        if snapshot.moreOutput || state = ShellCommandState.Running then
            root["next_read"] <-
                JsonSerializer.SerializeToNode(
                    {| operation = "interact"
                       session = snapshot.session
                       wait_ms = 0 |}
                )

        root["output_delivery"] <- JsonValue.Create delivery
        root.ToJsonString()

    let private resultContent target approval scope (limits: ContentLimits) (store: Store) (snapshot: ShellSnapshot) =
        let output = snapshot.output

        if output.Length = 0 then
            metadata target approval scope snapshot "none" |> Content.text limits
        else
            let inlineResult =
                try
                    match
                        ExactText.tryCreate
                            limits.maxInlineUtf8Bytes
                            (metadata target approval scope snapshot "inline_text"),
                        ExactText.tryCreate limits.maxInlineUtf8Bytes (Utf8.decode output)
                    with
                    | Ok header, Ok body ->
                        AgentContent.tryCreate limits [ ContentPart.Text header; ContentPart.Text body ]
                        |> Result.mapError _.Message
                        |> Some
                    | _ -> None
                with :? DecoderFallbackException ->
                    None

            match inlineResult with
            | Some(Ok content) -> Ok content
            | _ ->
                let reference = store.CaptureContent(limits, "application/octet-stream", output)

                ExactText.tryCreate limits.maxInlineUtf8Bytes (metadata target approval scope snapshot "content_ref")
                |> Result.mapError _.Message
                |> Result.bind (fun header ->
                    AgentContent.tryCreate limits [ ContentPart.Text header; ContentPart.Reference reference ]
                    |> Result.mapError _.Message)

    let private handler
        (contentLimits: ContentLimits)
        (environment: ExecutionEnvironment option)
        (store: Store)
        (backend: ShellCommands option)
        (hostBackend: ShellCommands option)
        (reviewer: ToolApprovalReviewer option)
        (approvalChanged: CallId -> unit)
        =
        let authorization = ToolAuthorizationCoordinator(store, reviewer, approvalChanged)

        let refuse reason =
            CallOutcome.Refused(diagnostic contentLimits "refused" reason)

        let complete target action result =
            match result with
            | Error(CommandFailure.Refused failure) -> refuse failure
            | Error(CommandFailure.Indeterminate failure) ->
                CallOutcome.Indeterminate(diagnostic contentLimits "indeterminate" failure)
            | Ok snapshot ->
                let approval = store.ToolApproval action |> Result.defaultWith invalidOp

                match
                    resultContent
                        target
                        approval
                        (approval
                         |> Option.map (fun _ -> store.HostAction action |> Result.defaultWith invalidOp))
                        contentLimits
                        store
                        snapshot
                with
                | Ok content -> CallOutcome.Returned(Some content)
                | Error failure -> CallOutcome.Indeterminate(diagnostic contentLimits "indeterminate" failure)

        let findBackend session =
            [ backend |> Option.map (fun value -> "sandbox", value)
              hostBackend |> Option.map (fun value -> "host", value) ]
            |> List.choose id
            |> List.tryPick (fun (target, value) ->
                value.LaunchCall session |> Option.map (fun call -> target, value, call))

        let approve (context: OperationContext) action launch cancellation =
            task {
                let! result =
                    authorization.Authorize(
                        context,
                        (fun instance mode ->
                            store.RegisterHostExecution(context.session, action, instance, mode, ?launch = launch)
                            |> Result.map (fun () -> true)),
                        cancellation
                    )

                return
                    result
                    |> Result.bind (function
                        | AuthorizationAction.Host action -> Ok action
                        | _ -> Error "Expected host action authorization.")
            }

        let invoke (context: OperationContext) action input (cancellation: CancellationToken) =
            task {
                match input with
                | RunHost(_, wait) ->
                    match hostBackend with
                    | None -> return refuse "Host execution is disabled by backend configuration."
                    | Some worker ->
                        let! authorization = approve context action None cancellation

                        match authorization with
                        | Error reason -> return refuse reason
                        | Ok approved ->
                            let request = approved.request

                            let! result =
                                worker.Start(
                                    context.session,
                                    action,
                                    request.workingDirectory,
                                    request.command,
                                    wait,
                                    cancellation
                                )

                            return complete "host" action result
                | Run(command, requested, wait) ->
                    match backend with
                    | None ->
                        return
                            refuse
                                "Docker Sandbox is unavailable. Host execution requires run with target host and approval."
                    | Some worker ->
                        match ExecutionEnvironment.workingDirectory context.binding.workingDirectory requested with
                        | Error reason -> return refuse reason
                        | Ok directory ->
                            let! result = worker.Start(context.session, action, directory, command, wait, cancellation)
                            return complete "sandbox" action result
                | Interact(session, _, _, _)
                | Terminate(session, _) ->
                    match findBackend session with
                    | None -> return refuse "Shell session is unavailable; commands end when the backend exits."
                    | Some(target, worker, launch) ->
                        match store.Call launch with
                        | Ok call when call.session = context.session ->
                            match input with
                            | Interact(_, bytes, eof, wait) when target = "host" && (bytes.IsSome || eof) ->
                                let! authorization = approve context action (Some launch) cancellation

                                match authorization with
                                | Error reason -> return refuse reason
                                | Ok approved ->
                                    match approved.input with
                                    | Some input when input.session = session ->
                                        let! result =
                                            worker.Interact(
                                                session,
                                                Some(Utf8.encode input.text),
                                                input.eof,
                                                wait,
                                                cancellation
                                            )

                                        return complete target action result
                                    | _ -> return refuse "The approved input does not match this process."
                            | _ ->
                                let! result =
                                    match input with
                                    | Interact(_, bytes, eof, wait) ->
                                        worker.Interact(session, bytes, eof, wait, cancellation)
                                    | Terminate(_, wait) -> worker.Terminate(session, wait, cancellation)
                                    | _ -> invalidOp "Expected a shell session operation."

                                return complete target action result
                        | _ -> return refuse "The shell session belongs to another Session."
            }

        let availableOperations =
            operations
            |> List.map (fun operation ->
                if hostBackend.IsSome then
                    operation
                else
                    { operation with
                        optional =
                            operation.optional
                            |> List.filter (fun field ->
                                field <> "target" && field <> "reason" && field <> "permissions") })

        let schema =
            JsonNode.Parse
                """{"type":"object","properties":{"operation":{"type":"string"},"command":{"type":"string"},"cwd":{"type":"string"},"wait_ms":{"type":"integer","minimum":0,"maximum":60000},"session":{"type":"string"},"input":{"type":"string"},"eof":{"type":"boolean"}},"required":["operation"],"additionalProperties":false}"""
            |> nonNull

        let properties = schema["properties"] |> nonNull
        let operationSchema = properties["operation"] |> nonNull
        operationSchema["enum"] <- JsonSerializer.SerializeToNode(availableOperations |> List.map _.name)

        if hostBackend.IsSome then
            properties["target"] <-
                JsonNode.Parse
                    """{"type":"string","enum":["sandbox","host"],"description":"run defaults to sandbox. host reviews and executes the exact command in one call."}"""

            properties["reason"] <-
                JsonNode.Parse """{"type":"string","description":"Why this host command or stdin action is needed."}"""

            properties["permissions"] <-
                JsonNode.Parse
                    """{"type":"object","properties":{"unrestricted":{"type":"boolean","enum":[true]}},"required":["unrestricted"],"additionalProperties":false,"description":"Required for target host: explicitly request backend account permissions and inherited environment. Resource-limited commands use the configured Docker Sandbox."}"""

        let declaration =
            ToolContracts.operationDeclaration
                "shell"
                ("Run, interact with, or terminate command sessions. run uses "
                 + (environment
                    |> Option.map ExecutionEnvironment.description
                    |> Option.defaultValue "an unavailable Docker Sandbox")
                 + ". Commands use pipes. Commands end when the backend exits; a later backend cannot resume them. Empty interact polls output. Never replay an unknown outcome."
                 + (if hostBackend.IsSome then
                        " For backend host access, run with target host requires command, absolute cwd, reason, and permissions:{unrestricted:true}. The backend reviews and executes that exact command in this call with its account permissions and inherited environment, outside Docker. Model review is the default; user review waits for an explicit answer. Refusal or review failure never runs the command. Cancel, Close, or backend restart invalidates pending authorization. Model review rechecks guidance before execution. Docker grants are fixed by backend configuration, not command arguments. Host stdin and EOF require reason and a separate review. Polling and termination need no additional approval."
                    else
                        ""))
                (schema.ToJsonString())
                availableOperations

        { declaration = declaration
          resources =
            fun callId call ->
                parse call.arguments
                |> Result.mapError (ToolContracts.diagnosticText "shell" "invalid_arguments")
                |> Result.map (function
                    | Run _
                    | RunHost _ -> CallResources.execution (Some("shell:" + ShellHandle.derive callId))
                    | Interact(session, _, _, _)
                    | Terminate(session, _) -> CallResources.execution (Some("shell:" + session)))
          execute =
            fun context call cancellation ->
                task {
                    cancellation.ThrowIfCancellationRequested()

                    match parse call.arguments with
                    | Error reason ->
                        return
                            CallOutcome.Refused(ToolContracts.refusal contentLimits "shell" "invalid_arguments" reason)
                    | Ok input -> return! invoke context context.callId input cancellation
                } }

    type Mount =
        { adapter: ToolAdapter
          approvalChanged: IEvent<CallId>
          closeOwner: SessionId -> CancellationToken -> Task<Result<unit, string>>
          close: unit -> unit }

        interface IDisposable with
            member this.Dispose() = this.close ()

    let createWithHost
        (limits: ShellLimits)
        (contentLimits: ContentLimits)
        (environment: ExecutionEnvironment option)
        (hostEnabled: bool)
        (reviewer: ToolApprovalReviewer option)
        (store: Store)
        =
        let linux = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()

        if linux && not (File.Exists "/usr/bin/setsid") then
            Error ShellFailure.UnavailableCommandProgram
        elif contentLimits.maxParts < 2 || contentLimits.maxInlineUtf8Bytes < 1024L then
            Error ShellFailure.InvalidContentLimits
        elif int64 limits.observationBytes > contentLimits.maxReferencedBytes then
            Error ShellFailure.InvalidObservationLimit
        else
            let make environment =
                ShellCommands(
                    (fun workingDirectory command -> ExecutionEnvironment.plan workingDirectory command environment),
                    limits,
                    store.CallOwnerStopped
                )

            let backend = environment |> Option.map make

            let hostBackend =
                if hostEnabled then
                    Some(make (ExecutionEnvironment.createHost "/bin/sh" [ "-c" ]))
                else
                    None

            let targets = [ backend; hostBackend ] |> List.choose id
            // The Store raises Changed inside its lock, so the handler only signals.
            let changes =
                store.Changed.Subscribe(fun () -> targets |> List.iter (fun target -> target.Signal()))

            let approvalChanged = Event<CallId>()

            Ok
                { adapter = handler contentLimits environment store backend hostBackend reviewer approvalChanged.Trigger
                  approvalChanged = approvalChanged.Publish
                  closeOwner =
                    fun session cancellation ->
                        task {
                            let! results =
                                targets
                                |> List.map (fun target -> target.CloseOwner(session, cancellation))
                                |> Task.WhenAll

                            let failures =
                                results
                                |> Array.choose (function
                                    | Error reason -> Some reason
                                    | Ok() -> None)

                            return
                                if Array.isEmpty failures then
                                    Ok()
                                else
                                    Error(String.concat "\n" failures)
                        }
                  close =
                    fun () ->
                        changes.Dispose()

                        let failures =
                            targets
                            |> List.mapi (fun index worker -> "shell backend " + string index, worker.Close)
                            |> ResourceCleanup.close ResourceCleanup.timeout
                            |> fun work -> work.GetAwaiter().GetResult()

                        if not failures.IsEmpty then
                            invalidOp (String.concat "\n" failures) }

    let create limits contentLimits environment store =
        createWithHost limits contentLimits (Some environment) false None store
