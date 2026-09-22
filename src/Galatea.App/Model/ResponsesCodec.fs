namespace Galatea.App

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime
open ProviderJson

module internal ResponsesCodec =
    let private node (fields: (string * (JsonNode | null)) list) =
        let value = JsonObject()

        for key, content in fields do
            value[key] <- content

        value

    let render (configuration: ProviderConfiguration) resolve (request: TurnRequest) =
        let transcript = JsonArray()
        let envelopes = request.envelopes |> List.filter (reusable configuration request)

        let continuity index =
            for envelope in envelopes do
                use document = JsonDocument.Parse(ExactText.value envelope.content)

                for entry in document.RootElement.EnumerateArray() do
                    let offset = entry.GetProperty("offset").GetInt32()

                    if envelope.at + offset = index then
                        let item = JsonNode.Parse(entry.GetProperty("item").GetRawText()) |> nonNull

                        if
                            configuration.kind = "openai-chatgpt"
                            || configuration.kind = "openai-chatgpt-lite"
                        then
                            item.AsObject().Remove("id") |> ignore

                        transcript.Add item

        request.conversation
        |> List.iteri (fun index item ->
            continuity index

            let rendered =
                match item with
                | TranscriptItem.UserInput(source, body) ->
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

        continuity request.conversation.Length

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

        let root =
            node
                [ "model", text configuration.model
                  "instructions", text (Content.preview request.prefix)
                  "input", transcript
                  "tools", tools
                  "stream", boolean true
                  "store", boolean false
                  "parallel_tool_calls", boolean configuration.capabilities.parallelTools
                  "prompt_cache_key", text (SessionId.toText request.session) ]

        if configuration.kind = "openai-responses" then
            root["max_output_tokens"] <- number configuration.maxOutputTokens

        if configuration.capabilities.reasoningReplay <> ReasoningReplay.None then
            root["include"] <- array [ text "reasoning.encrypted_content" ]

        let reasoning = JsonObject()

        configuration.reasoningEffort
        |> Option.iter (fun effort -> reasoning["effort"] <- text effort)

        configuration.capabilities.reasoningSummary
        |> Option.iter (fun _ -> reasoning["summary"] <- text "auto")

        if reasoning.Count > 0 then
            root["reasoning"] <- reasoning

        root.ToJsonString()

    let decode limits configuration request (root: JsonElement) =
        ProviderHttp.checkResponseError root

        let output =
            field root "output"
            |> Option.map items
            |> Option.defaultWith (fun () -> raise (InvalidResponse "Response has no output array."))

        let result = ResizeArray<ModelItem>()
        let continuity = JsonArray()
        let mutable hasTools = false

        for item in output do
            try
                match stringField item "type" with
                | "message" ->
                    for part in item.GetProperty("content") |> items do
                        match stringField part "type" with
                        | "output_text" -> result.Add(ModelItem.Text(content limits (stringField part "text")))
                        | "refusal" -> result.Add(ModelItem.Text(content limits (stringField part "refusal")))
                        | _ -> result.Add(ModelItem.Invalid "Unsupported response content item.")
                | "function_call" ->
                    if
                        optionalString item "status"
                        |> Option.exists (fun status -> status = "in_progress" || status = "incomplete")
                    then
                        raise (InvalidResponse "Incomplete tool call was discarded.")

                    let arguments = stringField item "arguments"
                    parse arguments |> ignore

                    let call =
                        { providerCallId = stringField item "call_id"
                          name = stringField item "name"
                          arguments = ExactText.tryCreate limits.maxInlineUtf8Bytes arguments |> require }

                    result.Add(ModelItem.ToolCall call)
                    hasTools <- true
                | "reasoning" ->
                    let saved =
                        node
                            [ "offset", number (int64 result.Count)
                              "item", JsonNode.Parse(item.GetRawText()) ]

                    continuity.Add saved
                | _ -> result.Add(ModelItem.Invalid "Unsupported provider output item.")
            with
            | InvalidResponse detail -> result.Add(ModelItem.Invalid(UnicodeText.prefixScalars 300 detail))
            | :? JsonException -> result.Add(ModelItem.Invalid "Malformed provider item.")
            | :? Collections.Generic.KeyNotFoundException -> result.Add(ModelItem.Invalid "Incomplete provider item.")

        let usage =
            match field root "usage" with
            | Some value ->
                { inputTokens = count value "input_tokens"
                  outputTokens = count value "output_tokens"
                  cacheReadTokens =
                    field value "input_tokens_details"
                    |> Option.bind (fun details -> count details "cached_tokens")
                  cacheWriteTokens = None }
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
                | _ -> raise (InvalidResponse "Response ended without a supported stopping reason.")
            | _ -> raise (InvalidResponse "Response is not terminal.")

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

        let saved =
            if continuity.Count = 0 || not safeEnvelope then
                None
            else
                Some(envelope configuration request (continuity.ToJsonString()))

        { items = result |> Seq.toList
          envelope = saved
          stopReason = stop
          usage = usage }

    type Stream(limits, configuration, request, context: AttemptContext) =
        let mutable terminal = None
        let completed = Collections.Generic.SortedDictionary<int, JsonElement>()

        member _.Receive raw =
            let event = parse raw
            ProviderHttp.checkResponseError event

            match stringField event "type" with
            | "response.output_text.delta"
            | "response.reasoning_summary_text.delta" as kind ->
                context.stream
                    { session = context.session
                      turn = context.callId
                      attempt = context.attemptId
                      reasoning = kind = "response.reasoning_summary_text.delta"
                      text = stringField event "delta" }
            | "response.output_item.done" ->
                completed[event.GetProperty("output_index").GetInt32()] <- event.GetProperty("item").Clone()
            | "response.completed"
            | "response.incomplete" ->
                let root = JsonNode.Parse(event.GetProperty("response").GetRawText()) |> nonNull

                match root["output"] with
                | :? JsonArray as output ->
                    for pair in completed do
                        if pair.Key >= 0 && pair.Key < output.Count then
                            output[pair.Key] <- JsonNode.Parse(pair.Value.GetRawText())
                | _ -> ()

                use document = JsonDocument.Parse(root.ToJsonString())
                let decoded = decode limits configuration request document.RootElement
                context.observeUsage decoded.usage
                terminal <- Some decoded
            | "response.failed"
            | "error" -> raise (InvalidResponse "Provider returned a failed response.")
            | _ -> ()

            terminal.IsNone

        member _.Finish() =
            terminal
            |> Option.defaultWith (fun () -> raise (InvalidResponse "Stream ended without a terminal response."))
