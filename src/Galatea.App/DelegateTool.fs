namespace Galatea.App

open System
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

module internal DelegateTool =
    let create limits (store: Store) (tools: ToolAdapter list) (presets: Map<string, DelegationPreset>) =
        let declaration =
            ToolContracts.declaration
                "delegate"
                ("Start a child task, steer it, or cancel it. Give a clear objective and selected context. The handle identifies the start Call; progress and a final report arrive later. Children share workspace files and the root budget, and can only narrow inherited access. Assign separate write ownership for concurrent edits. Configured presets: "
                 + (presets |> Map.toList |> List.map fst |> String.concat ", "))
                """{"type":"object","properties":{"operation":{"type":"string","enum":["start","steer","cancel"]},"objective":{"type":"string"},"inputs":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"},"references":{"type":"array","items":{"type":"string","description":"SHA-256 content digest"}}},"additionalProperties":false}]},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string"},"read_scope":{"type":"array","items":{"type":"string"}},"write_scope":{"type":"array","items":{"type":"string"}},"preset":{"type":"string"},"requirements":{"type":"array","items":{"type":"string"}},"goal":{"type":"boolean"},"deadline":{"type":"string"},"handle":{"type":"string"},"message":{"type":"string"},"brief":{"type":"object","properties":{"objective":{"type":"string"},"inputs":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"},"references":{"type":"array","items":{"type":"string","description":"SHA-256 content digest"}}},"additionalProperties":false}]},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string"},"read_scope":{"type":"array","items":{"type":"string"}},"write_scope":{"type":"array","items":{"type":"string"}},"requirements":{"type":"array","items":{"type":"string"}},"goal":{"type":"boolean"},"deadline":{"type":"string"}},"additionalProperties":false}},"required":["operation"],"additionalProperties":false}"""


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


        let fingerprint =
            [ declaration.contractKey
              presets
              |> Map.toList
              |> List.map (fun (name, preset) ->
                  Canonical.encodeFields
                      [ name
                        Canonical.encodeOptionalString preset.model
                        Canonical.encodeOptionalString preset.reasoningEffort
                        Canonical.encodeOptionalString (preset.tools |> Option.map Canonical.encodeFields)
                        Canonical.encodeOptionalString preset.workingDirectory
                        Canonical.encodeOptionalString (preset.readScope |> Option.map Canonical.encodeFields)
                        Canonical.encodeOptionalString (preset.writeScope |> Option.map Canonical.encodeFields) ])
              |> Canonical.encodeFields
              tools |> List.map _.declaration.name |> List.sort |> Canonical.encodeFields ]
            |> ToolContracts.fingerprint

        { declaration = declaration
          isAvailable = fun _ -> true
          bind = ToolAdapter.binding (fingerprint) ReplayPolicy.Repeatable (fun _ _ -> Ok None)
          reconcile = None
          execute =
            fun context call _ ->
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
                                  "requirements"
                                  "goal"
                                  "deadline"
                                  "preset" ]
                            | "steer" -> [ "operation"; "handle"; "message"; "brief" ]
                            | "cancel" -> [ "operation"; "handle" ]
                            | _ -> invalidOp "Unknown delegation operation."

                        for field in arguments.EnumerateObject() do
                            if not (List.contains field.Name fields) then
                                invalidOp ("Unsupported delegation field: " + field.Name)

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

                                        let deadline =
                                            optional "deadline"
                                            |> Option.map (Instant.tryParseUtc >> Failures.require)
                                            |> Option.orElse (store.CallDeadline context.callId |> Failures.require)

                                        let brief =
                                            { definition =
                                                { objective =
                                                    ExactText.tryCreate limits.maxInlineUtf8Bytes (text "objective")
                                                    |> Failures.require
                                                  requiredChecks = strings "requirements" [] |> Set.ofList
                                                  deadline = deadline }
                                              inputs = inputs
                                              binding = binding
                                              goal =
                                                JsonValue.field arguments "goal"
                                                |> Option.map (fun value -> value.GetBoolean())
                                                |> Option.defaultValue false }

                                        store.StartChild(limits, context.callId, brief) |> Failures.require


                                JsonSerializer.Serialize
                                    {| status = "pending"
                                       handle = CallId.toText context.callId
                                       child = SessionId.toText child |}
                            | "steer" ->
                                let handle = text "handle" |> CallId.tryParse |> Failures.require

                                if not (store.HasSteeredChild(context.callId, handle) |> Failures.require) then
                                    let revision =
                                        JsonValue.field arguments "brief"
                                        |> Option.map (fun value ->
                                            if value.ValueKind <> JsonValueKind.Object then
                                                invalidOp "brief must be an object."

                                            for field in value.EnumerateObject() do
                                                if
                                                    not (
                                                        List.contains
                                                            field.Name
                                                            [ "objective"
                                                              "inputs"
                                                              "tools"
                                                              "workdir"
                                                              "read_scope"
                                                              "write_scope"
                                                              "requirements"
                                                              "goal"
                                                              "deadline" ]
                                                    )
                                                then
                                                    invalidOp ("Unsupported brief revision field: " + field.Name)

                                            let strings name =
                                                JsonValue.field value name
                                                |> Option.map (fun array ->
                                                    JsonValue.items array |> List.map JsonValue.asString)

                                            let write = strings "write_scope"
                                            let offered = strings "tools" |> Option.map Set.ofList

                                            { objective =
                                                JsonValue.optionalString value "objective"
                                                |> Option.map (fun text ->
                                                    ExactText.tryCreate limits.maxInlineUtf8Bytes text
                                                    |> Failures.require)
                                              inputs =
                                                JsonValue.field value "inputs" |> Option.map (inputs context.session)
                                              tools = offered
                                              workingDirectory = JsonValue.optionalString value "workdir"
                                              readScope = strings "read_scope"
                                              writeScope = write
                                              requiredChecks = strings "requirements" |> Option.map Set.ofList
                                              goal =
                                                JsonValue.field value "goal"
                                                |> Option.map (fun item -> item.GetBoolean())
                                              deadline =
                                                JsonValue.optionalString value "deadline"
                                                |> Option.map (Instant.tryParseUtc >> Failures.require) })

                                    store.SteerChild(
                                        limits,
                                        context.callId,
                                        handle,
                                        Content.text limits (text "message") |> Failures.require,
                                        revision
                                    )
                                    |> Failures.require


                                JsonSerializer.Serialize
                                    {| status = "accepted"
                                       handle = CallId.toText handle |}
                            | _ ->
                                let handle = text "handle" |> CallId.tryParse |> Failures.require
                                let child = store.ChildForCall(context.callId, handle) |> Failures.require

                                if not (store.Controls child.id |> Failures.require).ended then
                                    store.ApplyControl(
                                        limits,
                                        child.id,
                                        CallId.toText context.callId,
                                        InputSource.Session context.session,
                                        SessionControl.Cancel,
                                        Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                                    )
                                    |> Failures.require
                                    |> ignore

                                JsonSerializer.Serialize
                                    {| status = "cancelled"
                                       handle = CallId.toText handle |}

                        return CallOutcome.Returned(ToolOutput.Content(Some(Content.resultText result)))
                    with
                    | :? StoreFailure as failure -> return raise failure
                    | failure ->
                        return
                            CallOutcome.Refused(
                                Problem.create (Content.text limits failure.Message |> Failures.require)
                            )
                } }
