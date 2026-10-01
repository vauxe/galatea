namespace Galatea.App

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime
open ProviderJson

module internal ChatCodec =
    let render (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let messages = JsonArray()
        messages.Add(node [ "role", text "system"; "content", text (Content.preview request.prefix) ])
        let mutable assistant: JsonObject option = None
        let images = ResizeArray<JsonObject>()

        let flushImages () =
            for image in images do
                messages.Add image

            images.Clear()

        let beginAssistant index =
            match assistant with
            | Some value -> value
            | None ->
                let value = node [ "role", text "assistant"; "content", text "" ]

                for envelope in request.envelopes |> List.filter (reusable configuration request) do
                    if envelope.startIndex = index then
                        let saved = parse (ExactText.value envelope.content)
                        let field = stringField saved "field"

                        if configuration.capabilities.reasoningField = Some field then
                            value[field] <- text (stringField saved "value")

                messages.Add value
                assistant <- Some value
                value

        request.conversation
        |> List.iteri (fun index item ->
            match item with
            | TranscriptItem.ToolResult _ -> ()
            | _ -> flushImages ()

            match item with
            | TranscriptItem.AssistantText body ->
                let message = beginAssistant index
                let previous = (nonNull message["content"]).GetValue<string>()
                message["content"] <- text (previous + Content.preview body)
            | TranscriptItem.ToolCall call ->
                let message = beginAssistant index

                let calls =
                    match message["tool_calls"] with
                    | :? JsonArray as calls -> calls
                    | _ ->
                        let calls = JsonArray() in
                        message["tool_calls"] <- calls
                        calls

                calls.Add(
                    node
                        [ "id", text call.providerCallId
                          "type", text "function"
                          "function",
                          node [ "name", text call.name; "arguments", text (ExactText.value call.arguments) ] ]
                )
            | TranscriptItem.ToolResult(id, body) ->
                assistant <- None

                messages.Add(
                    node
                        [ "role", text "tool"
                          "tool_call_id", text id
                          "content", text (Content.preview body) ]
                )

                if ProviderMedia.hasMedia body then
                    let imageBlocks =
                        ProviderMedia.blocks "chat" resolve (Some("Images from tool call " + id + ":")) body
                        |> List.map (fun value -> value :> JsonNode)
                        |> array

                    images.Add(node [ "role", text "user"; "content", imageBlocks ])
            | TranscriptItem.Input(source, body) ->
                assistant <- None

                messages.Add(
                    node
                        [ "role", text "user"
                          "content", ProviderMedia.value "chat" resolve (Some source) body ]
                ))

        flushImages ()

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = JsonNode.Parse(ExactText.value tool.inputSchema)
                let strict = configuration.capabilities.strictSchema && supportsStrict schema

                let definition =
                    node
                        [ "name", text tool.name
                          "description", text tool.description
                          "parameters", schema ]

                if strict then
                    definition["strict"] <- boolean true

                node [ "type", text "function"; "function", definition ] :> JsonNode)
            |> array

        let root =
            node
                [ "model", text configuration.model
                  "messages", messages
                  "tools", tools
                  "max_tokens", number configuration.maxOutputTokens
                  "stream", boolean true
                  "stream_options", node [ "include_usage", boolean true ] ]

        if configuration.capabilities.parallelTools then
            root["parallel_tool_calls"] <- boolean true

        configuration.reasoningEffort
        |> Option.iter (fun effort -> root["reasoning_effort"] <- text effort)

        root.ToJsonString()

    let usage root =
        match field root "usage" with
        | None -> ModelUsage.unknown
        | Some value ->
            { inputTokens = count value "prompt_tokens"
              outputTokens = count value "completion_tokens"
              cacheReadTokens =
                field value "prompt_tokens_details"
                |> Option.bind (fun details -> count details "cached_tokens")
              cacheWriteTokens = None }

    let decode limits configuration request (root: JsonElement) =
        ProviderHttp.checkResponseError root

        let choice =
            root.GetProperty("choices")
            |> items
            |> List.tryHead
            |> Option.defaultWith (fun () -> raise (InvalidResponse "Chat response has no choice."))

        let message = choice.GetProperty("message")
        let result = ResizeArray<ModelItem>()

        optionalString message "content"
        |> Option.iter (fun value ->
            if value <> "" then
                result.Add(ModelItem.Text(content limits value)))

        optionalString message "refusal"
        |> Option.iter (fun value -> result.Add(ModelItem.Text(content limits value)))

        for call in field message "tool_calls" |> Option.map items |> Option.defaultValue [] do
            try
                if stringField call "type" <> "function" then
                    raise (InvalidResponse "Unsupported Chat tool type.")

                let definition = call.GetProperty("function")
                let arguments = stringField definition "arguments"
                parse arguments |> ignore

                result.Add(
                    ModelItem.ToolCall
                        { providerCallId = stringField call "id"
                          name = stringField definition "name"
                          arguments = ExactText.tryCreate limits.maxInlineUtf8Bytes arguments |> require }
                )
            with
            | InvalidResponse detail -> result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))
            | :? Collections.Generic.KeyNotFoundException -> result.Add(ModelItem.Invalid "Incomplete Chat tool call.")

        let stop =
            match stringField choice "finish_reason" with
            | "stop"
            | "content_filter" -> StopReason.Natural
            | "tool_calls" -> StopReason.ToolUse
            | "length" -> StopReason.OutputLimit
            | _ -> raise (InvalidResponse "Unsupported Chat stop reason.")

        let reasoningValue name =
            try
                optionalString message name
            with InvalidResponse detail ->
                result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))
                None

        let replay =
            configuration.capabilities.reasoningField
            |> Option.bind (fun name -> reasoningValue name |> Option.map (fun value -> name, value))

        let summary =
            match configuration.capabilities.reasoningSummary with
            | Some name when configuration.capabilities.reasoningField = Some name -> replay |> Option.map snd
            | Some name -> reasoningValue name
            | None -> None

        let response =
            { items = Seq.toList result
              envelope = None
              visibleReasoning = summary |> Option.toList |> visibleReasoning
              stopReason = stop
              usage = usage root }

        replay
        |> Option.map (fun (name, value) ->
            withEnvelope
                limits
                configuration
                request
                ((node [ "field", text name; "value", text value ]).ToJsonString())
                response)
        |> Option.defaultValue response

    type private ToolParts =
        { id: StringBuilder
          name: StringBuilder
          arguments: StringBuilder }

    type Stream(limits, configuration, request, context: AttemptContext) =
        let visible = StringBuilder()
        let reasoning = StringBuilder()
        let summary = StringBuilder()
        let calls = Collections.Generic.SortedDictionary<int, ToolParts>()
        let mutable stop = None
        let mutable observed = ModelUsage.unknown
        let mutable usageNode: JsonNode | null = null

        member _.Receive raw =
            if raw = "[DONE]" then
                false
            else
                let event = parse raw
                ProviderHttp.checkResponseError event

                match field event "usage" with
                | Some value when value.ValueKind = JsonValueKind.Object ->
                    observed <- ModelUsage.merge observed (usage event)
                    usageNode <- JsonNode.Parse(value.GetRawText())
                    context.observeUsage observed
                | _ -> ()

                for choice in field event "choices" |> Option.map items |> Option.defaultValue [] do
                    if choice.GetProperty("index").GetInt32() = 0 then
                        optionalString choice "finish_reason"
                        |> Option.iter (fun reason -> stop <- Some reason)

                        match field choice "delta" with
                        | None -> ()
                        | Some delta ->
                            let emit isReasoning value =
                                context.stream
                                    { session = context.session
                                      turn = context.callId
                                      attempt = context.attemptId
                                      reasoning = isReasoning
                                      text = value }

                            optionalString delta "content"
                            |> Option.iter (fun value ->
                                visible.Append value |> ignore
                                emit false value)

                            configuration.capabilities.reasoningSummary
                            |> Option.bind (optionalString delta)
                            |> Option.iter (fun value ->
                                summary.Append value |> ignore
                                emit true value)

                            configuration.capabilities.reasoningField
                            |> Option.bind (optionalString delta)
                            |> Option.iter (fun value -> reasoning.Append value |> ignore)

                            for item in field delta "tool_calls" |> Option.map items |> Option.defaultValue [] do
                                let index = item.GetProperty("index").GetInt32()

                                if index < 0 then
                                    raise (InvalidResponse "Invalid Chat tool index.")

                                let parts =
                                    match calls.TryGetValue index with
                                    | true, parts -> parts
                                    | _ ->
                                        let parts =
                                            { id = StringBuilder()
                                              name = StringBuilder()
                                              arguments = StringBuilder() } in

                                        calls[index] <- parts
                                        parts

                                optionalString item "id"
                                |> Option.iter (fun value -> parts.id.Append value |> ignore)

                                match field item "function" with
                                | Some value ->
                                    optionalString value "name"
                                    |> Option.iter (fun value -> parts.name.Append value |> ignore)

                                    optionalString value "arguments"
                                    |> Option.iter (fun value -> parts.arguments.Append value |> ignore)
                                | None -> ()

                true

        member _.Finish() =
            let stop =
                stop
                |> Option.defaultWith (fun () -> raise (InvalidResponse "Chat stream ended without a finish reason."))

            let tools =
                calls.Values
                |> Seq.map (fun parts ->
                    node
                        [ "id", text (parts.id.ToString())
                          "type", text "function"
                          "function",
                          node
                              [ "name", text (parts.name.ToString())
                                "arguments", text (parts.arguments.ToString()) ] ]
                    :> JsonNode)
                |> array

            let message =
                node
                    [ "role", text "assistant"
                      "content", text (visible.ToString())
                      "tool_calls", tools ]

            configuration.capabilities.reasoningField
            |> Option.iter (fun field -> message[field] <- text (reasoning.ToString()))

            configuration.capabilities.reasoningSummary
            |> Option.iter (fun field -> message[field] <- text (summary.ToString()))

            let root =
                node
                    [ "choices", array [ node [ "message", message; "finish_reason", text stop ] ]
                      "usage", usageNode ]

            use document = JsonDocument.Parse(root.ToJsonString())

            { decode limits configuration request document.RootElement with
                usage = observed }
