namespace Galatea.App

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime
open JsonValue
open ProviderJson

module internal ChatCodec =
    let private toolCalls value =
        field value "tool_calls"
        |> Option.filter (fun value -> value.ValueKind <> JsonValueKind.Null)
        |> Option.map items
        |> Option.defaultValue []

    let private renderMessages (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let messages = JsonArray()
        let deepSeek = configuration.kind = ProviderKind.DeepSeekChat

        messages.Add(
            node
                [ "role", text (if deepSeek then "system" else "developer")
                  "content", text (Content.preview request.prefix) ]
        )

        let replay =
            if deepSeek then
                reasoningReplay configuration request
            else
                reusable configuration request

        let reasoning =
            request.envelopes
            |> List.filter replay
            |> List.choose (fun envelope ->
                let saved = parse (ExactText.value envelope.content)
                let name = stringField saved "field"

                if configuration.capabilities.reasoningField = Some name then
                    Some(envelope.startIndex, (name, stringField saved "value"))
                else
                    None)
            |> List.groupBy fst
            |> List.map (fun (index, entries) -> index, List.map snd entries)
            |> Map.ofList

        let mutable assistant: JsonObject option = None
        let images = ResizeArray<JsonObject>()

        let flushImages () =
            for image in images do
                messages.Add image

            images.Clear()

        let beginAssistant () =
            match assistant with
            | Some value -> value
            | None ->
                let value = node [ "role", text "assistant"; "content", text "" ]

                messages.Add value
                assistant <- Some value
                value

        let continuity index =
            reasoning
            |> Map.tryFind index
            |> Option.defaultValue []
            |> List.iter (fun (name, saved) ->
                assistant <- None
                let message = beginAssistant ()
                message[name] <- text saved)

        request.conversation
        |> List.iteri (fun index item ->
            match item with
            | TranscriptItem.ToolResult _ -> ()
            | _ -> flushImages ()

            continuity index

            match item with
            | TranscriptItem.AssistantText body ->
                let message = beginAssistant ()
                let previous = (nonNull message["content"]).GetValue<string>()
                message["content"] <- text (previous + Content.preview body)
            | TranscriptItem.ToolCall call ->
                let message = beginAssistant ()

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
                        ProviderMedia.blocks
                            configuration
                            request.imageDetailPolicy
                            resolve
                            (Some("Images from tool call " + id + ":"))
                            body
                        |> List.map (fun value -> value :> JsonNode)
                        |> array

                    images.Add(node [ "role", text "user"; "content", imageBlocks ])
            | TranscriptItem.Input(source, body) ->
                assistant <- None

                messages.Add(
                    node
                        [ "role", text "user"
                          "content",
                          ProviderMedia.value configuration request.imageDetailPolicy resolve (Some source) body ]
                ))

        flushImages ()
        continuity request.conversation.Length

        messages

    let render (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let deepSeek = configuration.kind = ProviderKind.DeepSeekChat
        let messages = renderMessages configuration resolve request

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = JsonNode.Parse(ExactText.value tool.inputSchema)

                let strict =
                    configuration.capabilities.strictSchema
                    && supportsStrict ProviderDialect.Chat schema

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
                  (if deepSeek then "max_tokens" else "max_completion_tokens"), number configuration.maxOutputTokens
                  "stream", boolean true
                  "stream_options", node [ "include_usage", boolean true ] ]

        if tools.Count > 0 then
            root["tools"] <- tools

            if not deepSeek then
                root["parallel_tool_calls"] <- boolean configuration.capabilities.parallelTools

        match configuration.reasoningEffort with
        | Some "none" when deepSeek -> root["thinking"] <- node [ "type", text "disabled" ]
        | Some effort -> root["reasoning_effort"] <- text effort
        | None -> ()

        root.ToJsonString()

    let usage root =
        match optionalObject root "usage" with
        | None -> ModelUsage.unknown
        | Some value ->
            { inputTokens = count value "prompt_tokens"
              outputTokens = count value "completion_tokens"
              cacheReadTokens =
                optionalObject value "prompt_tokens_details"
                |> Option.bind (fun details -> count details "cached_tokens")
              cacheWriteTokens =
                optionalObject value "prompt_tokens_details"
                |> Option.bind (fun details -> count details "cache_write_tokens") }

    /// A non-streaming reply arrives as one complete chat.completion object.
    let isComplete (value: JsonElement) =
        (field value "choices").IsSome
        && optionalString value "object" = Some "chat.completion"

    let decode limits configuration request (root: JsonElement) =
        ProviderErrors.checkResponseError root

        let choice =
            requiredField root "choices"
            |> items
            |> List.tryHead
            |> Option.defaultWith (fun () -> raise (JsonValue.InvalidJson "Chat response has no choice."))

        let message = requiredField choice "message" |> asObject
        let result = ResizeArray<ModelItem>()

        optionalString message "content"
        |> Option.iter (fun value ->
            if value <> "" then
                result.Add(ModelItem.Text(content limits value)))

        optionalString message "refusal"
        |> Option.iter (fun value -> result.Add(ModelItem.Text(content limits value)))

        for call in toolCalls message do
            try
                if stringField call "type" <> "function" then
                    raise (JsonValue.InvalidJson "Unsupported Chat tool type.")

                let definition = requiredField call "function" |> asObject
                let arguments = stringField definition "arguments"
                parse arguments |> ignore

                result.Add(
                    ModelItem.ToolCall
                        { providerCallId = stringField call "id"
                          name = stringField definition "name"
                          arguments =
                            ExactText.tryCreate limits.maxInlineUtf8Bytes arguments
                            |> Result.mapError _.Message
                            |> require }
                )
            with JsonValue.InvalidJson detail ->
                result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))

        let stop =
            match stringField choice "finish_reason" with
            | "stop"
            | "content_filter" -> StopReason.Natural
            | "tool_calls" -> StopReason.ToolUse
            | "length" -> StopReason.OutputLimit
            | _ -> raise (JsonValue.InvalidJson "Unsupported Chat stop reason.")

        let reasoningValue name =
            try
                optionalString message name
            with JsonValue.InvalidJson detail ->
                result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))
                None

        let replay =
            configuration.capabilities.reasoningField
            |> Option.bind (fun name -> reasoningValue name |> Option.map (fun value -> name, value))

        let summary =
            match configuration.capabilities.reasoningSummary.chatField with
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
          arguments: StringBuilder
          mutable supported: bool }

    type Stream(limits, configuration, request, context: OperationContext) =
        let visible = StringBuilder()
        let refusal = StringBuilder()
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

                match optionalObject event "usage" with
                | Some value ->
                    observed <- ModelUsage.merge observed (usage event)
                    usageNode <- JsonSerializer.SerializeToNode value
                    context.observeUsage observed
                | _ -> ()

                ProviderErrors.checkResponseError event

                for choice in
                    field event "choices"
                    |> Option.filter (fun value -> value.ValueKind <> JsonValueKind.Null)
                    |> Option.map items
                    |> Option.defaultValue [] do
                    if (requiredField choice "index" |> asInt32) = 0 then
                        if stop.IsSome then
                            raise (JsonValue.InvalidJson "Chat choice continued after its finish reason.")

                        optionalString choice "finish_reason"
                        |> Option.iter (fun reason -> stop <- Some reason)

                        match optionalObject choice "delta" with
                        | None -> ()
                        | Some delta ->
                            let emit isReasoning value =
                                context.stream
                                    { session = context.session
                                      turn = context.callId

                                      reasoning = isReasoning
                                      text = value }

                            optionalString delta "content"
                            |> Option.iter (fun value ->
                                visible.Append value |> ignore
                                emit false value)

                            optionalString delta "refusal"
                            |> Option.iter (fun value ->
                                refusal.Append value |> ignore
                                emit false value)

                            configuration.capabilities.reasoningSummary.chatField
                            |> Option.bind (optionalString delta)
                            |> Option.iter (fun value ->
                                summary.Append value |> ignore
                                emit true value)

                            configuration.capabilities.reasoningField
                            |> Option.bind (optionalString delta)
                            |> Option.iter (fun value -> reasoning.Append value |> ignore)

                            for item in toolCalls delta do
                                let index = requiredField item "index" |> asInt32

                                if index < 0 then
                                    raise (JsonValue.InvalidJson "Invalid Chat tool index.")

                                let parts =
                                    match calls.TryGetValue index with
                                    | true, parts -> parts
                                    | _ ->
                                        let parts =
                                            { id = StringBuilder()
                                              name = StringBuilder()
                                              arguments = StringBuilder()
                                              supported = true } in

                                        calls[index] <- parts
                                        parts

                                parts.supported <-
                                    parts.supported
                                    && (optionalString item "type" |> Option.forall ((=) "function"))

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
                |> Option.defaultWith (fun () ->
                    raise (JsonValue.InvalidJson "Chat stream ended without a finish reason."))

            let tools =
                calls.Values
                |> Seq.map (fun parts ->
                    node
                        [ "id", text (parts.id.ToString())
                          "type", text (if parts.supported then "function" else "invalid")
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

            if refusal.Length > 0 then
                message["refusal"] <- text (refusal.ToString())

            configuration.capabilities.reasoningField
            |> Option.iter (fun field -> message[field] <- text (reasoning.ToString()))

            configuration.capabilities.reasoningSummary.chatField
            |> Option.iter (fun field -> message[field] <- text (summary.ToString()))

            let root =
                node
                    [ "choices", array [ node [ "message", message; "finish_reason", text stop ] ]
                      "usage", usageNode ]

            use document = JsonDocument.Parse(root.ToJsonString())

            { decode limits configuration request document.RootElement with
                usage = observed }
