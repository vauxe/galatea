namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

module internal DelegateTool =
    let create
        limits
        (store: Store)
        (tools: ToolAdapter list)
        (presets: Map<string, DelegationPreset>)
        (workspace: LocalAuthority option)
        =
        let declaration =
            BuiltinTools.declaration
                "delegate"
                ("Start a child task, steer it, or cancel it. Give a clear objective and selected context. The handle identifies the start Call; progress and a final report arrive later. Children share the root budget and can only narrow inherited access. Configured presets: "
                 + (presets |> Map.toList |> List.map fst |> String.concat ", "))
                """{"type":"object","properties":{"operation":{"type":"string","enum":["start","steer","cancel"]},"objective":{"type":"string"},"inputs":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"},"references":{"type":"array","items":{"type":"string","description":"SHA-256 content digest"}}},"additionalProperties":false}]},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string"},"read_scope":{"type":"array","items":{"type":"string"}},"write_scope":{"type":"array","items":{"type":"string"}},"preset":{"type":"string"},"requirements":{"type":"array","items":{"type":"string"}},"goal":{"type":"boolean"},"deadline":{"type":"string"},"handle":{"type":"string"},"message":{"type":"string"},"brief":{"type":"object","properties":{"objective":{"type":"string"},"inputs":{"oneOf":[{"type":"string"},{"type":"object","properties":{"text":{"type":"string"},"references":{"type":"array","items":{"type":"string","description":"SHA-256 content digest"}}},"additionalProperties":false}]},"tools":{"type":"array","items":{"type":"string"}},"workdir":{"type":"string"},"read_scope":{"type":"array","items":{"type":"string"}},"write_scope":{"type":"array","items":{"type":"string"}},"requirements":{"type":"array","items":{"type":"string"}},"goal":{"type":"boolean"},"deadline":{"type":"string"}},"additionalProperties":false}},"required":["operation"],"additionalProperties":false}"""

        let require =
            function
            | Ok value -> value
            | Error detail -> invalidOp (sprintf "%A" detail)

        let inputs session (value: JsonElement) =
            match value.ValueKind with
            | JsonValueKind.String -> Content.text limits (ProviderJson.asString value) |> require
            | JsonValueKind.Object ->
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
                        let digest = ProviderJson.asString item |> ContentDigest.tryParse |> require

                        if not (store.CanReadContent(session, digest) |> require) then
                            invalidOp "The parent cannot read this content reference."

                        store.ContentReference digest
                        |> require
                        |> Option.defaultWith (fun () -> invalidOp "Content reference is unavailable.")
                        |> ContentPart.Reference)

                AgentContent.tryCreate limits (AgentContent.content text @ references)
                |> require
            | _ -> invalidOp "inputs must be text or an object containing text and references."


        let deadline (raw: string) =
            match
                DateTimeOffset.TryParseExact(
                    raw,
                    [| "yyyy-MM-dd'T'HH:mm:ss'Z'"; "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'" |],
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
                )
            with
            | true, value -> Instant(value.ToUnixTimeMilliseconds())
            | _ -> invalidOp "deadline must be an ISO 8601 UTC instant ending in Z."

        let fingerprint =
            [ declaration.contractKey
              workspace
              |> Option.map (fun authority ->
                  Canonical.fields (LocalAuthority.root authority :: LocalAuthority.excluded authority))
              |> Option.defaultValue ""
              presets
              |> Map.toList
              |> List.map (fun (name, preset) ->
                  Canonical.fields
                      [ name
                        (if preset.isolated then "copy-v1" else "shared")
                        Canonical.optional preset.model
                        Canonical.optional preset.reasoningEffort
                        Canonical.optional (preset.tools |> Option.map Canonical.fields)
                        Canonical.optional preset.workingDirectory
                        Canonical.optional (preset.readScope |> Option.map Canonical.fields)
                        Canonical.optional (preset.writeScope |> Option.map Canonical.fields) ])
              |> Canonical.fields
              tools
              |> List.filter _.requiresWrite
              |> List.map _.declaration.name
              |> List.sort
              |> Canonical.fields ]
            |> BuiltinTools.fingerprint

        { declaration = declaration
          requiresWrite = false
          bind = ToolAdapter.binding (fingerprint) ReplayPolicy.Repeatable (fun _ _ -> Ok None)
          reconcile = None
          execute =
            fun context call cancellation ->
                task {
                    do! System.Threading.Tasks.Task.Yield()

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
                                    match store.StartedChild context.callId |> require with
                                    | Some child -> child
                                    | None ->
                                        let parent = store.Session context.session |> require |> Option.get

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

                                        let binding =
                                            if preset |> Option.exists _.isolated then
                                                let authority =
                                                    workspace
                                                    |> Option.defaultWith (fun () ->
                                                        invalidOp
                                                            "Isolated delegation needs local workspace authority.")

                                                WorkspaceCopy.create
                                                    authority
                                                    context
                                                    parent.binding
                                                    binding
                                                    cancellation
                                            else
                                                binding

                                        let inputs =
                                            ProviderJson.field arguments "inputs"
                                            |> Option.map (inputs parent.id)
                                            |> Option.defaultWith (fun () -> Content.text limits "" |> require)

                                        let deadline =
                                            optional "deadline"
                                            |> Option.map deadline
                                            |> Option.orElse (
                                                [ parent.assignment
                                                  |> Option.bind (fun assignment -> assignment.brief.deadline)
                                                  store.GoalDeadline context.callId |> require ]
                                                |> List.choose id
                                                |> List.sort
                                                |> List.tryHead
                                            )

                                        let brief =
                                            { objective =
                                                ExactText.tryCreate limits.maxInlineUtf8Bytes (text "objective")
                                                |> require
                                              inputs = inputs
                                              binding = binding
                                              requirements = strings "requirements" [] |> Set.ofList
                                              goal =
                                                ProviderJson.field arguments "goal"
                                                |> Option.map (fun value -> value.GetBoolean())
                                                |> Option.defaultValue false
                                              deadline = deadline }

                                        store.StartChild(limits, context.callId, brief) |> require


                                JsonSerializer.Serialize
                                    {| status = "pending"
                                       handle = CallId.toText context.callId
                                       child = SessionId.toText child |}
                            | "steer" ->
                                let handle = text "handle" |> CallId.tryParse |> require

                                if not (store.HasSteeredChild(context.callId, handle) |> require) then
                                    let revision =
                                        ProviderJson.field arguments "brief"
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
                                                ProviderJson.field value name
                                                |> Option.map (fun array ->
                                                    ProviderJson.items array |> List.map ProviderJson.asString)

                                            let write = strings "write_scope"
                                            let offered = strings "tools" |> Option.map Set.ofList

                                            { objective =
                                                ProviderJson.optionalString value "objective"
                                                |> Option.map (fun text ->
                                                    ExactText.tryCreate limits.maxInlineUtf8Bytes text |> require)
                                              inputs =
                                                ProviderJson.field value "inputs"
                                                |> Option.map (inputs context.session)
                                              tools = offered
                                              workingDirectory = ProviderJson.optionalString value "workdir"
                                              readScope = strings "read_scope"
                                              writeScope = write
                                              requirements = strings "requirements" |> Option.map Set.ofList
                                              goal =
                                                ProviderJson.field value "goal"
                                                |> Option.map (fun item -> item.GetBoolean())
                                              deadline =
                                                ProviderJson.optionalString value "deadline" |> Option.map deadline })

                                    store.SteerChild(
                                        limits,
                                        context.callId,
                                        handle,
                                        Content.text limits (text "message") |> require,
                                        revision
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
