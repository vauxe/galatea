namespace Galatea.App

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core
open Galatea.Runtime
open ProviderJson

module internal ResponsesCodec =
    let private replayable (item: JsonElement) =
        item.ValueKind = JsonValueKind.Object
        && match field item "id" with
           | None -> true
           | Some id -> id.ValueKind = JsonValueKind.String || id.ValueKind = JsonValueKind.Null

    let private isReasoning item = stringField item "type" = "reasoning"

    let preservesReplay =
        preservesReasoning (fun (envelope: NativeEnvelope) ->
            use document = JsonDocument.Parse(ExactText.value envelope.content)

            document.RootElement.EnumerateArray()
            |> Seq.exists (fun entry ->
                let item = entry.GetProperty("item")
                replayable item && isReasoning item))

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
        let replayReasoning = reasoningReplay configuration request None
        let length = request.conversation.Length

        let native =
            request.envelopes
            |> List.filter (matchesNativeEnvelope configuration length)
            |> List.collect (fun envelope ->
                use document = JsonDocument.Parse(ExactText.value envelope.content)

                document.RootElement.EnumerateArray()
                |> Seq.filter (fun entry ->
                    let item = entry.GetProperty("item")

                    replayable item && (not (isReasoning item) || replayReasoning envelope))
                |> Seq.map (fun entry ->
                    envelope.startIndex + entry.GetProperty("offset").GetInt32(),
                    (entry.GetProperty("item").Clone(), int (count entry "length" |> Option.defaultValue 0L)))
                |> Seq.toList)
            |> groupByIndex

        // Native messages replace the neutral spans they produced. Reasoning
        // inserts at a boundary without consuming a neutral item.
        let continuity index =
            native index
            |> List.sumBy (fun (saved, length) ->
                transcript.Add(JsonSerializer.SerializeToNode saved |> nonNull)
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
        let subscription = ProviderKind.isSubscription configuration.kind
        let transcript = renderTranscript configuration resolve request

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = JsonNode.Parse(ExactText.value tool.inputSchema)

                node
                    [ "type", text "function"
                      "name", text tool.name
                      "description", text tool.description
                      "parameters", schema
                      "strict", boolean (not deepSeek && supportsStrict ProviderDialect.Responses schema) ]
                :> JsonNode)
            |> array

        let session = SessionId.toText request.session
        let instructions = Content.preview request.prefix

        let prefixId kind value =
            text (kind + "_" + digest (Canonical.encodeFields [ session; value ]))

        let mutable prefixLength = 0

        if subscription && tools.Count > 0 then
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

        if not deepSeek && not (String.IsNullOrEmpty instructions) then
            transcript.Insert(
                prefixLength,
                node
                    [ "type", text "message"
                      "id", prefixId "msg" instructions
                      "role", text "developer"
                      "content", array [ node [ "type", text "input_text"; "text", text instructions ] ] ]
            )

        let reasoning =
            [ match configuration.reasoningEffort with
              | Some effort -> "effort", text effort
              | None -> ()
              if not deepSeek then
                  "summary", text "auto" ]

        (node
            [ "model", text configuration.model
              "input", transcript
              "stream", boolean true
              "tool_choice", text "auto"
              if not deepSeek then
                  "store", boolean false
                  "parallel_tool_calls", boolean true
                  // The API limits cache keys to 64 characters; derived Session IDs are longer.
                  "prompt_cache_key", text (digest session)
                  "include", array [ text "reasoning.encrypted_content" ]
              if not subscription then
                  "tools", tools
                  "max_output_tokens", number configuration.maxOutputTokens
              if deepSeek then
                  "instructions", text instructions
              if not reasoning.IsEmpty then
                  "reasoning", node reasoning ])
            .ToJsonString()

    let private usage root =
        match optionalObject root "usage" with
        | Some value ->
            let details = optionalObject value "input_tokens_details"

            { inputTokens = count value "input_tokens"
              outputTokens = count value "output_tokens"
              cacheReadTokens = details |> Option.bind (fun d -> count d "cached_tokens")
              cacheWriteTokens = details |> Option.bind (fun d -> count d "cache_write_tokens") }
        | None -> ModelUsage.unknown

    let decode limits (configuration: ProviderConfiguration) (request: TurnRequest) (root: JsonElement) =
        ProviderErrors.checkResponseError root

        let output =
            field root "output"
            |> Option.map items
            |> Option.defaultWith (fun () -> raise (InvalidJson "Response has no output array."))

        let result = ResizeArray<ModelItem>()
        let summaries = ResizeArray<string>()
        let continuity = JsonArray()
        let mutable hasTools = false
        let deepSeek = configuration.kind = ProviderKind.DeepSeekResponses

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
                        optionalString item "namespace"
                        |> Option.exists (fun ns ->
                            not (ProviderKind.isSubscription configuration.kind && ns = "functions"))
                    then
                        raise (InvalidJson "Unsupported tool namespace.")

                    if
                        optionalString item "status"
                        |> Option.exists (fun status -> status = "in_progress" || status = "incomplete")
                    then
                        raise (InvalidJson "Incomplete tool call was discarded.")

                    result.Add(
                        toolCall
                            limits
                            (stringField item "call_id")
                            (stringField item "name")
                            (stringField item "arguments")
                    )

                    hasTools <- true
                | "reasoning" ->
                    for part in
                        field item (if deepSeek then "content" else "summary")
                        |> Option.map items
                        |> Option.defaultValue [] do
                        match stringField part "type" with
                        | "summary_text" -> summaries.Add(stringField part "text")
                        | "reasoning_text" when deepSeek -> summaries.Add(stringField part "text")
                        | _ -> ()
                | _ -> result.Add(ModelItem.Invalid "Unsupported provider output item.")

                let saved =
                    node [ "offset", number (int64 offset); "item", JsonSerializer.SerializeToNode item ]

                if result.Count > offset then
                    saved["length"] <- number (int64 (result.Count - offset))

                if replayable item then
                    continuity.Add saved
            with
            | InvalidJson detail -> result.Add(invalidItem detail)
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
                | _ -> raise (InvalidJson "Response ended without a supported stopping reason.")
            | _ -> raise (InvalidJson "Response is not terminal.")

        let response =
            { items = Seq.toList result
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
        let mutable complete = None
        let mutable lastResponse = None
        let completed = SortedDictionary<int, JsonElement>()
        let summary = StringBuilder()

        member _.Receive raw =
            let event = parse raw

            if (field event "output").IsSome then
                context.observeUsage (usage event)

                if ProviderKind.isSubscription configuration.kind then
                    raise (InvalidJson "ChatGPT plan requests require a response.completed stream event.")

                complete <- Some(decode limits configuration request event)
                lastResponse <- continuation event
                false
            else
                match optionalString event "type" with
                | Some "response.completed"
                | Some "response.incomplete"
                | Some "response.failed" ->
                    optionalObject event "response" |> Option.iter (usage >> context.observeUsage)
                | _ -> ()

                ProviderErrors.checkResponseError event

                match stringField event "type" with
                | "response.output_text.delta"
                | "response.refusal.delta" -> emitDelta context false (stringField event "delta")
                | "response.reasoning_summary_text.delta"
                | "response.reasoning_text.delta" as kind when
                    kind = "response.reasoning_summary_text.delta"
                    || configuration.kind = ProviderKind.DeepSeekResponses
                    ->
                    let delta = stringField event "delta"
                    summary.Append delta |> ignore
                    emitDelta context true delta
                | "response.output_item.done" ->
                    let index = requiredField event "output_index" |> asInt32

                    if index < 0 || completed.ContainsKey index then
                        raise (InvalidJson "Invalid or repeated response output index.")

                    completed.Add(index, (requiredField event "item").Clone())
                | "response.completed"
                | "response.incomplete" as terminalEvent ->
                    let response = requiredField event "response" |> asObject

                    if ProviderKind.isSubscription configuration.kind then
                        if terminalEvent <> "response.completed" then
                            raise (
                                InvalidJson "ChatGPT plan inference was incomplete; no completed response was received."
                            )

                        if optionalString response "status" |> Option.exists ((<>) "completed") then
                            raise (InvalidJson "ChatGPT completion event has a conflicting status.")

                    let root = objectNode response
                    let assembled = SortedDictionary<int, JsonElement>()

                    match field response "output" with
                    | Some output -> output |> items |> List.iteri (fun index item -> assembled[index] <- item)
                    | None -> ()

                    // Done items carry the final encrypted reasoning; a Responses terminal
                    // event may contain only response metadata rather than repeat output.
                    for pair in completed do
                        assembled[pair.Key] <- pair.Value

                    if assembled.Keys |> Seq.mapi (fun index key -> index = key) |> Seq.exists not then
                        raise (InvalidJson "Response output has missing items.")

                    root["output"] <- assembled.Values |> Seq.map JsonSerializer.SerializeToNode |> array

                    if isNull root["status"] then
                        root["status"] <-
                            text (
                                if terminalEvent = "response.completed" then
                                    "completed"
                                else
                                    "incomplete"
                            )

                    use document = JsonDocument.Parse(root.ToJsonString())
                    terminal <- Some(decode limits configuration request document.RootElement)

                    if terminalEvent = "response.completed" then
                        lastResponse <- continuation document.RootElement
                | "response.failed"
                | "error" -> raise (InvalidJson "Provider returned a failed response.")
                | _ -> ()

                terminal.IsNone

        member _.Continuation = lastResponse

        member _.Finish() =
            match complete with
            | Some reply -> reply
            | None ->
                let response =
                    terminal
                    |> Option.defaultWith (fun () -> raise (InvalidJson "Stream ended without a terminal response."))

                { response with
                    visibleReasoning =
                        response.visibleReasoning
                        |> Option.orElseWith (fun () -> visibleReasoning [ summary.ToString() ]) }
