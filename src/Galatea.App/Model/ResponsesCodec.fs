namespace Galatea.App

open System
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime
open JsonValue
open ProviderJson

module internal ResponsesCodec =
    let private replayable (item: JsonElement) =
        item.ValueKind = JsonValueKind.Object
        && match field item "id" with
           | None -> true
           | Some id -> id.ValueKind = JsonValueKind.String || id.ValueKind = JsonValueKind.Null


    /// Only completed responses can establish a WebSocket continuation.
    let continuation (response: JsonElement) =
        if optionalString response "status" = Some "completed" then
            field response "id"
            |> Option.filter (fun id -> id.ValueKind = JsonValueKind.String)
            |> Option.map (fun id -> id.GetString() |> nonNull)
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.bind (fun id ->
                let output = requiredField response "output" |> items

                if List.forall replayable output then
                    Some(id, output |> List.map (fun item -> JsonSerializer.SerializeToNode item |> nonNull))
                else
                    None)
        else
            None

    let private renderTranscript (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let transcript = JsonArray()
        let replayReasoning = reasoningReplay configuration request
        let replayOptional = reusable configuration request
        let length = request.conversation.Length

        let envelopes =
            request.envelopes
            |> List.filter (fun saved ->
                saved.dialect = dialect configuration
                && saved.startIndex <= length
                && (saved.model = configuration.model || replayOptional saved))

        let native =
            envelopes
            |> List.collect (fun envelope ->
                use document = JsonDocument.Parse(ExactText.value envelope.content)

                document.RootElement.EnumerateArray()
                |> Seq.filter (fun entry ->
                    replayable (entry.GetProperty("item"))
                    && (stringField (entry.GetProperty("item")) "type" <> "reasoning"
                        || replayReasoning envelope))
                |> Seq.map (fun entry ->
                    envelope.startIndex + entry.GetProperty("offset").GetInt32(),
                    (entry.GetProperty("item").Clone(), int (count entry "length" |> Option.defaultValue 0L)))
                |> Seq.toList)
            |> List.groupBy fst
            |> List.map (fun (index, entries) -> index, List.map snd entries)
            |> Map.ofList

        // Native messages replace the neutral spans they produced. Reasoning
        // inserts at a boundary without consuming a neutral item.
        let continuity index =
            native
            |> Map.tryFind index
            |> Option.defaultValue []
            |> List.sumBy (fun (saved, length) ->
                let item = JsonSerializer.SerializeToNode saved |> nonNull

                transcript.Add item
                length)

        let mutable replacedUntil = 0

        request.conversation
        |> List.iteri (fun index item ->
            if index >= replacedUntil then
                let length = continuity index

                if length > 0 then
                    replacedUntil <- index + length
                else
                    let rendered =
                        match item with
                        | TranscriptItem.Input(source, body) ->
                            node
                                [ "role", text "user"
                                  "content",
                                  ProviderMedia.value
                                      configuration
                                      request.imageDetailPolicy
                                      resolve
                                      (Some source)
                                      body ]
                        | TranscriptItem.AssistantText body ->
                            node [ "role", text "assistant"; "content", text (Content.preview body) ]
                        | TranscriptItem.ToolCall call ->
                            node
                                [ "type", text "function_call"
                                  if ProviderKind.isSubscription configuration.kind then
                                      "namespace", text "functions"
                                  "call_id", text call.providerCallId
                                  "name", text call.name
                                  "arguments", text (ExactText.value call.arguments) ]
                        | TranscriptItem.ToolResult(id, body) ->
                            node
                                [ "type", text "function_call_output"
                                  "call_id", text id
                                  "output",
                                  ProviderMedia.value configuration request.imageDetailPolicy resolve None body ]

                    transcript.Add rendered)

        continuity request.conversation.Length |> ignore

        transcript

    let render (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let deepSeek = configuration.kind = ProviderKind.DeepSeekResponses
        let transcript = renderTranscript configuration resolve request

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = JsonNode.Parse(ExactText.value tool.inputSchema)

                let strict =
                    configuration.capabilities.strictSchema
                    && supportsStrict ProviderDialect.Responses schema

                node
                    [ "type", text "function"
                      "name", text tool.name
                      "description", text tool.description
                      "parameters", schema
                      "strict", boolean strict ]
                :> JsonNode)
            |> array

        let subscription = ProviderKind.isSubscription configuration.kind
        let session = SessionId.toText request.session
        // The API limits cache keys to 64 characters; derived Session IDs are longer.
        let cacheKey = digest session

        let root =
            node
                [ "model", text configuration.model
                  "input", transcript
                  "stream", boolean true
                  "tool_choice", text "auto" ]

        if not deepSeek then
            root["store"] <- boolean false
            root["parallel_tool_calls"] <- boolean configuration.capabilities.parallelTools
            root["prompt_cache_key"] <- text cacheKey

        let instructions = Content.preview request.prefix

        let prefixId kind value =
            text (kind + "_" + digest (Canonical.encodeFields [ session; value ]))

        let mutable prefixLength = 0

        if subscription then
            if tools.Count > 0 then
                let declarations =
                    array
                        [ node
                              [ "type", text "namespace"
                                "name", text "functions"
                                "description", text ""
                                "tools", tools ] ]

                transcript.Insert(
                    0,
                    node
                        [ "type", text "additional_tools"
                          "id", prefixId "at" (declarations.ToJsonString())
                          "role", text "developer"
                          "tools", declarations ]
                )

                prefixLength <- 1

        else
            root["tools"] <- tools

        if deepSeek then
            root["instructions"] <- text instructions
        elif not (String.IsNullOrEmpty instructions) then
            transcript.Insert(
                prefixLength,
                node
                    [ "type", text "message"
                      "id", prefixId "msg" instructions
                      "role", text "developer"
                      "content", array [ node [ "type", text "input_text"; "text", text instructions ] ] ]
            )

        if configuration.kind = ProviderKind.Responses || deepSeek then
            root["max_output_tokens"] <- number configuration.maxOutputTokens

        if
            not deepSeek
            && (configuration.capabilities.reasoningReplay <> ReasoningReplay.None
                || not request.tools.IsEmpty)
        then
            root["include"] <- array [ text "reasoning.encrypted_content" ]

        let reasoning = JsonObject()

        configuration.reasoningEffort
        |> Option.iter (fun effort -> reasoning["effort"] <- text effort)

        configuration.capabilities.reasoningSummary.responseValue
        |> Option.iter (fun value -> reasoning["summary"] <- text value)

        if reasoning.Count > 0 then
            root["reasoning"] <- reasoning

        root.ToJsonString()

    /// A non-streaming reply arrives as one complete response object with its output.
    let isComplete (value: JsonElement) = (field value "output").IsSome

    let usage root =
        match optionalObject root "usage" with
        | Some value ->
            { inputTokens = count value "input_tokens"
              outputTokens = count value "output_tokens"
              cacheReadTokens =
                optionalObject value "input_tokens_details"
                |> Option.bind (fun details -> count details "cached_tokens")
              cacheWriteTokens =
                optionalObject value "input_tokens_details"
                |> Option.bind (fun details -> count details "cache_write_tokens") }
        | None -> ModelUsage.unknown

    let decode limits (configuration: ProviderConfiguration) (request: TurnRequest) (root: JsonElement) =
        ProviderErrors.checkResponseError root

        let output =
            field root "output"
            |> Option.map items
            |> Option.defaultWith (fun () -> raise (JsonValue.InvalidJson "Response has no output array."))

        let result = ResizeArray<ModelItem>()
        let summaries = ResizeArray<string>()
        let continuity = JsonArray()
        let mutable hasTools = false

        for item in output do
            let offset = result.Count

            try
                match stringField item "type" with
                | "message" ->
                    for part in requiredField item "content" |> items do
                        match stringField part "type" with
                        | "output_text" -> result.Add(ModelItem.Text(content limits (stringField part "text")))
                        | "refusal" -> result.Add(ModelItem.Text(content limits (stringField part "refusal")))
                        | _ -> result.Add(ModelItem.Invalid "Unsupported response content item.")
                | "function_call" ->
                    let expectedNamespace =
                        if ProviderKind.isSubscription configuration.kind then
                            Some "functions"
                        else
                            None

                    match optionalString item "namespace" with
                    | Some name when Some name <> expectedNamespace ->
                        raise (JsonValue.InvalidJson "Unsupported tool namespace.")
                    | _ -> ()

                    if
                        optionalString item "status"
                        |> Option.exists (fun status -> status = "in_progress" || status = "incomplete")
                    then
                        raise (JsonValue.InvalidJson "Incomplete tool call was discarded.")

                    let arguments = stringField item "arguments"
                    parse arguments |> ignore

                    let call =
                        { providerCallId = stringField item "call_id"
                          name = stringField item "name"
                          arguments =
                            ExactText.tryCreate limits.maxInlineUtf8Bytes arguments
                            |> Result.mapError _.Message
                            |> require }

                    result.Add(ModelItem.ToolCall call)
                    hasTools <- true
                | "reasoning" ->
                    let summary =
                        field
                            item
                            (if configuration.kind = ProviderKind.DeepSeekResponses then
                                 "content"
                             else
                                 "summary")
                        |> Option.map items
                        |> Option.defaultValue []
                        |> List.choose (fun part ->
                            match stringField part "type" with
                            | "summary_text" -> Some(stringField part "text")
                            | "reasoning_text" when configuration.kind = ProviderKind.DeepSeekResponses ->
                                Some(stringField part "text")
                            | _ -> None)

                    summaries.AddRange summary
                | _ -> result.Add(ModelItem.Invalid "Unsupported provider output item.")

                let saved =
                    node [ "offset", number (int64 offset); "item", JsonSerializer.SerializeToNode item ]

                if result.Count > offset then
                    saved["length"] <- number (int64 (result.Count - offset))

                if replayable item then
                    continuity.Add saved
            with
            | JsonValue.InvalidJson detail -> result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))
            | :? JsonException -> result.Add(ModelItem.Invalid "Malformed provider item.")

        let stop =
            match optionalString root "status" with
            | Some "completed" -> if hasTools then StopReason.ToolUse else StopReason.Natural
            | Some "incomplete" ->
                match
                    field root "incomplete_details"
                    |> Option.bind (fun details -> optionalString details "reason")
                with
                | Some "max_output_tokens" -> StopReason.OutputLimit
                | Some "content_filter" -> StopReason.Natural
                | _ -> raise (JsonValue.InvalidJson "Response ended without a supported stopping reason.")
            | _ -> raise (JsonValue.InvalidJson "Response is not terminal.")

        let response =
            { items = result |> Seq.toList
              envelope = None
              visibleReasoning = visibleReasoning summaries
              stopReason = stop
              usage = usage root }

        if continuity.Count = 0 then
            response
        else
            withEnvelope limits configuration request (continuity.ToJsonString()) response

    type Stream(limits, configuration: ProviderConfiguration, request, context: OperationContext) =
        let mutable terminal = None
        let mutable lastResponse = None
        let completed = Collections.Generic.SortedDictionary<int, JsonElement>()
        let summary = StringBuilder()

        member _.Receive raw =
            let event = parse raw

            match optionalString event "type" with
            | Some "response.completed"
            | Some "response.incomplete"
            | Some "response.failed" -> optionalObject event "response" |> Option.iter (usage >> context.observeUsage)
            | _ -> ()

            ProviderErrors.checkResponseError event

            match stringField event "type" with
            | "response.output_text.delta"
            | "response.refusal.delta"
            | "response.reasoning_summary_text.delta" as kind ->
                let delta = stringField event "delta"

                if kind = "response.reasoning_summary_text.delta" then
                    summary.Append delta |> ignore

                context.stream
                    { session = context.session
                      turn = context.callId

                      reasoning = kind = "response.reasoning_summary_text.delta"
                      text = delta }
            | "response.reasoning_text.delta" when configuration.kind = ProviderKind.DeepSeekResponses ->
                let delta = stringField event "delta"
                summary.Append delta |> ignore

                context.stream
                    { session = context.session
                      turn = context.callId
                      reasoning = true
                      text = delta }
            | "response.output_item.done" ->
                let index = requiredField event "output_index" |> asInt32

                if index < 0 || completed.ContainsKey index then
                    raise (JsonValue.InvalidJson "Invalid or repeated response output index.")

                completed.Add(index, (requiredField event "item").Clone())
            | "response.completed"
            | "response.incomplete" as terminalEvent ->
                let response = requiredField event "response" |> asObject

                if ProviderKind.isSubscription configuration.kind then
                    if terminalEvent <> "response.completed" then
                        raise (
                            JsonValue.InvalidJson
                                "ChatGPT plan inference was incomplete; no completed response was received."
                        )

                    if optionalString response "status" |> Option.exists ((<>) "completed") then
                        raise (JsonValue.InvalidJson "ChatGPT completion event has a conflicting status.")

                let root = objectNode response
                let assembled = Collections.Generic.SortedDictionary<int, JsonElement>()

                match field response "output" with
                | Some output -> output |> items |> List.iteri (fun index item -> assembled[index] <- item)
                | None -> ()

                // Done items carry the final encrypted reasoning; a Responses terminal
                // event may contain only response metadata rather than repeat output.
                for pair in completed do
                    assembled[pair.Key] <- pair.Value

                if assembled.Keys |> Seq.mapi (fun index key -> index = key) |> Seq.exists not then
                    raise (JsonValue.InvalidJson "Response output has missing items.")

                root["output"] <-
                    assembled.Values
                    |> Seq.map (fun item -> JsonSerializer.SerializeToNode item)
                    |> array

                if isNull root["status"] then
                    root["status"] <-
                        text (
                            if terminalEvent = "response.completed" then
                                "completed"
                            else
                                "incomplete"
                        )

                use document = JsonDocument.Parse(root.ToJsonString())
                let decoded = decode limits configuration request document.RootElement
                terminal <- Some decoded

                if terminalEvent = "response.completed" then
                    lastResponse <- continuation document.RootElement
            | "response.failed"
            | "error" -> raise (JsonValue.InvalidJson "Provider returned a failed response.")
            | _ -> ()

            terminal.IsNone

        member _.Continuation = lastResponse

        member _.Finish() =
            let response =
                terminal
                |> Option.defaultWith (fun () ->
                    raise (JsonValue.InvalidJson "Stream ended without a terminal response."))

            { response with
                visibleReasoning =
                    response.visibleReasoning
                    |> Option.orElseWith (fun () -> visibleReasoning [ summary.ToString() ]) }
