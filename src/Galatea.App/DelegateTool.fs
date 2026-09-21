namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

module internal DelegateTool =
    let create limits (store: Store) (tools: ToolAdapter list) =
        let declaration =
            BuiltinTools.declaration
                "delegate"
                "Start a child task, steer it, or cancel it. Give a clear objective and selected context. The handle identifies the start Call; progress and a final report arrive later. Children share the root budget and can only narrow inherited access."
                """{"type":"object","properties":{"operation":{"type":"string","enum":["start","steer","cancel"]},"objective":{"type":"string"},"inputs":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"},"references":{"type":"array","items":{"type":"string","description":"SHA-256 content digest"}}},"additionalProperties":false}]},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string"},"read_scope":{"type":"array","items":{"type":"string"}},"write_scope":{"type":"array","items":{"type":"string"}},"deadline":{"type":"string"},"handle":{"type":"string"},"message":{"type":"string"}},"required":["operation"],"additionalProperties":false}"""

        let require =
            function
            | Ok value -> value
            | Error detail -> invalidOp (sprintf "%A" detail)

        { declaration = declaration
          fingerprint = declaration.contractKey
          requiresWrite = false
          replayPolicy = ReplayPolicy.Repeatable
          exclusionKey = fun _ _ -> Ok None
          reconcile = None
          execute =
            fun context call _ ->
                task {
                    try
                        let arguments =
                            MachineJson.parseObject "delegate arguments" (ExactText.value call.arguments)
                            |> require

                        let text name = ProviderJson.stringField arguments name

                        let optional name =
                            ProviderJson.optionalString arguments name

                        let strings name fallback =
                            ProviderJson.field arguments name
                            |> Option.map (fun value -> ProviderJson.items value |> List.map ProviderJson.asString)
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
                                  "deadline" ]
                            | "steer" -> [ "operation"; "handle"; "message" ]
                            | "cancel" -> [ "operation"; "handle" ]
                            | _ -> invalidOp "Unknown delegation operation."

                        for field in arguments.EnumerateObject() do
                            if not (List.contains field.Name fields) then
                                invalidOp ("Unsupported delegation field: " + field.Name)

                        let result =
                            match operation with
                            | "start" ->
                                let parent = store.Session context.session |> require |> Option.get
                                let write = strings "write_scope" parent.binding.writeScope
                                let offered = strings "tools" (Set.toList parent.binding.tools) |> Set.ofList

                                let offered =
                                    if write.IsEmpty then
                                        offered
                                        |> Set.filter (fun name ->
                                            tools
                                            |> List.tryFind (fun tool -> tool.declaration.name = name)
                                            |> Option.forall (fun tool -> not tool.requiresWrite))
                                    else
                                        offered

                                let binding =
                                    { parent.binding with
                                        workingDirectory =
                                            optional "workdir" |> Option.defaultValue parent.binding.workingDirectory
                                        tools = offered
                                        readScope = strings "read_scope" parent.binding.readScope
                                        writeScope = write }

                                let inputs =
                                    match ProviderJson.field arguments "inputs" with
                                    | None -> Content.text limits "" |> require
                                    | Some value when value.ValueKind = JsonValueKind.String ->
                                        Content.text limits (ProviderJson.asString value) |> require
                                    | Some value when value.ValueKind = JsonValueKind.Object ->
                                        for field in value.EnumerateObject() do
                                            if field.Name <> "text" && field.Name <> "references" then
                                                invalidOp "Unknown brief input field."

                                        let text =
                                            ProviderJson.optionalString value "text"
                                            |> Option.defaultValue ""
                                            |> Content.text limits
                                            |> require

                                        let references =
                                            ProviderJson.field value "references"
                                            |> Option.map ProviderJson.items
                                            |> Option.defaultValue []
                                            |> List.map (fun item ->
                                                let digest =
                                                    ProviderJson.asString item |> ContentDigest.tryParse |> require

                                                if not (store.CanReadContent(parent.id, digest) |> require) then
                                                    invalidOp "The parent cannot read this content reference."

                                                store.ContentReference digest
                                                |> require
                                                |> Option.defaultWith (fun () ->
                                                    invalidOp "Content reference is unavailable.")
                                                |> ContentPart.Reference)

                                        AgentContent.tryCreate limits (AgentContent.content text @ references)
                                        |> require
                                    | _ -> invalidOp "inputs must be text or an object containing text and references."

                                let deadline =
                                    optional "deadline"
                                    |> Option.map (fun raw ->
                                        match
                                            DateTimeOffset.TryParseExact(
                                                raw,
                                                [| "yyyy-MM-dd'T'HH:mm:ss'Z'"; "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'" |],
                                                CultureInfo.InvariantCulture,
                                                DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
                                            )
                                        with
                                        | true, value -> Instant(value.ToUnixTimeMilliseconds())
                                        | _ -> invalidOp "deadline must be an ISO 8601 UTC instant ending in Z.")
                                    |> Option.orElse (
                                        parent.assignment |> Option.bind (fun assignment -> assignment.brief.deadline)
                                    )

                                let brief =
                                    { objective =
                                        ExactText.tryCreate limits.maxInlineUtf8Bytes (text "objective") |> require
                                      inputs = inputs
                                      binding = binding
                                      deadline = deadline }

                                let child = store.StartChild(limits, context.callId, brief) |> require

                                JsonSerializer.Serialize
                                    {| status = "pending"
                                       handle = CallId.toText context.callId
                                       child = SessionId.toText child |}
                            | "steer" ->
                                let handle = text "handle" |> CallId.tryParse |> require

                                store.SteerChild(
                                    limits,
                                    context.callId,
                                    handle,
                                    Content.text limits (text "message") |> require
                                )
                                |> require

                                JsonSerializer.Serialize
                                    {| status = "accepted"
                                       handle = CallId.toText handle |}
                            | _ ->
                                let handle = text "handle" |> CallId.tryParse |> require
                                let child = store.ChildForCall(context.callId, handle) |> require

                                if not (store.Controls child.id |> require).ended then
                                    store.ApplyControl(
                                        limits,
                                        child.id,
                                        CallId.toText context.callId,
                                        { principal = SessionId.toText context.session
                                          channel = child.channel
                                          origin = InputOrigin.Session context.session },
                                        SessionControl.Cancel,
                                        Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                                    )
                                    |> require
                                    |> ignore

                                JsonSerializer.Serialize
                                    {| status = "cancelled"
                                       handle = CallId.toText handle |}

                        return CallOutcome.Returned(Some(Content.text limits result |> require))
                    with failure ->
                        return CallOutcome.Refused(Problem.create (Content.text limits failure.Message |> require))
                } }
