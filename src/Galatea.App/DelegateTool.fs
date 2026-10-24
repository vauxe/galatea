namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

module internal DelegateTool =
    let create limits (store: Store) (presets: Map<string, DelegationPreset>) =
        let declaration =
            ToolContracts.declaration
                "delegate"
                ("Start or reuse a child Session, send a sourced message, inspect state, wait, or cancel current work. Targets are Session IDs. send does not start idle recipients; followup authorizes a new task. Children share workspace files and the root budget. Assign separate write ownership. Presets: "
                 + (presets |> Map.toList |> List.map fst |> String.concat ", "))
                """{"type":"object","properties":{"operation":{"type":"string","enum":["start","send","followup","status","wait","cancel"]},"objective":{"type":"string"},"inputs":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"},"references":{"type":"array","items":{"type":"string","description":"SHA-256 content digest"}}},"additionalProperties":false}]},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string"},"read_scope":{"type":"array","items":{"type":"string"}},"write_scope":{"type":"array","items":{"type":"string"}},"preset":{"type":"string"},"goal":{"type":"boolean"},"message":{"type":"string"},"target":{"type":"string","description":"Direct child Session ID; send also accepts the parent Session ID."},"timeout_ms":{"type":"integer","minimum":1,"maximum":60000},"goal_change":{"type":"object","properties":{"action":{"type":"string","enum":["set","clear","reactivate"]},"expected_revision":{"type":"integer","minimum":0},"objective":{"type":"string"}},"required":["action","expected_revision"],"additionalProperties":false}},"required":["operation"],"additionalProperties":false}"""


        let inputs session (value: JsonElement) =
            match value.ValueKind with
            | JsonValueKind.String -> Content.text limits (JsonValue.asString value) |> Failures.require
            | JsonValueKind.Object ->
                for field in value.EnumerateObject() do
                    if field.Name <> "text" && field.Name <> "references" then
                        invalidOp "Unknown brief input field."

                let text =
                    JsonValue.optionalString value "text"
                    |> Option.defaultValue ""
                    |> Content.text limits
                    |> Failures.require

                let references =
                    JsonValue.field value "references"
                    |> Option.map JsonValue.items
                    |> Option.defaultValue []
                    |> List.map (fun item ->
                        let digest = JsonValue.asString item |> ContentDigest.tryParse |> Failures.require

                        if not (store.CanReadContent(session, digest) |> Failures.require) then
                            invalidOp "The parent cannot read this content reference."

                        store.ContentReference digest
                        |> Failures.require
                        |> Option.defaultWith (fun () -> invalidOp "Content reference is unavailable.")
                        |> ContentPart.Reference)

                AgentContent.tryCreate limits (AgentContent.parts text @ references)
                |> Failures.require
            | _ -> invalidOp "inputs must be text or an object containing text and references."


        { declaration = declaration
          isAvailable = fun _ -> true
          resources =
            fun _ call ->
                MachineJson.parseObject "delegate arguments" (ExactText.value call.arguments)
                |> Result.bind (fun arguments ->
                    match JsonValue.field arguments "operation" with
                    | Some value when value.ValueKind = JsonValueKind.String ->
                        Ok(
                            if value.GetString() = "wait" then
                                CallResources.subscription
                            else
                                CallResources.execution None
                        )
                    | _ -> Error "A delegation operation is required.")

          execute =
            fun context call cancellation ->
                task {
                    do! System.Threading.Tasks.Task.Yield()

                    try
                        let arguments =
                            MachineJson.parseObject "delegate arguments" (ExactText.value call.arguments)
                            |> Failures.require

                        let text name = JsonValue.stringField arguments name

                        let optional name = JsonValue.optionalString arguments name

                        let strings name fallback =
                            JsonValue.field arguments name
                            |> Option.map (fun value -> JsonValue.items value |> List.map JsonValue.asString)
                            |> Option.defaultValue fallback

                        let operation = text "operation"

                        let fields =
                            match operation with
                            | "start" ->
                                [ "operation"
                                  "objective"
                                  "inputs"
                                  "tools"
                                  "workdir"
                                  "read_scope"
                                  "write_scope"

                                  "goal"
                                  "preset" ]
                            | "send" -> [ "operation"; "target"; "message" ]
                            | "followup" -> [ "operation"; "target"; "message"; "goal_change" ]
                            | "status"
                            | "cancel" -> [ "operation"; "target" ]
                            | "wait" -> [ "operation"; "target"; "timeout_ms" ]
                            | _ -> invalidOp "Unknown delegation operation."

                        for field in arguments.EnumerateObject() do
                            if not (List.contains field.Name fields) then
                                invalidOp ("Unsupported delegation field: " + field.Name)

                        let target () =
                            text "target" |> SessionId.tryParse |> Failures.require

                        let! waitResult =
                            if operation = "wait" then
                                let target =
                                    optional "target" |> Option.map (SessionId.tryParse >> Failures.require)

                                let timeout =
                                    JsonValue.field arguments "timeout_ms"
                                    |> Option.map _.GetInt32()
                                    |> Option.defaultValue 30000

                                store.WaitDelegate(context.callId, target, timeout, cancellation)
                            else
                                System.Threading.Tasks.Task.FromResult(Ok "")

                        let result =
                            match operation with
                            | "start" ->
                                let child =
                                    match store.StartedChild context.callId |> Failures.require with
                                    | Some child -> child
                                    | None ->
                                        let parent = store.Session context.session |> Failures.require |> Option.get

                                        let preset =
                                            optional "preset"
                                            |> Option.map (fun name ->
                                                presets
                                                |> Map.tryFind name
                                                |> Option.defaultWith (fun () -> invalidOp ("Unknown preset: " + name)))

                                        let defaults select fallback =
                                            preset |> Option.bind select |> Option.defaultValue fallback

                                        let write =
                                            strings "write_scope" (defaults _.writeScope parent.binding.writeScope)

                                        let offered =
                                            strings "tools" (defaults _.tools (Set.toList parent.binding.tools))
                                            |> Set.ofList

                                        let binding =
                                            { parent.binding with
                                                model = defaults _.model parent.binding.model
                                                reasoningEffort =
                                                    preset
                                                    |> Option.bind _.reasoningEffort
                                                    |> Option.orElse parent.binding.reasoningEffort
                                                workingDirectory =
                                                    optional "workdir"
                                                    |> Option.defaultValue (
                                                        defaults _.workingDirectory parent.binding.workingDirectory
                                                    )
                                                tools = offered
                                                readScope =
                                                    strings "read_scope" (defaults _.readScope parent.binding.readScope)
                                                writeScope = write }

                                        let inputs =
                                            JsonValue.field arguments "inputs"
                                            |> Option.map (inputs parent.id)
                                            |> Option.defaultWith (fun () -> Content.text limits "" |> Failures.require)

                                        let brief =
                                            { definition =
                                                { objective =
                                                    ExactText.tryCreate limits.maxInlineUtf8Bytes (text "objective")
                                                    |> Failures.require }
                                              inputs = inputs
                                              binding = binding
                                              goal =
                                                JsonValue.field arguments "goal"
                                                |> Option.map (fun value -> value.GetBoolean())
                                                |> Option.defaultValue false }

                                        store.StartChild(limits, context.callId, brief) |> Failures.require


                                JsonSerializer.Serialize
                                    {| status = "pending"
                                       source_invocation = CallId.toText context.callId
                                       child = SessionId.toText child |}
                            | "send"
                            | "followup" ->
                                let change =
                                    JsonValue.field arguments "goal_change"
                                    |> Option.map (fun value ->
                                        for field in value.EnumerateObject() do
                                            if
                                                not (
                                                    List.contains
                                                        field.Name
                                                        [ "action"; "expected_revision"; "objective" ]
                                                )
                                            then
                                                invalidOp ("Unknown Goal change field: " + field.Name)

                                        let action = JsonValue.stringField value "action"

                                        if action <> "set" && (JsonValue.field value "objective").IsSome then
                                            invalidOp "Only set accepts an objective."

                                        let action =
                                            match action with
                                            | "set" ->
                                                ChildGoalAction.Set
                                                    { objective =
                                                        JsonValue.stringField value "objective"
                                                        |> ExactText.tryCreate limits.maxInlineUtf8Bytes
                                                        |> Failures.require }
                                            | "clear" -> ChildGoalAction.Clear
                                            | "reactivate" -> ChildGoalAction.Reactivate
                                            | _ -> invalidOp "Unknown Goal change action."

                                        { expectedRevision = value.GetProperty("expected_revision").GetInt64()
                                          action = action })

                                let receipt =
                                    store.SendDelegateMessage(
                                        limits,
                                        context.callId,
                                        target (),
                                        Content.text limits (text "message") |> Failures.require,
                                        (operation = "followup"),
                                        change
                                    )
                                    |> Failures.require

                                JsonSerializer.Serialize
                                    {| status = "accepted"
                                       target = SessionId.toText receipt.session
                                       message = EntryId.toText receipt.entry |}
                            | "status" ->
                                store.DelegateStatus(context.callId, target ())
                                |> Failures.require
                                |> JsonSerializer.Serialize
                            | "wait" -> JsonSerializer.Serialize {| status = waitResult |> Failures.require |}
                            | _ ->
                                let child = target ()

                                store.ApplyControl(
                                    limits,
                                    child,
                                    CallId.toText context.callId,
                                    InputSource.Session context.session,
                                    SessionControl.Cancel,
                                    Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                                    sourceCall = context.callId
                                )
                                |> Failures.require
                                |> ignore

                                JsonSerializer.Serialize
                                    {| status = "cancelled"
                                       target = SessionId.toText child |}

                        return CallOutcome.Returned(ToolOutput.Content(Some(Content.resultText result)))
                    with
                    | :? StoreFailure as failure -> return raise failure
                    | failure ->
                        return
                            CallOutcome.Refused(
                                Problem.create (Content.text limits failure.Message |> Failures.require)
                            )
                } }
