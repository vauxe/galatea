namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime
open ResultWorkflow

/// Shapes of the `delegate` arguments. Field names are the JSON member names.
module DelegateArguments =
    type Brief =
        { text: string option
          references: string list option }

    type Start =
        { operation: string
          objective: string
          inputs: JsonElement option
          tools: string list option
          workdir: string option
          goal: bool option
          preset: string option }

    type Message =
        { operation: string
          target: string
          message: string }

    type GoalChange =
        { action: string
          expected_revision: int64
          objective: string option }

    type Followup =
        { operation: string
          target: string
          message: string
          goal_change: GoalChange option }

    type Target = { operation: string; target: string }

    type Wait =
        { operation: string
          target: string option
          timeout_ms: int option }

module internal DelegateTool =
    let internal operations: ToolContracts.Operation list =
        [ { name = "start"
            required = [ "objective" ]
            optional = [ "inputs"; "tools"; "workdir"; "goal"; "preset" ] }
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
        { definition: ExactText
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

    let private identity path value =
        SessionId.tryParse value
        |> Result.mapError (fun error -> path + " " + error.Message)

    let private content limits path value =
        Content.text limits value |> Result.mapError (fun error -> path + " " + error)

    let private definition limits path value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.mapError (fun error -> path + " " + error.Message)

    let private briefInput limits (value: JsonElement option) =
        match value with
        | None ->
            content limits "$.inputs" ""
            |> Result.map (fun text -> { text = text; references = [] })
        | Some value when value.ValueKind = JsonValueKind.String ->
            content limits "$.inputs" (value.GetString() |> nonNull)
            |> Result.map (fun text -> { text = text; references = [] })
        | Some value ->
            StrictJson.decodeMember<DelegateArguments.Brief> "$.inputs" value
            |> Result.bind (fun brief ->
                result {
                    let! text = content limits "$.inputs.text" (Option.defaultValue "" brief.text)

                    let! references =
                        brief.references
                        |> Option.defaultValue []
                        |> List.mapi (fun index digest ->
                            ContentDigest.tryParse digest
                            |> Result.mapError (fun error -> sprintf "$.inputs.references[%d] %s" index error.Message))
                        |> traverse id

                    return { text = text; references = references }
                })

    let private goalChange limits (change: DelegateArguments.GoalChange) =
        result {
            do! check (change.expected_revision >= 0L) "$.goal_change.expected_revision cannot be negative."

            do!
                check
                    (change.action = "set" || change.objective.IsNone)
                    "$.goal_change.objective is accepted only by set."

            let! action =
                match change.action, change.objective with
                | "set", Some objective ->
                    definition limits "$.goal_change.objective" objective
                    |> Result.map ChildGoalAction.Set
                | "set", None -> Error "$.goal_change.objective is required."
                | "clear", _ -> Ok ChildGoalAction.Clear
                | "reactivate", _ -> Ok ChildGoalAction.Reactivate
                | _ -> Error "$.goal_change.action must be one of: set, clear, reactivate."

            return
                { expectedRevision = change.expected_revision
                  action = action }
        }

    let private decodeStart limits (root: JsonElement) =
        StrictJson.decodeElement<DelegateArguments.Start> root
        |> Result.bind (fun dto ->
            result {
                let! objective = definition limits "$.objective" dto.objective
                let! inputs = briefInput limits dto.inputs

                return
                    Start
                        { definition = objective
                          inputs = inputs
                          binding =
                            { BindingChange.empty with
                                workingDirectory = dto.workdir
                                tools = dto.tools |> Option.map Set.ofList }
                          preset = dto.preset
                          goal = Option.defaultValue false dto.goal }
            })

    let private decodeSend limits (root: JsonElement) =
        StrictJson.decodeElement<DelegateArguments.Message> root
        |> Result.bind (fun dto ->
            result {
                let! target = identity "$.target" dto.target
                let! message = content limits "$.message" dto.message
                return Send(target, message)
            })

    let private decodeFollowup limits (root: JsonElement) =
        StrictJson.decodeElement<DelegateArguments.Followup> root
        |> Result.bind (fun dto ->
            result {
                let! target = identity "$.target" dto.target
                let! message = content limits "$.message" dto.message
                let! change = dto.goal_change |> traverseOption (goalChange limits)
                return Followup(target, message, change)
            })

    let private decodeTarget build (root: JsonElement) =
        StrictJson.decodeElement<DelegateArguments.Target> root
        |> Result.bind (fun dto -> identity "$.target" dto.target |> Result.map build)

    let private decodeWait (root: JsonElement) =
        StrictJson.decodeElement<DelegateArguments.Wait> root
        |> Result.bind (fun dto ->
            result {
                let timeout = Option.defaultValue 30000 dto.timeout_ms
                do! check (timeout >= 1 && timeout <= 60000) "$.timeout_ms must be between 1 and 60000."
                let! target = dto.target |> traverseOption (identity "$.target")
                return Wait(target, timeout)
            })

    let private decode limits (input: ExactText) =
        StrictJson.decodeTagged
            "operation"
            [ "start", decodeStart limits
              "send", decodeSend limits
              "followup", decodeFollowup limits
              "status", decodeTarget Status
              "wait", decodeWait
              "cancel", decodeTarget Cancel ]
            (ExactText.value input)

    let summarize limits (request: ToolRequest) (returned: string option) =
        let generic = CallSummary.generic request returned

        let subject operation (target: SessionId option) =
            match target with
            | Some target -> operation + " " + SessionId.toText target
            | None -> operation

        match decode limits request.arguments with
        | Ok operation ->
            let text =
                match operation with
                | Start start -> "start " + ExactText.value start.definition
                | Send(target, _) -> subject "send" (Some target)
                | Followup(target, _, _) -> subject "followup" (Some target)
                | Status target -> subject "status" (Some target)
                | Wait(target, _) -> subject "wait" target
                | Cancel target -> subject "cancel" (Some target)

            { generic with
                action = "Delegate"
                subject = Some text }
        | Error _ -> generic

    let create limits (store: Store) (presets: Map<string, DelegationPreset>) =
        let declaration =
            ToolContracts.operationDeclaration
                "delegate"
                ("Start or reuse a child Session, send a sourced message, inspect state, wait, or cancel current work. Targets are Session IDs. send does not start idle recipients; followup authorizes a new task. Children share workspace files and the root budget. Assign separate write ownership. Presets: "
                 + (presets |> Map.toList |> List.map fst |> String.concat ", "))
                """{"type":"object","properties":{"operation":{"type":"string","enum":["start","send","followup","status","wait","cancel"]},"objective":{"type":"string"},"inputs":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"},"references":{"type":"array","items":{"type":"string","description":"SHA-256 content digest"}}},"additionalProperties":false}]},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string"},"preset":{"type":"string"},"goal":{"type":"boolean"},"message":{"type":"string"},"target":{"type":"string","description":"Direct child Session ID; send also accepts the parent Session ID."},"timeout_ms":{"type":"integer","minimum":1,"maximum":60000},"goal_change":{"type":"object","properties":{"action":{"type":"string","enum":["set","clear","reactivate"]},"expected_revision":{"type":"integer","minimum":0},"objective":{"type":"string"}},"required":["action","expected_revision"],"additionalProperties":false}},"required":["operation"],"additionalProperties":false}"""
                operations


        let inputs input =
            result {
                let! references =
                    input.references
                    |> traverse (fun digest ->
                        result {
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
                            tools = defaults _.tools (Set.toList parent.binding.tools) |> Set.ofList }

                    let! content = inputs request.inputs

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
          summarize = summarize limits
          prepare =
            fun _ call ->
                decode limits call.arguments
                |> Result.mapError (ToolContracts.diagnosticText "delegate" "invalid_arguments")
                |> Result.map (fun operation ->
                    { resources =
                        match operation with
                        | Wait _ -> CallResources.subscription
                        | _ -> CallResources.execution None
                      run =
                        fun context cancellation ->
                            ToolContracts.guardExecution limits cancellation (fun () ->
                                task {
                                    do! System.Threading.Tasks.Task.Yield()
                                    cancellation.ThrowIfCancellationRequested()

                                    let! result = execute context operation cancellation

                                    return
                                        match result with
                                        | Ok result -> CallOutcome.Returned(Some(Content.resultText result))
                                        | Error reason ->
                                            CallOutcome.Refused(
                                                ToolContracts.refusal limits "delegate" "refused" reason
                                            )
                                }) }) }
