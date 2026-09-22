namespace Galatea.App

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime
open ProviderJson

module internal MessagesCodec =
    let render (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let messages = JsonArray()
        let mutable previousRole = ""
        let mutable blocks = JsonArray()

        let add role block =
            if role <> previousRole then
                blocks <- JsonArray()
                messages.Add(node [ "role", text role; "content", blocks ])
                previousRole <- role

            blocks.Add(block: JsonNode)

        let continuity index =
            for envelope in request.envelopes |> List.filter (reusable configuration request) do
                use document = JsonDocument.Parse(ExactText.value envelope.content)

                for entry in document.RootElement.EnumerateArray() do
                    if envelope.at + entry.GetProperty("offset").GetInt32() = index then
                        add "assistant" (JsonNode.Parse(entry.GetProperty("item").GetRawText()) |> nonNull)

        request.conversation
        |> List.iteri (fun index item ->
            continuity index

            match item with
            | TranscriptItem.UserInput(source, body) ->
                if ProviderMedia.hasMedia body then
                    for block in ProviderMedia.blocks "messages" resolve (Some(sourceHeader source)) body do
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
                          "content", ProviderMedia.value "messages" resolve None body ]))

        continuity request.conversation.Length
        let cache () = node [ "type", text "ephemeral" ]

        if blocks.Count > 0 then
            (nonNull blocks[blocks.Count - 1])["cache_control"] <- cache ()

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = JsonNode.Parse(ExactText.value tool.inputSchema)
                let strict = configuration.capabilities.strictSchema && supportsStrict schema

                let tool =
                    node
                        [ "name", text tool.name
                          "description", text tool.description
                          "input_schema", schema ]

                if strict then
                    tool["strict"] <- boolean true

                tool :> JsonNode)
            |> array

        let prefix =
            node
                [ "type", text "text"
                  "text", text (Content.preview request.prefix)
                  "cache_control", cache () ]

        let root =
            node
                [ "model", text configuration.model
                  "max_tokens", number configuration.maxOutputTokens
                  "system", array [ prefix ]
                  "messages", messages
                  "tools", tools
                  "stream", boolean true ]

        if not configuration.capabilities.parallelTools then
            root["tool_choice"] <- node [ "type", text "auto"; "disable_parallel_tool_use", boolean true ]

        if configuration.capabilities.reasoningReplay <> ReasoningReplay.None then
            let thinking = node [ "type", text "adaptive" ]

            configuration.capabilities.reasoningSummary
            |> Option.iter (fun _ -> thinking["display"] <- text "summarized")

            root["thinking"] <- thinking

        configuration.reasoningEffort
        |> Option.iter (fun effort -> root["output_config"] <- node [ "effort", text effort ])

        root.ToJsonString()

    let usage root =
        match field root "usage" with
        | None -> ModelUsage.unknown
        | Some value ->
            let cached = count value "cache_read_input_tokens"
            let created = count value "cache_creation_input_tokens"

            { inputTokens =
                count value "input_tokens"
                |> Option.map (fun input ->
                    Checked.(+) (Checked.(+) input (Option.defaultValue 0L cached)) (Option.defaultValue 0L created))
              outputTokens = count value "output_tokens"
              cacheReadTokens = cached
              cacheWriteTokens = created }

    let decode limits configuration request (root: JsonElement) =
        ProviderHttp.checkResponseError root
        let result = ResizeArray<ModelItem>()
        let continuity = JsonArray()

        for item in root.GetProperty("content") |> items do
            try
                match stringField item "type" with
                | "text" -> result.Add(ModelItem.Text(content limits (stringField item "text")))
                | "tool_use" ->
                    let arguments = item.GetProperty("input").GetRawText()
                    parse arguments |> ignore

                    result.Add(
                        ModelItem.ToolCall
                            { providerCallId = stringField item "id"
                              name = stringField item "name"
                              arguments = ExactText.tryCreate limits.maxInlineUtf8Bytes arguments |> require }
                    )
                | "thinking"
                | "redacted_thinking" ->
                    continuity.Add(
                        node
                            [ "offset", number (int64 result.Count)
                              "item", JsonNode.Parse(item.GetRawText()) ]
                    )
                | _ -> result.Add(ModelItem.Invalid "Unsupported or incomplete Messages content block.")
            with
            | InvalidResponse detail -> result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))
            | :? Collections.Generic.KeyNotFoundException ->
                result.Add(ModelItem.Invalid "Incomplete Messages content block.")

        let stop =
            match stringField root "stop_reason" with
            | "end_turn"
            | "stop_sequence"
            | "refusal" -> StopReason.Natural
            | "tool_use" -> StopReason.ToolUse
            | "model_context_window_exceeded" -> StopReason.ContextLimit
            | "max_tokens"
            | "pause_turn" -> StopReason.OutputLimit
            | _ -> raise (InvalidResponse "Unsupported Messages stop reason.")

        let calls =
            result
            |> Seq.choose (function
                | ModelItem.ToolCall call -> Some call.providerCallId
                | _ -> None)
            |> Seq.toList

        let safeEnvelope =
            not (
                result
                |> Seq.exists (function
                    | ModelItem.Invalid _ -> true
                    | _ -> false)
            )
            && calls.Length = (Set.ofList calls).Count

        { items = Seq.toList result
          envelope =
            if continuity.Count = 0 || not safeEnvelope then
                None
            else
                Some(envelope configuration request (continuity.ToJsonString()))
          stopReason = stop
          usage = usage root }

    type private Block =
        { value: JsonObject
          arguments: StringBuilder
          fragments: Collections.Generic.Dictionary<string, StringBuilder>
          mutable closed: bool }

    type Stream(limits, configuration, request, context: AttemptContext) =
        let blocks = Collections.Generic.SortedDictionary<int, Block>()
        let mutable message: JsonObject option = None
        let mutable terminal = false

        let current () =
            message
            |> Option.defaultWith (fun () -> raise (InvalidResponse "Messages stream has not started."))

        member _.Receive raw =
            let event = parse raw
            ProviderHttp.checkResponseError event

            match stringField event "type" with
            | "message_start" ->
                if message.IsSome then
                    raise (InvalidResponse "Duplicate message_start.")

                message <- Some((JsonNode.Parse(event.GetProperty("message").GetRawText()) |> nonNull).AsObject())
            | "content_block_start" ->
                current () |> ignore
                let index = event.GetProperty("index").GetInt32()

                if index < 0 || blocks.ContainsKey index then
                    raise (InvalidResponse "Invalid content block index.")

                blocks[index] <-
                    { value = (JsonNode.Parse(event.GetProperty("content_block").GetRawText()) |> nonNull).AsObject()
                      arguments = StringBuilder()
                      fragments = Collections.Generic.Dictionary<string, StringBuilder>()
                      closed = false }
            | "content_block_delta" ->
                let index = event.GetProperty("index").GetInt32()

                let block =
                    match blocks.TryGetValue index with
                    | true, block when not block.closed -> block
                    | _ -> raise (InvalidResponse "Delta does not name an open content block.")

                let delta = event.GetProperty("delta")

                let append (name: string) value =
                    let builder =
                        match block.fragments.TryGetValue name with
                        | true, builder -> builder
                        | _ ->
                            let prior =
                                match block.value[name] with
                                | null -> ""
                                | value -> value.GetValue<string>()

                            let builder = StringBuilder prior
                            block.fragments[name] <- builder
                            builder

                    builder.Append(value: string) |> ignore

                match stringField delta "type" with
                | "text_delta" ->
                    let value = stringField delta "text"
                    append "text" value

                    context.stream
                        { session = context.session
                          turn = context.callId
                          attempt = context.attemptId
                          reasoning = false
                          text = value }
                | "thinking_delta" ->
                    let value = stringField delta "thinking"
                    append "thinking" value

                    context.stream
                        { session = context.session
                          turn = context.callId
                          attempt = context.attemptId
                          reasoning = true
                          text = value }
                | "signature_delta" -> append "signature" (stringField delta "signature")
                | "input_json_delta" -> block.arguments.Append(stringField delta "partial_json") |> ignore
                | _ -> ()
            | "content_block_stop" ->
                let index = event.GetProperty("index").GetInt32()

                let block =
                    match blocks.TryGetValue index with
                    | true, block when not block.closed -> block
                    | _ -> raise (InvalidResponse "Stop does not name an open content block.")

                if block.arguments.Length > 0 then
                    match MachineJson.parseObject "tool arguments" (block.arguments.ToString()) with
                    | Ok parsed -> block.value["input"] <- JsonNode.Parse(parsed.GetRawText())
                    | Error _ -> block.value["type"] <- text "invalid"

                for fragment in block.fragments do
                    block.value[fragment.Key] <- text (fragment.Value.ToString())

                block.closed <- true
            | "message_delta" ->
                let root = current ()

                for property in event.GetProperty("delta").EnumerateObject() do
                    root[property.Name] <- JsonNode.Parse(property.Value.GetRawText())

                match field event "usage" with
                | Some usage ->
                    let saved =
                        match root["usage"] with
                        | null ->
                            let value = JsonObject() in
                            root["usage"] <- value
                            value
                        | value -> value.AsObject()

                    for property in usage.EnumerateObject() do
                        saved[property.Name] <- JsonNode.Parse(property.Value.GetRawText())
                | None -> ()
            | "message_stop" -> terminal <- true
            | "error" -> raise (InvalidResponse "Messages provider returned an error event.")
            | _ -> ()

            match message with
            | Some message when
                (stringField event "type" = "message_start"
                 || stringField event "type" = "message_delta")
                ->
                use document = JsonDocument.Parse(message.ToJsonString())
                context.observeUsage (usage document.RootElement)
            | _ -> ()

            not terminal

        member _.Finish() =
            if not terminal then
                raise (InvalidResponse "Messages stream ended before message_stop.")

            let root = current ()

            root["content"] <-
                blocks.Values
                |> Seq.map (fun block ->
                    for fragment in block.fragments do
                        block.value[fragment.Key] <- text (fragment.Value.ToString())

                    if not block.closed && (nonNull block.value["type"]).GetValue<string>() <> "text" then
                        node [ "type", text "invalid" ] :> JsonNode
                    else
                        block.value :> JsonNode)
                |> array

            use document = JsonDocument.Parse(root.ToJsonString())
            decode limits configuration request document.RootElement
