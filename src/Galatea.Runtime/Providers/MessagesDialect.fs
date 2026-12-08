namespace Galatea.App.Providers

open System
open System.Text.Json
open System.Text.Json.Nodes
open System.Security.Cryptography
open Galatea.Agent
open Galatea.App.Common
open RequestPayload
open Galatea.App.Common.ResultWorkflow

/// Anthropic Messages requests and streams.
/// Native data: the turn's accepted content blocks in order, including signed `thinking` and `redacted_thinking`.
module internal MessagesDialect =
    // Request limits count optional properties and unions, including nested schemas.
    let rec private schemaCosts schema =
        let kind key =
            ProviderJson.field key schema |> Option.map _.ValueKind

        let union =
            if
                kind "type" = Some JsonValueKind.Array
                || kind "anyOf" = Some JsonValueKind.Array
            then
                1
            else
                0

        let fields =
            match ProviderJson.field "properties" schema with
            | Some fields when fields.ValueKind = JsonValueKind.Object ->
                let required =
                    match ProviderJson.field "required" schema with
                    | Some names when names.ValueKind = JsonValueKind.Array ->
                        names.EnumerateArray() |> Seq.choose StrictJson.text |> Set.ofSeq
                    | _ -> Set.empty

                fields.EnumerateObject()
                |> Seq.map (fun field ->
                    let optional, unions = schemaCosts field.Value
                    optional + (if required.Contains field.Name then 0 else 1), unions)
                |> Seq.toList
            | _ -> []

        let choices =
            match ProviderJson.field "anyOf" schema with
            | Some choices when choices.ValueKind = JsonValueKind.Array ->
                choices.EnumerateArray() |> Seq.map schemaCosts |> Seq.toList
            | _ -> []

        let items =
            ProviderJson.field "items" schema |> Option.map schemaCosts |> Option.toList

        (fields @ choices @ items)
        |> List.fold (fun (o, u) (optional, unions) -> o + optional, u + unions) (0, union)

    type private StrictBudget =
        {
            tools: int
            unions: int
            optional: int
        }

    /// Strict mode in declaration order within the request limits; others keep their schema non-strict.
    let private tools defaultEndpoint (request: ModelRequest) =
        request.tools
        |> List.mapFold
            (fun (budget: StrictBudget) declaration ->
                let schema = parse declaration.schema

                let eligible =
                    defaultEndpoint
                    && ProviderJson.supportsStrict ProviderDialect.Messages false schema

                let optional, unions = if eligible then schemaCosts schema else 0, 0

                let strict =
                    eligible
                    && budget.tools < 20
                    && budget.unions + unions <= 16
                    && budget.optional + optional <= 24

                let tool =
                    node
                        [
                            "name", text declaration.name
                            "description", text declaration.description
                            "input_schema", RequestPayload.Json schema
                            if strict then
                                "strict", boolean true
                        ]


                tool,
                if strict then
                    {
                        tools = budget.tools + 1
                        unions = budget.unions + unions
                        optional = budget.optional + optional
                    }
                else
                    budget)
            { tools = 0; unions = 0; optional = 0 }
        |> fst

    let private block (value: Block) : RequestPayload =
        match value with
        | Block.Text value -> node [ "type", text "text"; "text", text value ]
        | Block.Image(mediaType, data, _) ->
            node
                [
                    "type", text "image"
                    "source",
                    node
                        [
                            "type", text "base64"
                            "media_type", text mediaType
                            "data", RequestPayload.Image("", data)
                        ]
                ]

    let private fields =
        function
        | RequestPayload.Object fields -> fields
        | _ -> []

    let private blockType value =
        fields value
        |> List.tryPick (function
            | "type", RequestPayload.Text kind -> Some kind
            | _ -> None)

    /// Empty text blocks are rejected by the API and never rendered.
    let private nonEmptyText value =
        blockType value <> Some "text"
        || not (
            fields value
            |> List.exists (function
                | "text", RequestPayload.Text "" -> true
                | _ -> false)
        )

    let private cache value =
        node (fields value @ [ "cache_control", node [ "type", text "ephemeral" ] ])

    /// The (role, block) entries one stored message contributes.
    let private entries (model: RequestModel) images saved (message: Message) : (string * RequestPayload) list =
        match message.body with
        | MessageBody.Input _
        | MessageBody.Summary _
        | MessageBody.Notice _ ->
            Blocks.ofInput model.imageInput images message.session message.body
            |> Option.defaultValue []
            |> List.map (fun value -> "user", block value)
        | MessageBody.Result(callId, reply) ->
            let blocks =
                Blocks.ofReply model.imageInput images message.session reply
                |> List.filter ((<>) (Block.Text ""))

            let content =
                match blocks with
                | [] -> [ Block.Text Presentation.emptyResult ]
                | _ -> blocks
                |> List.map block
                |> array

            [
                "user",
                node
                    [
                        "type", text "tool_result"
                        "tool_use_id", text callId
                        "content", content
                        if Blocks.isError reply then
                            "is_error", boolean true
                    ]
            ]
        | MessageBody.Assistant turn ->
            match saved with
            | Some(NativeData.MessagesContent saved) ->
                saved
                |> List.map (fun item ->
                    let fields =
                        [
                            for field in item.EnumerateObject() do
                                if field.Name <> "cache_control" then
                                    let data =
                                        if field.Value.ValueKind = JsonValueKind.String then
                                            text (nonNull (field.Value.GetString()))
                                        else
                                            RequestPayload.Json field.Value

                                    yield field.Name, data
                        ]

                    "assistant", node fields)
            | _ ->
                [
                    yield!
                        turn.parts
                        |> List.map (fun part -> "assistant", block (Block.Text(Presentation.assistantText [ part ])))
                    yield!
                        turn.calls
                        |> List.map (fun call ->
                            "assistant",
                            node
                                [
                                    "type", text "tool_use"
                                    "id", text call.id
                                    "name", text call.name
                                    "input", Calls.requestArguments call.arguments
                                ])
                ]

    /// Consecutive blocks with the same role form one message, as the API requires alternating roles.
    let private group (entries: (string * RequestPayload) list) =
        entries
        |> List.fold
            (fun groups (role, value) ->
                match groups with
                | (current, blocks) :: rest when current = role -> (current, value :: blocks) :: rest
                | _ -> (role, [ value ]) :: groups)
            []
        |> List.rev
        |> List.map (fun (role, blocks) -> role, List.rev blocks)

    let private cacheable value =
        match blockType value with
        | Some("thinking" | "redacted_thinking" | "tool_addition" | "tool_removal") -> false
        | _ -> nonEmptyText value

    let private thinkingDisplay (model: RequestModel) =
        if model.suppressThinking then
            None
        else
            match model.configuration.reasoningSummary with
            | Some value -> Some value.key
            | None when
                model.configuration.isDefaultEndpoint
                && ModelRegistry.supportsAdaptiveThinking model.model
                ->
                Some "summarized"
            | None -> None

    let private replay model (message: Message) =
        match message.body with
        | MessageBody.Assistant turn -> Native.matchingEnvelope model turn.native
        | _ -> None

    let private appendPayload (hash: IncrementalHash) payload =
        for segment in RequestPayload.segments payload do
            match segment with
            | JsonBytes bytes -> hash.AppendData bytes.Span
            | EncodeImage bytes -> hash.AppendData(SHA256.HashData bytes)

    // Reconstruct the declarations at each turn. Each response records only the change made on its request.
    let rec private boundHistory model images (request: ModelRequest) declarations usePrior =
        let history = request.messages |> List.map (fun m -> m, replay model m)

        let prior =
            if usePrior && not (List.isEmpty declarations) then
                history
                |> List.tryPick (fun (_, envelope) -> envelope |> Option.bind _.messagesContext)
            else
                None

        let current = declarations |> List.map (toJson >> parse)
        let initial = prior |> Option.map _.added |> Option.defaultValue current

        let toolName tool =
            Json.text "name" tool
            |> Result.defaultWith (fun fault -> invalidOp fault.message)

        let byName tools =
            tools |> List.map (fun tool -> toolName tool, tool) |> Map.ofList

        let mutable active = byName initial
        let blocks = ResizeArray<string * RequestPayload>()
        let mutable inlineTools = false
        use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256
        appendPayload hash (array [ text request.instructions; array (List.map RequestPayload.Json initial) ])

        let prefix () =
            Convert.ToHexStringLower(hash.GetCurrentHash())

        let append (role, value) =
            if nonEmptyText value then
                appendPayload hash (array [ text role; value ])
                blocks.Add(role, value)

        let change added removed =
            for name in removed do
                inlineTools <- true

                append (
                    "system",
                    node
                        [
                            "type", text "tool_removal"
                            "tool", node [ "type", text "tool_reference"; "name", text name ]
                        ]
                )

                active <- Map.remove name active

            for tool in added do
                inlineTools <- true

                append (
                    "system",
                    node
                        [
                            "type", text "tool_addition"
                            "tool", node [ "type", text "tool_definition"; "definition", RequestPayload.Json tool ]
                        ]
                )

                active <- Map.add (toolName tool) tool active

        let mutable first = true
        let mutable reused = false

        for message, envelope in history do
            let context = envelope |> Option.bind _.messagesContext

            match context with
            | Some previous when not first && not current.IsEmpty -> change previous.added previous.removed
            | _ -> ()

            let native =
                context
                |> Option.filter (fun c -> c.prefix = prefix ())
                |> Option.bind (fun _ -> envelope |> Option.map _.data)

            reused <- reused || native.IsSome
            first <- first && (if prior.IsSome then context.IsNone else native.IsNone)
            entries model images native message |> List.iter append

        if prior.IsSome && not reused then
            // A changed prefix can invalidate the old tool chain while leaving later turns on the current baseline.
            boundHistory model images request declarations false
        else
            let desired = byName current

            let added =
                current
                |> List.filter (fun tool ->
                    active
                    |> Map.tryFind (toolName tool)
                    |> Option.forall (fun old -> not (JsonElement.DeepEquals(old, tool))))

            let removed =
                active |> Map.keys |> Seq.filter (desired.ContainsKey >> not) |> Seq.toList

            change added removed

            let context =
                {
                    prefix = prefix ()
                    added = (if first then current else added)
                    removed = removed
                }

            let top =
                initial
                |> List.map (fun tool ->
                    node [ for p in tool.EnumerateObject() -> p.Name, RequestPayload.Json p.Value ])

            List.ofSeq blocks, top, Some context, inlineTools

    let prepare (model: RequestModel) (images: Images) (request: ModelRequest) =
        let declared = tools model.configuration.isDefaultEndpoint request

        let entries, declared, context, inlineTools =
            if
                model.configuration.isDefaultEndpoint
                && model.scope <> ""
                && ModelRegistry.bindsThinking model.model
            then
                boundHistory model images request declared true
            else
                let history =
                    request.messages
                    |> List.collect (fun m -> entries model images (replay model m |> Option.map _.data) m)

                history, declared, None, false

        let grouped = entries |> List.filter (snd >> nonEmptyText) |> group

        match grouped with
        | [] ->
            Error(Fault.create ProviderErrorKind.InvalidRequest "Messages requires at least one nonempty user message.")
        | (role, _) :: _ when role <> "user" ->
            Error(
                Fault.create
                    ProviderErrorKind.InvalidRequest
                    "The first nonempty Messages message must have the user role."
            )
        | _ ->
            let mark blocks =
                match List.tryFindIndexBack cacheable blocks with
                | Some index -> List.updateAt index (cache blocks[index]) blocks, true
                | None -> blocks, false

            let grouped, _ =
                List.mapFoldBack
                    (fun (role, blocks) remaining ->
                        if remaining = 0 then
                            (role, blocks), remaining
                        else
                            let blocks, marked = mark blocks
                            (role, blocks), (if marked then remaining - 1 else remaining))
                    grouped
                    2

            let declared =
                if declared.IsEmpty then
                    declared
                else
                    List.updateAt (declared.Length - 1) (cache (List.last declared)) declared

            let disableThinking =
                model.reasoning = RequestReasoning.Effort(Some "none")
                && ProviderPresets.isDeepSeekMessages model.configuration.baseUrl

            node
                [
                    if not declared.IsEmpty then
                        "tools", array declared
                    if not (String.IsNullOrEmpty request.instructions) then
                        "system",
                        array
                            [
                                node
                                    [
                                        "type", text "text"
                                        "text", text request.instructions
                                        "cache_control", node [ "type", text "ephemeral" ]
                                    ]
                            ]
                    "model", text model.model
                    "max_tokens", number model.configuration.maxOutputTokens
                    "messages",
                    grouped
                    |> List.map (fun (role, blocks) -> node [ "role", text role; "content", array blocks ])
                    |> array
                    "stream", boolean true
                    if disableThinking then
                        "thinking", node [ "type", text "disabled" ]
                    else
                        for display in thinkingDisplay model |> Option.toList do
                            "thinking", node [ "type", text "adaptive"; "display", text display ]

                        match model.reasoning with
                        | RequestReasoning.Effort(Some effort) -> "output_config", node [ "effort", text effort ]
                        | _ when
                            model.suppressThinking
                            && model.configuration.isDefaultEndpoint
                            && ModelRegistry.supportsAdaptiveThinking model.model
                            ->
                            "output_config", node [ "effort", text "low" ]
                        | _ -> ()
                ]
            |> fun body ->
                Ok(
                    { model with messagesContext = context },
                    (if inlineTools then
                         [ "anthropic-beta", "inline-tools-2026-09-15" ]
                     else
                         []),
                    body
                )

    /// Messages reports uncached input separately; `Usage.input` counts all input tokens.
    let private tokenUsage read =
        let cached = read "cache_read_input_tokens"
        let created = read "cache_creation_input_tokens"

        {
            input = read "input_tokens" + cached + created
            output = read "output_tokens"
            cacheRead = cached
            cacheWrite = created
        }

    let usage root =
        tokenUsage (fun name ->
            Json.present "usage" root
            |> Option.bind (Json.count name)
            |> Option.defaultValue 0L)

    let stopReason =
        function
        | "end_turn"
        | "stop_sequence" -> StopReason.Natural
        | "tool_use" -> StopReason.ToolUse
        | "model_context_window_exceeded" -> StopReason.ContextLimit
        | "max_tokens" -> StopReason.OutputLimit
        | other -> StopReason.Other other

    let private contribution (item: JsonElement) =
        result {
            let! kind = Json.text "type" item
            let native = Some item

            match kind with
            | "text" ->
                let! value = Json.text "text" item
                return TurnContribution.Text([ value ], native)
            | "tool_use" ->
                let! id = Json.text "id" item
                let! name = Json.text "name" item
                let! input = Json.required "input" item
                return TurnContribution.Call(id, name, input.GetRawText(), native)
            | "thinking" ->
                let! value = Json.text "thinking" item
                let! signature = Json.text "signature" item
                do! Json.check (not (String.IsNullOrWhiteSpace signature)) "Thinking signature is empty."
                return TurnContribution.Reasoning([ value ], native)
            | "redacted_thinking" ->
                let! data = Json.text "data" item
                do! Json.check (not (String.IsNullOrWhiteSpace data)) "Redacted thinking data is empty."
                return TurnContribution.Reasoning([], native)
            | "invalid" -> return TurnContribution.Rejected "an incomplete content block was discarded."
            | _ -> return TurnContribution.Ignored
        }
        |> Result.defaultWith (fun failure ->
            TurnContribution.Rejected $"a malformed content block was discarded (%s{failure.message})")

    let private toolUse item =
        Json.peekText "type" item = Some "tool_use"

    let private atLimit reason =
        reason = "max_tokens" || reason = "model_context_window_exceeded"

    let private toTurn (model: RequestModel) content observed reason details =
        let discardCalls = reason = "refusal" || atLimit reason

        let acc =
            (TurnAccumulator.empty, content)
            ||> List.fold (fun acc item ->
                if discardCalls && toolUse item then
                    acc
                else
                    TurnAccumulator.add acc (contribution item))

        let turn =
            if model.messagesContext.IsSome && acc.native.Length <> content.Length then
                TurnAccumulator.toTurnWithNative model None [] observed (stopReason reason) acc
            else
                TurnAccumulator.toTurn model NativeData.MessagesContent [] observed (stopReason reason) acc

        if reason = "refusal" then
            let diagnostic =
                details
                |> Option.bind (fun value ->
                    [ "explanation"; "reason"; "category"; "type" ]
                    |> List.tryPick (fun field ->
                        Json.peekText field value |> Option.filter (String.IsNullOrWhiteSpace >> not)))

            match diagnostic with
            | Some value ->
                { turn with
                    parts =
                        turn.parts
                        @ [ Part.Text(" [Provider refusal: " + Fault.bounded 300 value + "]") ]
                }
            | None -> turn
        else
            turn

    let decode (model: RequestModel) (root: JsonElement) =
        result {
            do! ProviderErrors.check root
            let! content = Json.items "content" root
            let! reason = Json.text "stop_reason" root

            return toTurn model content (usage root) reason (Json.field "stop_details" root)
        }

    /// One streamed content block. Fragment lists are newest first.
    [<NoComparison>]
    type OpenBlock =
        {
            start: JsonElement
            fragments: Map<string, string list>
            arguments: string list
            closed: bool
        }

    /// Stream state. `fields` and `usageFields` hold `message_delta` values over the `message_start` message.
    [<NoComparison>]
    type State =
        {
            message: JsonElement option
            blocks: Map<int, OpenBlock>
            fields: Map<string, JsonElement>
            usageFields: Map<string, int64>
            complete: AssistantTurn option
            stopped: bool
        }

    let initial =
        {
            message = None
            blocks = Map.empty
            fields = Map.empty
            usageFields = Map.empty
            complete = None
            stopped = false
        }

    let isTerminal state = state.stopped || state.complete.IsSome

    let private openBlock verb event (state: State) =
        result {
            let! index = Json.int32 "index" event

            match state.blocks.TryFind index with
            | Some block when not block.closed -> return index, block
            | _ -> return! Error(Fault.malformed (verb + " does not name an open content block."))
        }

    let private properties (value: JsonElement) =
        value.EnumerateObject()
        |> Seq.map (fun property -> property.Name, property.Value.Clone())
        |> Map.ofSeq

    let private delta (state: State) event =
        result {
            let! index, block = openBlock "Delta" event state
            let! value = Json.obj "delta" event
            let! kind = Json.text "type" value

            let blockKind = Json.peekText "type" block.start

            let expected =
                match kind with
                | "text_delta"
                | "citations_delta" -> Some "text"
                | "thinking_delta"
                | "signature_delta" -> Some "thinking"
                | "input_json_delta" -> Some "tool_use"
                | _ -> None

            do!
                Json.check
                    (expected.IsNone || expected = blockKind)
                    "Messages delta does not match the open content block."

            let append name fragment =
                { block with
                    fragments =
                        block.fragments
                        |> Map.add name (fragment :: (block.fragments.TryFind name |> Option.defaultValue []))
                }

            let! next, deltas =
                match kind with
                | "text_delta" ->
                    Json.text "text" value
                    |> Result.map (fun text -> append "text" text, [ { reasoning = false; text = text } ])
                | "thinking_delta" ->
                    Json.text "thinking" value
                    |> Result.map (fun text -> append "thinking" text, [ { reasoning = true; text = text } ])
                | "signature_delta" ->
                    Json.text "signature" value
                    |> Result.map (fun text -> append "signature" text, [])
                | "input_json_delta" ->
                    Json.text "partial_json" value
                    |> Result.map (fun text ->
                        { block with
                            arguments = text :: block.arguments
                        },
                        [])
                | _ -> Ok(block, [])

            return
                { state with
                    blocks = state.blocks.Add(index, next)
                },
                deltas
        }

    let private merge current (value: JsonElement option) =
        value
        |> Option.map (fun found -> Map.fold (fun acc key item -> Map.add key item acc) current (properties found))
        |> Option.defaultValue current

    /// Applies one stream event.
    let step (model: RequestModel) (state: State) (event: JsonElement) =
        result {
            do! ProviderErrors.check event
            let! kind = Json.text "type" event

            match kind with
            | "message" ->
                let! turn = decode model event
                return { state with complete = Some turn }, []
            | "message_start" ->
                do! Json.check state.message.IsNone "Duplicate message_start."
                let! message = Json.obj "message" event

                return
                    { state with
                        message = Some(message.Clone())
                    },
                    []
            | "content_block_start" ->
                do! Json.check state.message.IsSome "Messages stream has not started."
                let! index = Json.int32 "index" event
                do! Json.check (index >= 0 && not (state.blocks.ContainsKey index)) "Invalid content block index."
                let! start = Json.obj "content_block" event
                let! _ = Json.text "type" start

                return
                    { state with
                        blocks =
                            state.blocks.Add(
                                index,
                                {
                                    start = start.Clone()
                                    fragments = Map.empty
                                    arguments = []
                                    closed = false
                                }
                            )
                    },
                    []
            | "content_block_delta" ->
                let! next, deltas = delta state event

                return
                    next,
                    (deltas
                     |> List.filter (fun delta -> not delta.reasoning || RequestModel.visibleReasoning model))
            | "content_block_stop" ->
                let! index, block = openBlock "Stop" event state

                return
                    { state with
                        blocks = state.blocks.Add(index, { block with closed = true })
                    },
                    []
            | "message_delta" ->
                do! Json.check state.message.IsSome "Messages stream has not started."
                let! changes = Json.obj "delta" event
                let! usageChanges = Json.optObj "usage" event

                let usageFields =
                    match usageChanges with
                    | None -> state.usageFields
                    | Some usage ->
                        (state.usageFields, usage.EnumerateObject())
                        ||> Seq.fold (fun counts property ->
                            match Json.countValue property.Value with
                            | Some count -> Map.add property.Name count counts
                            | None -> counts)

                return
                    { state with
                        fields = merge state.fields (Some changes)
                        usageFields = usageFields
                    },
                    []
            | "message_stop" -> return { state with stopped = true }, []
            | "error" -> return! Error(Fault.malformed "Messages provider returned an error event.")
            | _ -> return state, []
        }

    let private completedBlock (block: OpenBlock) : JsonNode =
        let value = ProviderJson.objectNode block.start
        let kind = Json.peekText "type" block.start |> Option.defaultValue ""

        for KeyValue(name, fragments) in block.fragments do
            let prior = Json.peekText name block.start |> Option.defaultValue ""
            value[name] <- ProviderJson.text (prior + (fragments |> List.rev |> String.concat ""))

        let arguments = block.arguments |> List.rev |> String.concat ""
        let invalid = ProviderJson.node [ "type", ProviderJson.text "invalid" ] :> JsonNode

        if not block.closed && kind <> "text" then
            invalid
        elif arguments = "" then
            value
        else
            match Json.parse arguments with
            | Ok parsed ->
                value["input"] <- ProviderJson.valueNode parsed
                value
            | Error _ -> invalid

    let finish (model: RequestModel) (state: State) =
        match state.complete, state.message with
        | Some turn, _ -> Ok turn
        | None, _ when not state.stopped -> Error(Fault.malformed "Messages stream ended before message_stop.")
        | None, None -> Error(Fault.malformed "Messages stream has not started.")
        | None, Some message ->
            let field name =
                state.fields.TryFind name
                |> Option.orElseWith (fun () -> Json.field name message)

            let observed =
                tokenUsage (fun name ->
                    state.usageFields.TryFind name
                    |> Option.orElseWith (fun () -> field "usage" |> Option.bind (Json.count name))
                    |> Option.defaultValue 0L)

            result {
                do! ProviderErrors.checkFields field
                let! reason = Json.textValue "stop_reason" (field "stop_reason")

                let content =
                    state.blocks
                    |> Map.toList
                    |> List.choose (fun (_, block) ->
                        if atLimit reason && toolUse block.start then
                            None
                        else
                            Some(Json.element (completedBlock block)))

                return toTurn model content observed reason (field "stop_details")
            }
