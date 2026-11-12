namespace Galatea.App

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime
open JsonValue
open ProviderJson

module internal MessagesCodec =
    // Request limits count optional properties and unions, including nested schemas.
    let private schemaCosts schema =
        let mutable optional = 0
        let mutable unions = 0

        let rec visit (schema: JsonNode | null) =
            match schema with
            | :? JsonObject as value ->
                if value["type"] :? JsonArray || value["anyOf"] :? JsonArray then
                    unions <- unions + 1

                match value["properties"] with
                | :? JsonObject as fields ->
                    let required =
                        match value["required"] with
                        | :? JsonArray as names ->
                            names |> Seq.map (fun name -> (nonNull name).GetValue<string>()) |> Set.ofSeq
                        | _ -> Set.empty

                    for field in fields do
                        if not (Set.contains field.Key required) then
                            optional <- optional + 1

                        visit field.Value
                | _ -> ()

                match value["anyOf"] with
                | :? JsonArray as choices -> choices |> Seq.iter visit
                | _ -> ()

                visit value["items"]
            | _ -> ()

        visit schema
        optional, unions

    // Rendering and continuity validation share the same wire prefix, including
    // strict decisions that can change across configuration edits and restarts.
    let private requestPrefix (request: TurnRequest) =
        let mutable strictTools = 0
        let mutable strictUnions = 0
        let mutable strictOptional = 0

        let tools =
            request.tools
            |> List.map (fun declaration ->
                let schema = JsonNode.Parse(ExactText.value declaration.inputSchema)
                let eligible = supportsStrict ProviderDialect.Messages schema
                let optional, unions = if eligible then schemaCosts schema else 0, 0

                let strict =
                    eligible
                    && strictTools < 20
                    && strictUnions + unions <= 16
                    && strictOptional + optional <= 24

                let tool =
                    node
                        [ "name", text declaration.name
                          "description", text declaration.description
                          "input_schema", schema ]

                if strict then
                    strictTools <- strictTools + 1
                    strictUnions <- strictUnions + unions
                    strictOptional <- strictOptional + optional
                    tool["strict"] <- boolean true

                tool :> JsonNode)
            |> array

        let prefix = JsonObject()
        let instructions = Content.preview request.prefix

        if not (String.IsNullOrEmpty instructions) then
            prefix["system"] <- array [ node [ "type", text "text"; "text", text instructions ] ]

        if tools.Count > 0 then
            prefix["tools"] <- tools

        prefix

    // Signed thinking binds to the earlier thinking as well as system, tools,
    // and neutral history. Record the retained chain so a dropped block cannot
    // silently invalidate later signatures, including on a subsequent turn.
    let private thinkingHistory configuration (request: TurnRequest) prefixDigest =
        let wanted = reasoningReplay configuration request
        let retained = ResizeArray<int * JsonElement>()
        let mutable chain = ""

        for envelope in request.envelopes |> List.sortBy _.startIndex do
            if
                wanted envelope
                && envelope.prefixDigest = request.prefixDigest
                && not envelope.predecessorsRemoved
            then
                use document = JsonDocument.Parse(ExactText.value envelope.content)
                let entries = document.RootElement.EnumerateArray() |> Seq.toList

                let bound =
                    entries
                    |> List.tryHead
                    |> Option.exists (fun entry ->
                        optionalString entry "prefix" = Some prefixDigest
                        && optionalString entry "prior" = Some chain)

                if bound then
                    for entry in entries do
                        retained.Add(
                            envelope.startIndex + entry.GetProperty("offset").GetInt32(),
                            entry.GetProperty("item").Clone()
                        )

                    chain <- digest (chain + ExactText.value envelope.content)

        List.ofSeq retained, chain

    let render (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let messages = JsonArray()
        let mutable previousRole = ""
        let mutable blocks = JsonArray()
        let prefix = requestPrefix request
        let prefixDigest = digest (prefix.ToJsonString())

        let native =
            thinkingHistory configuration request prefixDigest
            |> fst
            |> List.groupBy fst
            |> List.map (fun (index, entries) -> index, List.map snd entries)
            |> Map.ofList

        let add role (block: JsonNode) =
            if role <> previousRole then
                blocks <- JsonArray()
                messages.Add(node [ "role", text role; "content", blocks ])
                previousRole <- role

            blocks.Add block

        let continuity index =
            native
            |> Map.tryFind index
            |> Option.defaultValue []
            |> List.iter (fun item -> add "assistant" (JsonSerializer.SerializeToNode item |> nonNull))

        request.conversation
        |> List.iteri (fun index item ->
            continuity index

            match item with
            | TranscriptItem.Input(source, body) ->
                if ProviderMedia.hasMedia body then
                    for block in
                        ProviderMedia.blocks
                            configuration
                            request.imageDetailPolicy
                            resolve
                            (Some(InputSource.header source))
                            body do
                        add "user" block
                else
                    add "user" (node [ "type", text "text"; "text", text (sourceText source body) ])
            | TranscriptItem.AssistantText body ->
                add "assistant" (node [ "type", text "text"; "text", text (Content.preview body) ])
            | TranscriptItem.ToolCall call ->
                add
                    "assistant"
                    (node
                        [ "type", text "tool_use"
                          "id", text call.providerCallId
                          "name", text call.name
                          "input", JsonNode.Parse(ExactText.value call.arguments) ])
            | TranscriptItem.ToolResult(id, body) ->
                add
                    "user"
                    (node
                        [ "type", text "tool_result"
                          "tool_use_id", text id
                          "content", ProviderMedia.value configuration request.imageDetailPolicy resolve None body ]))

        continuity request.conversation.Length
        let cache () = node [ "type", text "ephemeral" ]

        match prefix["system"] with
        | :? JsonArray as system -> (nonNull system[0])["cache_control"] <- cache ()
        | _ -> ()

        let cacheable (block: JsonNode) =
            match (nonNull block["type"]).GetValue<string>() with
            | "thinking"
            | "redacted_thinking" -> false
            | "text" -> not (String.IsNullOrEmpty((nonNull block["text"]).GetValue<string>()))
            | _ -> true

        messages
        |> Seq.collect (fun message -> (nonNull ((nonNull message)["content"])).AsArray())
        |> Seq.map nonNull
        |> Seq.tryFindBack cacheable
        |> Option.iter (fun block -> block["cache_control"] <- cache ())

        prefix["model"] <- text configuration.model
        prefix["max_tokens"] <- number configuration.maxOutputTokens
        prefix["messages"] <- messages
        prefix["stream"] <- boolean true

        configuration.reasoningEffort
        |> Option.iter (fun effort -> prefix["output_config"] <- node [ "effort", text effort ])

        prefix.ToJsonString()

    let usage root =
        match optionalObject root "usage" with
        | None -> ModelUsage.unknown
        | Some value ->
            let cached = count value "cache_read_input_tokens"
            let created = count value "cache_creation_input_tokens"

            { inputTokens =
                count value "input_tokens"
                |> Option.map (fun input ->
                    try
                        Checked.(+)
                            (Checked.(+) input (Option.defaultValue 0L cached))
                            (Option.defaultValue 0L created)
                    with :? OverflowException ->
                        raise (JsonValue.InvalidJson "Messages input token count exceeds Int64."))
              outputTokens = count value "output_tokens"
              cacheReadTokens = cached
              cacheWriteTokens = created }

    /// A non-streaming reply arrives as one complete message object.
    let isComplete (value: JsonElement) =
        optionalString value "type" = Some "message"

    let decode limits configuration request (root: JsonElement) =
        ProviderErrors.checkResponseError root
        let result = ResizeArray<ModelItem>()
        let summaries = ResizeArray<string>()
        let continuity = JsonArray()

        for item in requiredField root "content" |> items do
            try
                match stringField item "type" with
                | "text" -> result.Add(ModelItem.Text(content limits (stringField item "text")))
                | "tool_use" ->
                    let arguments = (requiredField item "input").GetRawText()
                    parse arguments |> ignore

                    result.Add(
                        ModelItem.ToolCall
                            { providerCallId = stringField item "id"
                              name = stringField item "name"
                              arguments =
                                ExactText.tryCreate limits.maxInlineUtf8Bytes arguments
                                |> Result.mapError _.Message
                                |> require }
                    )
                | "thinking"
                | "redacted_thinking" as kind ->
                    if kind = "thinking" then
                        summaries.Add(stringField item "thinking")

                    continuity.Add(
                        node
                            [ "offset", number (int64 result.Count)
                              "item", JsonSerializer.SerializeToNode item ]
                    )
                | _ -> result.Add(ModelItem.Invalid "Unsupported or incomplete Messages content block.")
            with JsonValue.InvalidJson detail ->
                result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))

        let stop =
            match stringField root "stop_reason" with
            | "end_turn"
            | "stop_sequence"
            | "refusal" -> StopReason.Natural
            | "tool_use" -> StopReason.ToolUse
            | "model_context_window_exceeded" -> StopReason.ContextLimit
            | "max_tokens" -> StopReason.OutputLimit
            | "pause_turn" -> raise (JsonValue.InvalidJson "Messages server-tool continuation is not supported.")
            | _ -> raise (JsonValue.InvalidJson "Unsupported Messages stop reason.")

        let response =
            { items = Seq.toList result
              envelope = None
              visibleReasoning = visibleReasoning summaries
              stopReason = stop
              usage = usage root }

        if continuity.Count = 0 then
            response
        else
            let prefixDigest = requestPrefix request |> _.ToJsonString() |> digest
            let _, prior = thinkingHistory configuration request prefixDigest
            (nonNull continuity[0])["prefix"] <- text prefixDigest
            (nonNull continuity[0])["prior"] <- text prior
            withEnvelope limits configuration request (continuity.ToJsonString()) response

    type private Block =
        { value: JsonObject
          arguments: StringBuilder
          fragments: Dictionary<string, StringBuilder>
          mutable closed: bool }

    type Stream(limits, configuration, request, context: OperationContext) =
        let blocks = SortedDictionary<int, Block>()
        let mutable message: JsonObject option = None
        let mutable terminal = false

        let current () =
            message
            |> Option.defaultWith (fun () -> raise (JsonValue.InvalidJson "Messages stream has not started."))

        member _.Receive raw =
            let event = parse raw
            ProviderErrors.checkResponseError event
            let eventType = stringField event "type"

            match eventType with
            | "message_start" ->
                if message.IsSome then
                    raise (JsonValue.InvalidJson "Duplicate message_start.")

                message <- Some(requiredField event "message" |> objectNode)
            | "content_block_start" ->
                current () |> ignore
                let index = requiredField event "index" |> asInt32

                if index < 0 || blocks.ContainsKey index then
                    raise (JsonValue.InvalidJson "Invalid content block index.")

                let value = requiredField event "content_block" |> asObject
                stringField value "type" |> ignore

                blocks[index] <-
                    { value = objectNode value
                      arguments = StringBuilder()
                      fragments = Dictionary<string, StringBuilder>()
                      closed = false }
            | "content_block_delta" ->
                let block =
                    match blocks.TryGetValue(requiredField event "index" |> asInt32) with
                    | true, block when not block.closed -> block
                    | _ -> raise (JsonValue.InvalidJson "Delta does not name an open content block.")

                let delta = requiredField event "delta" |> asObject

                let append (name: string) (value: string) =
                    let builder =
                        match block.fragments.TryGetValue name with
                        | true, builder -> builder
                        | _ ->
                            let prior =
                                match block.value[name] with
                                | null -> ""
                                | nodeValue -> JsonSerializer.SerializeToElement nodeValue |> asString

                            let builder = StringBuilder prior
                            block.fragments[name] <- builder
                            builder

                    builder.Append value |> ignore

                match stringField delta "type" with
                | "text_delta" ->
                    let value = stringField delta "text"
                    append "text" value

                    context.stream
                        { session = context.session
                          turn = context.callId
                          reasoning = false
                          text = value }
                | "thinking_delta" ->
                    let value = stringField delta "thinking"
                    append "thinking" value

                    context.stream
                        { session = context.session
                          turn = context.callId
                          reasoning = true
                          text = value }
                | "signature_delta" -> append "signature" (stringField delta "signature")
                | "input_json_delta" -> block.arguments.Append(stringField delta "partial_json") |> ignore
                | _ -> ()
            | "content_block_stop" ->
                let block =
                    match blocks.TryGetValue(requiredField event "index" |> asInt32) with
                    | true, block when not block.closed -> block
                    | _ -> raise (JsonValue.InvalidJson "Stop does not name an open content block.")

                if block.arguments.Length > 0 then
                    match MachineJson.parseObject "tool arguments" (block.arguments.ToString()) with
                    | Ok parsed -> block.value["input"] <- JsonSerializer.SerializeToNode parsed
                    | Error _ -> block.value["type"] <- text "invalid"

                block.closed <- true
            | "message_delta" ->
                let root = current ()

                for property in (requiredField event "delta" |> asObject).EnumerateObject() do
                    root[property.Name] <- JsonSerializer.SerializeToNode property.Value

                match optionalObject event "usage" with
                | Some usageValue ->
                    let saved =
                        match root["usage"] with
                        | null ->
                            let value = JsonObject()
                            root["usage"] <- value
                            value
                        | :? JsonObject as value -> value
                        | _ -> raise (JsonValue.InvalidJson "Expected a usage object.")

                    for property in usageValue.EnumerateObject() do
                        saved[property.Name] <- JsonSerializer.SerializeToNode property.Value
                | None -> ()
            | "message_stop" -> terminal <- true
            | "error" -> raise (JsonValue.InvalidJson "Messages provider returned an error event.")
            | _ -> ()

            match message with
            | Some root when eventType = "message_start" || eventType = "message_delta" ->
                use document = JsonDocument.Parse(root.ToJsonString())
                context.observeUsage (usage document.RootElement)
            | _ -> ()

            not terminal

        member _.Finish() =
            if not terminal then
                raise (JsonValue.InvalidJson "Messages stream ended before message_stop.")

            let root = current ()
            let lastBlock = blocks.Values |> Seq.tryLast

            let atLimit =
                root["stop_reason"]
                |> Option.ofObj
                |> Option.exists (fun reason ->
                    let raw = reason.ToJsonString()
                    raw = "\"max_tokens\"" || raw = "\"model_context_window_exceeded\"")

            root["content"] <-
                blocks.Values
                |> Seq.map (fun block ->
                    for fragment in block.fragments do
                        block.value[fragment.Key] <- text (fragment.Value.ToString())

                    let kind = (nonNull block.value["type"]).GetValue<string>()

                    let truncatedPlaceholder =
                        kind = "tool_use"
                        && block.arguments.Length = 0
                        && (lastBlock |> Option.exists (fun last -> Object.ReferenceEquals(block, last)))
                        && atLimit

                    if truncatedPlaceholder || (not block.closed && kind <> "text") then
                        node [ "type", text "invalid" ] :> JsonNode
                    else
                        block.value :> JsonNode)
                |> array

            use document = JsonDocument.Parse(root.ToJsonString())
            decode limits configuration request document.RootElement
