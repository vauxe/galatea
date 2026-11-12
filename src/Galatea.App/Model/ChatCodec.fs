namespace Galatea.App

open System.Collections.Generic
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

        let reasoning =
            if not deepSeek then
                Map.empty
            else
                let replay = reasoningReplay configuration request

                request.envelopes
                |> List.filter replay
                |> List.choose (fun envelope ->
                    let saved = parse (ExactText.value envelope.content)

                    if stringField saved "field" = "reasoning_content" then
                        Some(envelope.startIndex, stringField saved "value")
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
            |> List.iter (fun saved ->
                assistant <- None
                let message = beginAssistant ()
                message["reasoning_content"] <- text saved)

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
                        let calls = JsonArray()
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
                node
                    [ "type", text "function"
                      "function",
                      node
                          [ "name", text tool.name
                            "description", text tool.description
                            "parameters", JsonNode.Parse(ExactText.value tool.inputSchema) ] ]
                :> JsonNode)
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
                root["parallel_tool_calls"] <- boolean false

        match configuration.reasoningEffort with
        | Some "none" when deepSeek -> root["thinking"] <- node [ "type", text "disabled" ]
        | Some effort -> root["reasoning_effort"] <- text effort
        | None -> ()

        root.ToJsonString()

    let usage root =
        match optionalObject root "usage" with
        | None -> ModelUsage.unknown
        | Some value ->
            let details = optionalObject value "prompt_tokens_details"

            { inputTokens = count value "prompt_tokens"
              outputTokens = count value "completion_tokens"
              cacheReadTokens = details |> Option.bind (fun d -> count d "cached_tokens")
              cacheWriteTokens = details |> Option.bind (fun d -> count d "cache_write_tokens") }

    /// A non-streaming reply arrives as one complete chat.completion object.
    let isComplete (value: JsonElement) =
        (field value "choices").IsSome
        && optionalString value "object" = Some "chat.completion"

    let private decodeStop =
        function
        | "stop"
        | "content_filter" -> StopReason.Natural
        | "tool_calls" -> StopReason.ToolUse
        | "length" -> StopReason.OutputLimit
        | _ -> raise (JsonValue.InvalidJson "Unsupported Chat stop reason.")

    let private decodeToolCall limits makeCall =
        try
            let id, toolType, name, arguments = makeCall ()

            if toolType <> "function" then
                raise (JsonValue.InvalidJson "Unsupported Chat tool type.")

            parse arguments |> ignore

            ModelItem.ToolCall
                { providerCallId = id
                  name = name
                  arguments =
                    ExactText.tryCreate limits.maxInlineUtf8Bytes arguments
                    |> Result.mapError _.Message
                    |> require }
        with JsonValue.InvalidJson detail ->
            ModelItem.Invalid(UnicodeText.prefixScalars 300 detail)

    let private buildResponse limits (configuration: ProviderConfiguration) request items reasoning stop modelUsage =
        let response =
            { items = items
              envelope = None
              visibleReasoning = reasoning |> Option.toList |> visibleReasoning
              stopReason = stop
              usage = modelUsage }

        match reasoning with
        | Some value ->
            withEnvelope
                limits
                configuration
                request
                ((node [ "field", text "reasoning_content"; "value", text value ]).ToJsonString())
                response
        | None -> response

    let decode limits (configuration: ProviderConfiguration) request (root: JsonElement) =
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
            result.Add(
                decodeToolCall limits (fun () ->
                    let definition = requiredField call "function" |> asObject

                    stringField call "id",
                    stringField call "type",
                    stringField definition "name",
                    stringField definition "arguments")
            )

        let stop = decodeStop (stringField choice "finish_reason")

        let reasoning =
            if configuration.kind <> ProviderKind.DeepSeekChat then
                None
            else
                try
                    optionalString message "reasoning_content"
                with JsonValue.InvalidJson detail ->
                    result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))
                    None

        buildResponse limits configuration request (Seq.toList result) reasoning stop (usage root)

    type private ToolParts =
        { id: StringBuilder
          name: StringBuilder
          arguments: StringBuilder
          mutable supported: bool }

    type Stream(limits, configuration: ProviderConfiguration, request, context: OperationContext) =
        let deepSeek = configuration.kind = ProviderKind.DeepSeekChat
        let visible = StringBuilder()
        let refusal = StringBuilder()
        let reasoning = StringBuilder()
        let calls = SortedDictionary<int, ToolParts>()
        let mutable stop = None
        let mutable observed = ModelUsage.unknown

        member _.Receive raw =
            if raw = "[DONE]" then
                false
            else
                let event = parse raw

                if (optionalObject event "usage").IsSome then
                    observed <- ModelUsage.merge observed (usage event)
                    context.observeUsage observed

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

                            if deepSeek then
                                optionalString delta "reasoning_content"
                                |> Option.iter (fun value ->
                                    reasoning.Append value |> ignore
                                    emit true value)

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
                                              supported = true }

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
            let stopReason =
                stop
                |> Option.defaultWith (fun () ->
                    raise (JsonValue.InvalidJson "Chat stream ended without a finish reason."))
                |> decodeStop

            let result = ResizeArray<ModelItem>()

            if visible.Length > 0 then
                result.Add(ModelItem.Text(content limits (visible.ToString())))

            if refusal.Length > 0 then
                result.Add(ModelItem.Text(content limits (refusal.ToString())))

            for parts in calls.Values do
                result.Add(
                    decodeToolCall limits (fun () ->
                        parts.id.ToString(),
                        (if parts.supported then "function" else "invalid"),
                        parts.name.ToString(),
                        parts.arguments.ToString())
                )

            buildResponse
                limits
                configuration
                request
                (Seq.toList result)
                (if deepSeek then Some(reasoning.ToString()) else None)
                stopReason
                observed
