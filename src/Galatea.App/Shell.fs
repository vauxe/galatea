namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Json
open Galatea.Runtime
open ResultWorkflow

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

/// Shapes of the `shell` arguments. Field names are the JSON member names.
module ShellArguments =
    type Run =
        { operation: string
          command: string
          cwd: string option
          wait_ms: int option
          target: string option
          reason: string option
          permissions: HostAccessArguments option }

    type Interact =
        { operation: string
          session: string
          input: string option
          eof: bool option
          wait_ms: int option
          reason: string option }

    type Terminate =
        { operation: string
          session: string
          wait_ms: int option }

module Shell =

    let internal operations: ToolContracts.Operation list =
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

    let private waitMilliseconds (value: int option) =
        match value with
        | None -> Ok 0
        | Some wait when wait >= 0 && wait <= 60000 -> Ok wait
        | Some _ -> Error "$.wait_ms must be an integer from 0 through 60000."

    let private session (value: string) =
        if String.IsNullOrWhiteSpace value then
            Error "$.session must not be blank."
        elif not (ShellHandle.valid value) then
            Error "$.session is not a shell session identity."
        else
            Ok value

    let private encodeInput (value: string option) =
        try
            Ok(value |> Option.map Utf8.encode)
        with :? EncoderFallbackException ->
            Error "$.input must be valid UTF-8."

    let private decodeRun (input: ExactText) (root: JsonElement) =
        StrictJson.decodeElement<ShellArguments.Run> root
        |> Result.bind (fun dto ->
            result {
                let! wait = waitMilliseconds dto.wait_ms

                match dto.target with
                | Some "host" ->
                    let! request = HostExecutionRequest.decode input
                    return RunHost(request, wait)
                | None
                | Some "sandbox" ->
                    do!
                        check
                            (dto.reason.IsNone && dto.permissions.IsNone)
                            "$.reason and $.permissions require $.target host."

                    do! check (not (String.IsNullOrWhiteSpace dto.command)) "$.command must not be blank."
                    return Run(dto.command, dto.cwd, wait)
                | Some _ -> return! Error "$.target must be sandbox or host."
            })

    let private decodeInteract (root: JsonElement) =
        StrictJson.decodeElement<ShellArguments.Interact> root
        |> Result.bind (fun dto ->
            result {
                let! handle = session dto.session
                let! wait = waitMilliseconds dto.wait_ms
                let! bytes = encodeInput dto.input
                return Interact(handle, bytes, Option.defaultValue false dto.eof, wait)
            })

    let private decodeTerminate (root: JsonElement) =
        StrictJson.decodeElement<ShellArguments.Terminate> root
        |> Result.bind (fun dto ->
            result {
                let! handle = session dto.session
                let! wait = waitMilliseconds dto.wait_ms
                return Terminate(handle, wait)
            })

    let private parse (input: ExactText) =
        StrictJson.decodeTagged
            "operation"
            [ "run", decodeRun input
              "interact", decodeInteract
              "terminate", decodeTerminate ]
            (ExactText.value input)

    /// Longest backtick run in the text plus one, at least `minimum`.
    let private delimiter minimum (value: string) =
        let mutable longest = 0
        let mutable run = 0

        for character in value do
            if character = '`' then
                run <- run + 1
                longest <- max longest run
            else
                run <- 0

        String.replicate (max minimum (longest + 1)) "`"

    let private fence (value: string) =
        let mark = delimiter 3 value
        mark + "text\n" + value + (if value.EndsWith '\n' then "" else "\n") + mark

    let private labelled (label: string) (value: string) =
        if value.Contains '\n' || value.Contains '\r' then
            label + ":\n" + fence value
        else
            let mark = delimiter 1 value

            let padding =
                if value.StartsWith '`' || value.EndsWith '`' then
                    " "
                else
                    ""

            label + ": " + mark + padding + value + padding + mark

    let private summary (request: ToolRequest) input (returned: string option) =
        let generic = CallSummary.generic request returned

        let outcome () =
            ToolContracts.returnedObject returned
            |> Option.bind (fun value ->
                match ToolContracts.integerMember "exit_code" value with
                | Some code -> Some(sprintf "exit %d" code)
                | None -> ToolContracts.stringMember "command_state" value)

        match input with
        | RunHost(host, _) ->
            let detail =
                [ "Backend host · unrestricted account access · outside Docker."
                  labelled "Directory" host.workingDirectory
                  labelled "Request reason" host.reason
                  "Command:\n" + fence host.command ]
                |> String.concat "\n"

            { generic with
                action = "Run on host"
                subject = Some host.command
                outcome = outcome ()
                detail = Some detail }
        | Run(command, _, _) ->
            { generic with
                action = "Run"
                subject = Some command
                outcome = outcome () }
        | Interact(session, _, _, _) ->
            let detail =
                match HostExecutionRequest.decodeInput request.arguments with
                | Ok(input, reason) ->
                    [ yield "Backend host · separately reviewed input · existing process scope."
                      yield labelled "Process" input.session
                      yield labelled "Request reason" reason

                      if input.text <> "" then
                          yield labelled "Input" input.text

                      if input.eof then
                          yield "Close stdin after input." ]
                    |> String.concat "\n"
                    |> Some
                | Error _ -> None

            { generic with
                action = "Interact"
                subject = Some session
                outcome = outcome ()
                detail = detail }
        | Terminate(session, _) ->
            { generic with
                action = "Terminate"
                subject = Some session
                outcome = outcome () }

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
                    {| reviewer = ApprovalMode.key review.reviewer
                       status = ApprovalStatus.key review.status
                       rationale = review.rationale |})

        scope
        |> Option.iter (fun action ->
            root["execution_scope"] <-
                JsonSerializer.SerializeToNode
                    {| workspace = action.workspace
                       permissions = HostAccess.granted |})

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

    let private shellDeclaration (environment: ExecutionEnvironment option) hostEnabled =
        let availableOperations =
            operations
            |> List.map (fun operation ->
                if hostEnabled then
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

        if hostEnabled then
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
                 + (if hostEnabled then
                        " For backend host access, run with target host requires command, absolute cwd, reason, and permissions:{unrestricted:true}. The backend reviews and executes that exact command in this call with its account permissions and inherited environment, outside Docker. Model review is the default; user review waits for an explicit answer. Refusal or review failure never runs the command. Cancel, Close, or backend restart invalidates pending authorization. Model review rechecks guidance before execution. Docker grants are fixed by backend configuration, not command arguments. Host stdin and EOF require reason and a separate review. Polling and termination need no additional approval."
                    else
                        ""))
                (schema.ToJsonString())
                availableOperations

        declaration

    let private refuse contentLimits reason =
        CallOutcome.Refused(diagnostic contentLimits "refused" reason)

    let private complete contentLimits (store: Store) target action result =
        match result with
        | Error(CommandFailure.Refused failure) -> refuse contentLimits failure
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

        let refuse = refuse contentLimits

        let complete = complete contentLimits store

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

        let declaration = shellDeclaration environment hostBackend.IsSome

        { declaration = declaration
          prepare =
            fun callId call ->
                parse call.arguments
                |> Result.mapError (ToolContracts.diagnosticText "shell" "invalid_arguments")
                |> Result.map (fun input ->
                    { summary = summary call input
                      resources =
                        match input with
                        | Run _
                        | RunHost _ -> CallResources.execution (Some("shell:" + ShellHandle.derive callId))
                        | Interact(session, _, _, _)
                        | Terminate(session, _) -> CallResources.execution (Some("shell:" + session))
                      run =
                        fun context cancellation ->
                            task {
                                cancellation.ThrowIfCancellationRequested()
                                return! invoke context context.callId input cancellation
                            } }) }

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
                            |> List.mapi (fun index worker -> "shell backend " + string<int> index, worker.Close)
                            |> ResourceCleanup.close ResourceCleanup.timeout
                            |> fun work -> work.GetAwaiter().GetResult()

                        if not failures.IsEmpty then
                            invalidOp (String.concat "\n" failures) }

    let create limits contentLimits environment store =
        createWithHost limits contentLimits (Some environment) false None store
