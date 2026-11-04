namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open ResultWorkflow

module internal DelegateTool =
    let private operations: ToolContracts.Operation list =
        [ { name = "start"
            required = [ "objective" ]
            optional = [ "inputs"; "tools"; "workdir"; "read_scope"; "write_scope"; "goal"; "preset" ] }
          { name = "send"
            required = [ "target"; "message" ]
            optional = [] }
          { name = "followup"
            required = [ "target"; "message" ]
            optional = [ "goal_change" ] }
          { name = "status"
            required = [ "target" ]
            optional = [] }
          { name = "wait"
            required = []
            optional = [ "target"; "timeout_ms" ] }
          { name = "cancel"
            required = [ "target" ]
            optional = [] } ]

    type private BriefInput =
        { text: AgentContent
          references: ContentDigest list }

    type private StartRequest =
        { definition: TaskDefinition
          inputs: BriefInput
          binding: BindingChange
          preset: string option
          goal: bool }

    type private Operation =
        | Start of StartRequest
        | Send of SessionId * AgentContent
        | Followup of SessionId * AgentContent * ChildGoalChange option
        | Status of SessionId
        | Wait of SessionId option * int
        | Cancel of SessionId

    // Only syntax readers throw here. Store operations keep their Result contract.
    let private decode limits input =
        ToolContracts.parseOperation "delegate" operations input
        |> Result.bind (fun root ->
            try
                let require value =
                    Result.defaultWith (JsonValue.InvalidJson >> raise) value

                let text name = JsonValue.stringField root name
                let optional name = JsonValue.optionalString root name

                let strings name =
                    JsonValue.field root name
                    |> Option.map (JsonValue.items >> List.map JsonValue.asString)

                let identity value =
                    SessionId.tryParse value |> Result.mapError _.Message |> require

                let content value = Content.text limits value |> require

                let definition value =
                    { objective =
                        ExactText.tryCreate limits.maxInlineUtf8Bytes value
                        |> Result.mapError _.Message
                        |> require }

                let fields allowed value =
                    for field in (JsonValue.asObject value).EnumerateObject() do
                        if not (List.contains field.Name allowed) then
                            raise (JsonValue.InvalidJson("Unknown field: " + field.Name))

                let briefInput (value: JsonElement option) =
                    match value with
                    | Some value when value.ValueKind = JsonValueKind.Object ->
                        fields [ "text"; "references" ] value

                        { text = JsonValue.optionalString value "text" |> Option.defaultValue "" |> content
                          references =
                            JsonValue.field value "references"
                            |> Option.map JsonValue.items
                            |> Option.defaultValue []
                            |> List.map (
                                JsonValue.asString
                                >> ContentDigest.tryParse
                                >> Result.mapError _.Message
                                >> require
                            ) }
                    | value ->
                        { text = value |> Option.map JsonValue.asString |> Option.defaultValue "" |> content
                          references = [] }

                let goalChange value =
                    fields [ "action"; "expected_revision"; "objective" ] value
                    let action = JsonValue.stringField value "action"
                    let revision = (JsonValue.requiredField value "expected_revision").GetInt64()

                    if revision < 0L then
                        raise (JsonValue.InvalidJson "expected_revision cannot be negative.")

                    if action <> "set" && (JsonValue.field value "objective").IsSome then
                        raise (JsonValue.InvalidJson "Only set accepts an objective.")

                    { expectedRevision = revision
                      action =
                        match action with
                        | "set" -> ChildGoalAction.Set(definition (JsonValue.stringField value "objective"))
                        | "clear" -> ChildGoalAction.Clear
                        | "reactivate" -> ChildGoalAction.Reactivate
                        | _ -> raise (JsonValue.InvalidJson "Unknown Goal change action.") }

                match text "operation" with
                | "start" ->
                    Ok(
                        Start
                            { definition = definition (text "objective")
                              inputs = briefInput (JsonValue.field root "inputs")
                              binding =
                                { BindingChange.empty with
                                    workingDirectory = optional "workdir"
                                    tools = strings "tools" |> Option.map Set.ofList
                                    readScope = strings "read_scope"
                                    writeScope = strings "write_scope" }
                              preset = optional "preset"
                              goal =
                                JsonValue.field root "goal"
                                |> Option.map JsonValue.asBoolean
                                |> Option.defaultValue false }
                    )
                | "send" -> Ok(Send(identity (text "target"), content (text "message")))
                | "followup" ->
                    Ok(
                        Followup(
                            identity (text "target"),
                            content (text "message"),
                            JsonValue.field root "goal_change" |> Option.map goalChange
                        )
                    )
                | "status" -> Ok(Status(identity (text "target")))
                | "wait" ->
                    let timeout =
                        JsonValue.field root "timeout_ms"
                        |> Option.map JsonValue.asInt32
                        |> Option.defaultValue 30000

                    if timeout < 1 || timeout > 60000 then
                        Error "timeout_ms must be between 1 and 60000."
                    else
                        Ok(Wait(optional "target" |> Option.map identity, timeout))
                | "cancel" -> Ok(Cancel(identity (text "target")))
                | _ -> Error "Unknown delegation operation."
            with
            | JsonValue.InvalidJson reason -> Error reason
            | :? InvalidOperationException as error -> Error error.Message
            | :? FormatException as error -> Error error.Message)

    let create limits (store: Store) (presets: Map<string, DelegationPreset>) =
        let declaration =
            ToolContracts.operationDeclaration
                "delegate"
                ("Start or reuse a child Session, send a sourced message, inspect state, wait, or cancel current work. Targets are Session IDs. send does not start idle recipients; followup authorizes a new task. Children share workspace files and the root budget. Assign separate write ownership. Presets: "
                 + (presets |> Map.toList |> List.map fst |> String.concat ", "))
                """{"type":"object","properties":{"operation":{"type":"string","enum":["start","send","followup","status","wait","cancel"]},"objective":{"type":"string"},"inputs":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"},"references":{"type":"array","items":{"type":"string","description":"SHA-256 content digest"}}},"additionalProperties":false}]},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string"},"read_scope":{"type":"array","items":{"type":"string"}},"write_scope":{"type":"array","items":{"type":"string"}},"preset":{"type":"string"},"goal":{"type":"boolean"},"message":{"type":"string"},"target":{"type":"string","description":"Direct child Session ID; send also accepts the parent Session ID."},"timeout_ms":{"type":"integer","minimum":1,"maximum":60000},"goal_change":{"type":"object","properties":{"action":{"type":"string","enum":["set","clear","reactivate"]},"expected_revision":{"type":"integer","minimum":0},"objective":{"type":"string"}},"required":["action","expected_revision"],"additionalProperties":false}},"required":["operation"],"additionalProperties":false}"""
                operations


        let inputs session input =
            result {
                let! references =
                    input.references
                    |> traverse (fun digest ->
                        result {
                            let! allowed = store.CanReadContent(session, digest)
                            do! check allowed "The parent cannot read this content reference."
                            let! reference = store.ContentReference digest

                            return!
                                reference
                                |> ofOption "Content reference is unavailable."
                                |> Result.map ContentPart.Reference
                        })

                return!
                    AgentContent.tryCreate limits (AgentContent.parts input.text @ references)
                    |> Result.mapError _.Message
            }

        let start (context: OperationContext) request =
            result {
                let! existing = store.StartedChild context.callId

                match existing with
                | Some child -> return child
                | None ->
                    let! parent = store.Session context.session
                    let! parent = parent |> ofOption "Parent Session is unavailable."

                    let! preset =
                        request.preset
                        |> traverseOption (fun name -> presets.TryFind name |> ofOption ("Unknown preset: " + name))

                    let defaults select fallback =
                        preset |> Option.bind select |> Option.defaultValue fallback

                    let binding =
                        { parent.binding with
                            model = defaults _.model parent.binding.model
                            reasoningEffort =
                                preset
                                |> Option.bind _.reasoningEffort
                                |> Option.orElse parent.binding.reasoningEffort
                            workingDirectory = defaults _.workingDirectory parent.binding.workingDirectory
                            tools = defaults _.tools (Set.toList parent.binding.tools) |> Set.ofList
                            readScope = defaults _.readScope parent.binding.readScope
                            writeScope = defaults _.writeScope parent.binding.writeScope }

                    let! content = inputs parent.id request.inputs

                    return!
                        store.StartChild(
                            limits,
                            context.callId,
                            { definition = request.definition
                              inputs = content
                              binding = BindingChange.apply binding request.binding
                              goal = request.goal }
                        )
            }

        let execute (context: OperationContext) operation cancellation =
            task {
                match operation with
                | Start request ->
                    return
                        start context request
                        |> Result.map (fun child ->
                            JsonSerializer.Serialize
                                {| status = "pending"
                                   source_invocation = CallId.toText context.callId
                                   child = SessionId.toText child |})
                | Send(target, message)
                | Followup(target, message, _) ->
                    let followup, change =
                        match operation with
                        | Followup(_, _, change) -> true, change
                        | _ -> false, None

                    return
                        store.SendDelegateMessage(limits, context.callId, target, message, followup, change)
                        |> Result.map (fun receipt ->
                            JsonSerializer.Serialize
                                {| status = "accepted"
                                   target = SessionId.toText receipt.session
                                   message = EntryId.toText receipt.entry |})
                | Status target ->
                    return
                        store.DelegateStatus(context.callId, target)
                        |> Result.map JsonSerializer.Serialize
                | Wait(target, timeout) ->
                    let! result = store.WaitDelegate(context.callId, target, timeout, cancellation)

                    return
                        result
                        |> Result.map (fun status -> JsonSerializer.Serialize {| status = status |})
                | Cancel target ->
                    return
                        store.ApplyControl(
                            limits,
                            target,
                            CallId.toText context.callId,
                            InputSource.Session context.session,
                            SessionControl.Cancel,
                            Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                            sourceCall = context.callId
                        )
                        |> Result.map (fun _ ->
                            JsonSerializer.Serialize
                                {| status = "cancelled"
                                   target = SessionId.toText target |})
            }

        { declaration = declaration
          isAvailable = fun _ -> true
          resources =
            fun _ call ->
                decode limits call.arguments
                |> Result.map (function
                    | Wait _ -> CallResources.subscription
                    | _ -> CallResources.execution None)
                |> Result.mapError (ToolContracts.diagnosticText "delegate" "invalid_arguments")
          execute =
            fun context call cancellation ->
                task {
                    do! System.Threading.Tasks.Task.Yield()
                    cancellation.ThrowIfCancellationRequested()

                    let! result =
                        match decode limits call.arguments with
                        | Ok operation -> execute context operation cancellation
                        | Error reason -> System.Threading.Tasks.Task.FromResult(Error reason)

                    return
                        match result with
                        | Ok result -> CallOutcome.Returned(ToolOutput.Content(Some(Content.resultText result)))
                        | Error reason -> CallOutcome.Refused(ToolContracts.refusal limits "delegate" "refused" reason)
                } }
