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
    let private digest value =
        value |> Utf8.encode |> ContentDigest.compute |> ContentDigest.toText

    let render (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let transcript = JsonArray()

        let envelopes =
            request.envelopes
            |> List.filter (fun saved ->
                saved.dialect = dialect configuration
                && saved.startIndex <= request.conversation.Length
                && (saved.model = configuration.model || reusable configuration request saved))

        let native =
            envelopes
            |> List.collect (fun envelope ->
                use document = JsonDocument.Parse(ExactText.value envelope.content)

                document.RootElement.EnumerateArray()
                |> Seq.filter (fun entry ->
                    stringField (entry.GetProperty("item")) "type" <> "reasoning"
                    || reusable configuration request envelope)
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
                let item = JsonNode.Parse(saved.GetRawText()) |> nonNull

                if ProviderKind.isCodex configuration.kind then
                    match item["id"] with
                    | null -> ()
                    | id ->
                        let value = id.GetValue<string>()
                        let separator = value.IndexOf('_')

                        if separator <= 0 || separator = value.Length - 1 then
                            item.AsObject().Remove("id") |> ignore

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
                                  "content", ProviderMedia.value "responses" resolve (Some source) body ]
                        | TranscriptItem.AssistantText body ->
                            node [ "role", text "assistant"; "content", text (Content.preview body) ]
                        | TranscriptItem.ToolCall call ->
                            node
                                [ "type", text "function_call"
                                  "call_id", text call.providerCallId
                                  "name", text call.name
                                  "arguments", text (ExactText.value call.arguments) ]
                        | TranscriptItem.ToolResult(id, body) ->
                            node
                                [ "type", text "function_call_output"
                                  "call_id", text id
                                  "output", ProviderMedia.value "responses" resolve None body ]

                    transcript.Add rendered)

        continuity request.conversation.Length |> ignore

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = JsonNode.Parse(ExactText.value tool.inputSchema)
                let strict = configuration.capabilities.strictSchema && supportsStrict schema

                node
                    [ "type", text "function"
                      "name", text tool.name
                      "description", text tool.description
                      "parameters", schema
                      "strict", boolean strict ]
                :> JsonNode)
            |> array

        let lite = configuration.kind = ProviderKind.ChatGptLite
        let session = SessionId.toText request.session
        // The API limits cache keys to 64 characters; derived Session IDs are longer.
        let cacheKey = digest session

        let root =
            node
                [ "model", text configuration.model
                  "input", transcript
                  "stream", boolean true
                  "store", boolean false
                  "parallel_tool_calls", boolean (configuration.capabilities.parallelTools && not lite)
                  "prompt_cache_key", text cacheKey ]

        let instructions = Content.preview request.prefix

        if lite then
            let prefixId kind value =
                text (kind + "_" + digest (Canonical.encodeFields [ session; value ]))

            let declarations =
                node
                    [ "type", text "additional_tools"
                      "id", prefixId "at" (tools.ToJsonString())
                      "role", text "developer"
                      "tools", tools ]

            transcript.Insert(0, declarations)

            if not (String.IsNullOrEmpty instructions) then
                transcript.Insert(
                    1,
                    node
                        [ "type", text "message"
                          "id", prefixId "msg" instructions
                          "role", text "developer"
                          "content", array [ node [ "type", text "input_text"; "text", text instructions ] ] ]
                )

            root["instructions"] <- text ""
        else
            root["instructions"] <- text instructions
            root["tools"] <- tools

        if configuration.kind = ProviderKind.Responses then
            root["max_output_tokens"] <- number configuration.maxOutputTokens

        if configuration.capabilities.reasoningReplay <> ReasoningReplay.None then
            root["include"] <- array [ text "reasoning.encrypted_content" ]

        let reasoning = JsonObject()

        if lite then
            reasoning["context"] <- text "all_turns"

        configuration.reasoningEffort
        |> Option.iter (fun effort -> reasoning["effort"] <- text effort)

        configuration.capabilities.reasoningSummary
        |> Option.iter (fun _ -> reasoning["summary"] <- text "auto")

        if reasoning.Count > 0 then
            root["reasoning"] <- reasoning

        root.ToJsonString()

    /// A non-streaming reply arrives as one complete response object with its output.
    let isComplete (value: JsonElement) = (field value "output").IsSome

    let decode limits configuration (request: TurnRequest) (root: JsonElement) =
        ProviderHttp.checkResponseError root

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
                          arguments = ExactText.tryCreate limits.maxInlineUtf8Bytes arguments |> require }

                    result.Add(ModelItem.ToolCall call)
                    hasTools <- true
                | "reasoning" ->
                    let summary =
                        field item "summary"
                        |> Option.map items
                        |> Option.defaultValue []
                        |> List.choose (fun part ->
                            match stringField part "type" with
                            | "summary_text" -> Some(stringField part "text")
                            | _ -> None)

                    summaries.AddRange summary
                | _ -> result.Add(ModelItem.Invalid "Unsupported provider output item.")

                let saved =
                    node [ "offset", number (int64 offset); "item", JsonNode.Parse(item.GetRawText()) ]

                if result.Count > offset then
                    saved["length"] <- number (int64 (result.Count - offset))

                continuity.Add saved
            with
            | JsonValue.InvalidJson detail -> result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))
            | :? JsonException -> result.Add(ModelItem.Invalid "Malformed provider item.")

        let usage =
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
              usage = usage }

        if continuity.Count = 0 then
            response
        else
            withEnvelope limits configuration request (continuity.ToJsonString()) response

    type Stream(limits, configuration, request, context: AttemptContext) =
        let mutable terminal = None
        let completed = Collections.Generic.SortedDictionary<int, JsonElement>()
        let summary = StringBuilder()

        member _.Receive raw =
            let event = parse raw
            ProviderHttp.checkResponseError event

            match stringField event "type" with
            | "response.output_text.delta"
            | "response.reasoning_summary_text.delta" as kind ->
                let delta = stringField event "delta"

                if kind = "response.reasoning_summary_text.delta" then
                    summary.Append delta |> ignore

                context.stream
                    { session = context.session
                      turn = context.callId
                      attempt = context.attemptId
                      reasoning = kind = "response.reasoning_summary_text.delta"
                      text = delta }
            | "response.output_item.done" ->
                let index =
                    field event "output_index"
                    |> Option.map asInt32
                    |> Option.defaultValue completed.Count

                if index < 0 then
                    raise (JsonValue.InvalidJson "Negative response output index.")

                completed[index] <- (requiredField event "item").Clone()
            | "response.completed"
            | "response.incomplete" as terminalEvent ->
                let response = requiredField event "response" |> asObject
                let root = objectNode response
                let assembled = Collections.Generic.SortedDictionary<int, JsonElement>()

                match field response "output" with
                | Some output -> output |> items |> List.iteri (fun index item -> assembled[index] <- item)
                | None -> ()

                // Done items carry the final encrypted reasoning; a Codex terminal
                // event may contain only response metadata rather than repeat output.
                for pair in completed do
                    assembled[pair.Key] <- pair.Value

                if assembled.Keys |> Seq.mapi (fun index key -> index = key) |> Seq.exists not then
                    raise (JsonValue.InvalidJson "Response output has missing items.")

                root["output"] <-
                    assembled.Values
                    |> Seq.map (fun item -> JsonNode.Parse(item.GetRawText()))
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
                context.observeUsage decoded.usage
                terminal <- Some decoded
            | "response.failed"
            | "error" -> raise (JsonValue.InvalidJson "Provider returned a failed response.")
            | _ -> ()

            terminal.IsNone

        member _.Finish() =
            let response =
                terminal
                |> Option.defaultWith (fun () ->
                    raise (JsonValue.InvalidJson "Stream ended without a terminal response."))

            { response with
                visibleReasoning =
                    response.visibleReasoning
                    |> Option.orElseWith (fun () -> visibleReasoning [ summary.ToString() ]) }
