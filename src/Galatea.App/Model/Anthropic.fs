namespace Galatea.App

open System
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module Anthropic =

    open ProviderJson
    open ProviderContent
    open ProviderHttp

    // Deliberate protocol rejection is data. Unrelated InvalidOperationException values remain programming errors.
    let private invalidOp message = ProviderFailure.invalidResponse message

    type private AnthropicPart =
        | AnthropicText of string
        | AnthropicCall of id: string * name: string * arguments: string

    let private requiredString kind field (block: JsonElement) =
        match tryProperty block field with
        | Some value ->
            JsonValue.stringOr (fun () -> invalidOp (sprintf "Anthropic %s block missing %s" kind field)) value
        | _ -> invalidOp (sprintf "Anthropic %s block missing %s" kind field)

    let private requiredNonBlank kind field block =
        let value = requiredString kind field block

        if String.IsNullOrWhiteSpace value then
            invalidOp (sprintf "Anthropic %s block missing %s" kind field)
        else
            value

    let private requireDirectCaller (block: JsonElement) =
        match tryProperty block "caller" with
        | None -> ()
        | Some caller when caller.ValueKind = JsonValueKind.Null -> ()
        | Some caller when
            caller.ValueKind = JsonValueKind.Object
            && stringPropertyOr caller "type" "" = "direct"
            ->
            ()
        | _ -> invalidOp "Anthropic tool_use caller must be direct"

    let private anthropicParts (blocks: seq<JsonElement>) =
        let parts =
            [ for block in blocks do
                  match stringPropertyOr block "type" "" with
                  | "text" ->
                      let text = requiredString "text" "text" block

                      if text <> "" then
                          yield AnthropicText text
                  | "tool_use" ->
                      requireDirectCaller block

                      let input =
                          match tryProperty block "input" with
                          | Some value when value.ValueKind = JsonValueKind.Object -> value.GetRawText()
                          | _ -> invalidOp "Anthropic tool_use block missing input"

                      yield
                          AnthropicCall(
                              requiredNonBlank "tool_use" "id" block,
                              requiredNonBlank "tool_use" "name" block,
                              input
                          )
                  | "thinking" ->
                      requiredString "thinking" "thinking" block |> ignore
                      requiredNonBlank "thinking" "signature" block |> ignore
                  | "redacted_thinking" -> requiredNonBlank "redacted_thinking" "data" block |> ignore
                  | kind -> invalidOp ("unsupported Anthropic content block type: " + kind) ]

        let callIds =
            parts
            |> List.choose (function
                | AnthropicCall(id, _, _) -> Some id
                | AnthropicText _ -> None)

        if callIds.Length <> (callIds |> Set.ofList |> Set.count) then
            invalidOp "Anthropic output contains duplicate tool_use ids"

        parts

    let anthropicMessages (blobs: BlobReader) (recent: Message list) : Task<obj list> =
        task {
            let partOf = encodeContentPart textPart (anthropicImagePart blobs)
            let entries = Collections.Generic.List<string * obj[]>()

            for t in prepareMessages recent do
                match t.role with
                | Agent ->
                    let blocks =
                        t.content
                        |> List.map (function
                            | Text text -> textPart text
                            | Referenced reference -> textPart (ContentRef.render reference)
                            | Image _ ->
                                Microsoft.FSharp.Core.Operators.invalidOp
                                    "Anthropic cannot represent an assistant-authored image")
                        |> List.toArray

                    entries.Add("assistant", blocks)
                | User _ ->
                    let! parts = t.content |> List.map partOf |> List.toArray |> Task.WhenAll
                    entries.Add("user", Array.concat parts)

            return
                entries
                |> Seq.map (fun (role, content) -> box {| role = role; content = content |} |> nonNull)
                |> List.ofSeq
        }

    let anthropicTools (tools: ToolDefinition list) : obj[] =
        tools
        |> List.map (fun (s: ToolDefinition) ->
            let (ToolName n) = s.tool in

            box
                {| name = n
                   description = s.description
                   input_schema = toolSchema s |}
            |> nonNull)
        |> List.toArray

    type private AnthropicBlock =
        | TextBlock of source: JsonElement * fragments: string list
        | ToolUseBlock of source: JsonElement * initialInput: string option * fragments: string list
        | ThinkingBlock of source: JsonElement * thinking: string list * signature: string option
        | RedactedThinkingBlock of source: JsonElement

    type private AnthropicStop =
        | ResponseStop of termination: ModelTermination * expectsToolUse: bool option
        | RefusalStop of detail: string

    type private AnthropicUsage =
        { uncachedInput: int64
          output: int64
          cacheRead: int64
          cacheWrite: int64 }

    type private AnthropicStream =
        { started: bool
          nextIndex: int
          current: (int * AnthropicBlock) option
          blocks: obj list
          sawMessageDelta: bool
          stop: AnthropicStop option
          stopped: bool
          usage: AnthropicUsage option }

    let private fragments value = if value = "" then [] else [ value ]

    let private completed fragments =
        fragments |> List.rev |> String.concat ""

    let private startBlock (block: JsonElement) =
        let source = block.Clone()

        match stringPropertyOr block "type" "" with
        | "text" -> TextBlock(source, fragments (requiredString "text" "text" block))
        | "tool_use" ->
            requireDirectCaller block

            let initialInput =
                match tryProperty block "input" with
                | Some input when
                    input.ValueKind = JsonValueKind.Object
                    && (input.EnumerateObject() |> Seq.isEmpty)
                    ->
                    None
                | Some input when input.ValueKind = JsonValueKind.Object -> Some(input.GetRawText())
                | _ -> invalidOp "Anthropic tool_use block missing input"

            requiredNonBlank "tool_use" "id" block |> ignore
            requiredNonBlank "tool_use" "name" block |> ignore
            ToolUseBlock(source, initialInput, [])
        | "thinking" ->
            let signature = requiredString "thinking" "signature" block

            ThinkingBlock(
                source,
                fragments (requiredString "thinking" "thinking" block),
                if String.IsNullOrWhiteSpace signature then
                    None
                else
                    Some signature
            )
        | "redacted_thinking" ->
            requiredNonBlank "redacted_thinking" "data" block |> ignore
            RedactedThinkingBlock source
        | kind -> invalidOp ("unsupported Anthropic content block type: " + kind)

    let private appendFragment value fragments =
        if value = "" then fragments else value :: fragments

    let private applyDelta block (delta: JsonElement) =
        match block, stringPropertyOr delta "type" "" with
        | TextBlock(source, text), "text_delta" ->
            TextBlock(source, appendFragment (requiredString "text_delta" "text" delta) text)
        | ToolUseBlock(source, initialInput, input), "input_json_delta" ->
            ToolUseBlock(
                source,
                initialInput,
                appendFragment (requiredString "input_json_delta" "partial_json" delta) input
            )
        | ThinkingBlock(source, thinking, None), "thinking_delta" ->
            ThinkingBlock(source, appendFragment (requiredString "thinking_delta" "thinking" delta) thinking, None)
        | ThinkingBlock(source, thinking, None), "signature_delta" ->
            let signature = requiredString "signature_delta" "signature" delta

            if String.IsNullOrWhiteSpace signature then
                invalidOp "Anthropic signature_delta was empty"

            ThinkingBlock(source, thinking, Some signature)
        | _ -> invalidOp "Anthropic content delta does not match its started block"

    let private replaceBlockFields (source: JsonElement) replacements =
        let block = Collections.Generic.Dictionary<string, obj>()

        for field in source.EnumerateObject() do
            block.Add(field.Name, box (field.Value.Clone()) |> nonNull)

        for name, value in replacements do
            block.[name] <- value

        box block |> nonNull

    let private finishBlock =
        function
        | TextBlock(source, text) -> replaceBlockFields source [ "text", box (completed text) |> nonNull ]
        | ToolUseBlock(source, initialInput, input) ->
            let streamed = completed input

            let arguments =
                match initialInput, streamed with
                | None, "" -> "{}"
                | None, value -> value
                | Some value, "" -> value
                | Some initial, value ->
                    use initialDocument = JsonDocument.Parse initial
                    use streamedDocument = JsonDocument.Parse value

                    if JsonElement.DeepEquals(initialDocument.RootElement, streamedDocument.RootElement) then
                        value
                    else
                        invalidOp "Anthropic tool_use initial input contradicted its streamed deltas"

            replaceBlockFields source [ "input", toolArguments arguments ]
        | ThinkingBlock(source, thinking, signature) ->
            let signature =
                signature
                |> Option.defaultWith (fun () -> invalidOp "Anthropic thinking block missing signature")

            replaceBlockFields
                source
                [ "thinking", box (completed thinking) |> nonNull
                  "signature", box signature |> nonNull ]
        | RedactedThinkingBlock source -> box source |> nonNull

    let private eventIndex (root: JsonElement) =
        match tryProperty root "index" with
        | Some value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, index when index >= 0 -> index
            | _ -> invalidOp "Anthropic stream event has an invalid content block index"
        | _ -> invalidOp "Anthropic stream event is missing a content block index"

    let private cumulativeUsageValue name current (usage: JsonElement) =
        match tryProperty usage name with
        | None -> Some current
        | Some value when value.ValueKind = JsonValueKind.Null -> Some current
        | Some _ -> tryTokenCount usage name |> Option.map (max current)

    let private updateUsage current (usage: JsonElement) =
        current
        |> Option.bind (fun current ->
            match
                cumulativeUsageValue "input_tokens" current.uncachedInput usage,
                cumulativeUsageValue "output_tokens" current.output usage,
                cumulativeUsageValue "cache_read_input_tokens" current.cacheRead usage,
                cumulativeUsageValue "cache_creation_input_tokens" current.cacheWrite usage
            with
            | Some uncachedInput, Some output, Some cacheRead, Some cacheWrite ->
                Some
                    { uncachedInput = uncachedInput
                      output = output
                      cacheRead = cacheRead
                      cacheWrite = cacheWrite }
            | _ -> None)

    let private totalInputUsage (usage: AnthropicUsage) =
        let add left right =
            if right > Int64.MaxValue - left then
                None
            else
                Some(left + right)

        add usage.uncachedInput usage.cacheRead
        |> Option.bind (fun total -> add total usage.cacheWrite)

    let private absentOrNull field (element: JsonElement) =
        match tryProperty element field with
        | None -> true
        | Some value -> value.ValueKind = JsonValueKind.Null

    let private requireNoStopDetail field (delta: JsonElement) =
        if not (absentOrNull field delta) then
            invalidOp ("Anthropic " + field + " contradicted stop_reason")

    let private refusalDetail (delta: JsonElement) =
        match tryProperty delta "stop_details" with
        | None -> "Anthropic response was refused"
        | Some details when details.ValueKind = JsonValueKind.Null -> "Anthropic response was refused"
        | Some details when details.ValueKind = JsonValueKind.Object ->
            if stringPropertyOr details "type" "" <> "refusal" then
                invalidOp "Anthropic refusal stop_details type was malformed"

            let optionalString field =
                match tryProperty details field with
                | None -> None
                | Some value when value.ValueKind = JsonValueKind.Null -> None
                | Some value ->
                    JsonValue.tryString value
                    |> Option.defaultWith (fun () ->
                        invalidOp ("Anthropic refusal stop_details " + field + " was malformed"))
                    |> Some

            let category = optionalString "category"
            let explanation = optionalString "explanation"

            [ category |> Option.map (fun value -> "category=" + value); explanation ]
            |> List.choose id
            |> function
                | [] -> "Anthropic response was refused"
                | details -> "Anthropic response was refused: " + String.concat "; " details
        | Some _ -> invalidOp "Anthropic refusal stop_details was malformed"

    let private streamTermination (delta: JsonElement) =
        function
        | "end_turn" ->
            requireNoStopDetail "stop_sequence" delta
            requireNoStopDetail "stop_details" delta
            ResponseStop(ModelTermination.Complete, Some false)
        | "stop_sequence" ->
            match tryProperty delta "stop_sequence" with
            | Some value when JsonValue.tryString value |> Option.exists (String.IsNullOrWhiteSpace >> not) -> ()
            | _ -> invalidOp "Anthropic stop_sequence reason was missing its stop sequence"

            requireNoStopDetail "stop_details" delta
            ResponseStop(ModelTermination.Complete, Some false)
        | "tool_use" ->
            requireNoStopDetail "stop_sequence" delta
            requireNoStopDetail "stop_details" delta
            ResponseStop(ModelTermination.Complete, Some true)
        | "refusal" ->
            requireNoStopDetail "stop_sequence" delta
            RefusalStop(refusalDetail delta)
        | "max_tokens"
        | "model_context_window_exceeded" ->
            requireNoStopDetail "stop_sequence" delta
            requireNoStopDetail "stop_details" delta
            ResponseStop(ModelTermination.OutputLimit, None)
        | "pause_turn" -> invalidOp "Anthropic pause_turn requires unsupported server-tool continuation"
        | reason -> invalidOp ("unsupported Anthropic stop_reason: " + reason)

    let private updateStream state (root: JsonElement) =
        let requireStreaming () =
            if not state.started || state.stopped then
                invalidOp "Anthropic content event occurred outside an open message"

        match stringPropertyOr root "type" "" with
        | "message_start" ->
            if state.started then
                invalidOp "Anthropic stream started more than one message"

            let message =
                match tryProperty root "message" with
                | Some value when value.ValueKind = JsonValueKind.Object -> value
                | _ -> invalidOp "Anthropic message_start is missing its message"

            requiredNonBlank "message" "id" message |> ignore

            if requiredString "message" "role" message <> "assistant" then
                invalidOp "Anthropic streamed message role must be assistant"

            match tryProperty message "content" with
            | Some content when content.ValueKind = JsonValueKind.Array && content.GetArrayLength() = 0 -> ()
            | _ -> invalidOp "Anthropic message_start content must be empty"

            for field in [ "stop_reason"; "stop_sequence"; "stop_details" ] do
                if not (absentOrNull field message) then
                    invalidOp ("Anthropic message_start " + field + " must be null")

            let usage =
                match tryProperty message "usage" with
                | None -> state.usage
                | Some value when value.ValueKind = JsonValueKind.Null -> state.usage
                | Some value when value.ValueKind = JsonValueKind.Object -> updateUsage state.usage value
                | Some _ -> None

            { state with
                started = true
                usage = usage }
        | "content_block_start" ->
            requireStreaming ()

            if state.current.IsSome || state.sawMessageDelta then
                invalidOp "Anthropic content block started outside the content phase"

            let index = eventIndex root

            if index <> state.nextIndex then
                invalidOp "Anthropic content block indexes must be contiguous"

            let block =
                match tryProperty root "content_block" with
                | Some value when value.ValueKind = JsonValueKind.Object -> startBlock value
                | _ -> invalidOp "Anthropic content_block_start is missing its block"

            { state with
                current = Some(index, block) }
        | "content_block_delta" ->
            requireStreaming ()
            let index = eventIndex root

            let block =
                match state.current with
                | Some(currentIndex, block) when currentIndex = index -> block
                | _ -> invalidOp "Anthropic content delta has no matching started block"

            let delta =
                match tryProperty root "delta" with
                | Some value when value.ValueKind = JsonValueKind.Object -> value
                | _ -> invalidOp "Anthropic content_block_delta is missing its delta"

            { state with
                current = Some(index, applyDelta block delta) }
        | "content_block_stop" ->
            requireStreaming ()
            let index = eventIndex root

            let block =
                match state.current with
                | Some(currentIndex, block) when currentIndex = index -> block
                | _ -> invalidOp "Anthropic content block stop has no matching started block"

            { state with
                nextIndex = state.nextIndex + 1
                current = None
                blocks = finishBlock block :: state.blocks }
        | "message_delta" ->
            requireStreaming ()

            if state.current.IsSome then
                invalidOp "Anthropic message_delta arrived before the content block stopped"

            let delta =
                match tryProperty root "delta" with
                | Some value when value.ValueKind = JsonValueKind.Object -> value
                | _ -> invalidOp "Anthropic message_delta is missing its delta"

            let stop =
                match tryProperty delta "stop_reason" with
                | Some value when value.ValueKind = JsonValueKind.String ->
                    if state.stop.IsSome then
                        invalidOp "Anthropic stream reported more than one stop reason"

                    let reason =
                        JsonValue.stringOr (fun () -> invalidOp "Anthropic stop reason must not be null") value

                    Some(streamTermination delta reason)
                | Some value when value.ValueKind = JsonValueKind.Null ->
                    requireNoStopDetail "stop_sequence" delta
                    requireNoStopDetail "stop_details" delta
                    state.stop
                | None ->
                    requireNoStopDetail "stop_sequence" delta
                    requireNoStopDetail "stop_details" delta
                    state.stop
                | _ -> invalidOp "Anthropic stop_reason is malformed"

            let usage =
                match tryProperty root "usage" with
                | None -> state.usage
                | Some value when value.ValueKind = JsonValueKind.Null -> state.usage
                | Some value when value.ValueKind = JsonValueKind.Object -> updateUsage state.usage value
                | Some _ -> None

            { state with
                sawMessageDelta = true
                stop = stop
                usage = usage }
        | "message_stop" ->
            requireStreaming ()

            if state.current.IsSome then
                invalidOp "Anthropic message stopped with an open content block"

            if not state.sawMessageDelta || state.stop.IsNone then
                invalidOp "Anthropic message stopped without a stop reason"

            { state with stopped = true }
        | "error" ->
            let why =
                match
                    tryProperty root "error"
                    |> Option.bind (fun error -> tryProperty error "message")
                with
                | Some value -> JsonValue.tryString value |> Option.defaultValue "stream error"
                | _ -> "stream error"

            invalidOp ("Anthropic stream failed: " + why)
        | "ping" -> state
        | _ -> state

    let anthropicStreamReply
        (maxResponseBytes: int)
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (ct: Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let mutable stream =
                { started = false
                  nextIndex = 0
                  current = None
                  blocks = []
                  sawMessageDelta = false
                  stop = None
                  stopped = false
                  usage =
                    Some
                        { uncachedInput = 0L
                          output = 0L
                          cacheRead = 0L
                          cacheWrite = 0L } }

            let onData (payload: string) =
                use d = JsonDocument.Parse payload
                stream <- updateStream stream d.RootElement

            do!
                readSse
                    maxResponseBytes
                    url
                    (fun _ ->
                        Task.FromResult
                            { headers = headers
                              onUnauthorized = None })
                    body
                    false
                    (fun payload ->
                        onData payload
                        not stream.stopped)
                    ct

            if not stream.stopped then
                invalidOp "anthropic stream ended before message_stop"

            let termination, expectedToolUse, completedBlocks =
                match stream.stop with
                | Some(RefusalStop detail) -> invalidOp detail
                | Some(ResponseStop(termination, expectedToolUse)) ->
                    termination, expectedToolUse, stream.blocks |> List.rev |> List.toArray
                | None -> invalidOp "the Anthropic stop reason was checked above"

            let artifact =
                if completedBlocks.Length = 0 then
                    None
                else
                    Some(Json.serialize completedBlocks)

            let parts =
                match artifact with
                | None -> []
                | Some content ->
                    use doc = JsonDocument.Parse content

                    anthropicParts (doc.RootElement.EnumerateArray())
                    |> List.map (function
                        | AnthropicText text -> ModelContent(Text text)
                        | AnthropicCall(_, name, arguments) ->
                            ModelToolCall
                                { tool = ToolName name
                                  args = ToolArgs arguments })

            let hasToolUse =
                parts
                |> List.exists (function
                    | ModelToolCall _ -> true
                    | ModelContent _ -> false)

            match expectedToolUse with
            | Some expected when expected <> hasToolUse ->
                invalidOp "Anthropic stop_reason did not agree with client tool_use blocks"
            | _ -> ()

            let response =
                { parts = parts
                  artifact = artifact
                  termination = termination
                  usage = None }

            let observedUsage =
                stream.usage
                |> Option.bind (fun usage ->
                    if
                        usage.uncachedInput > 0L
                        || usage.output > 0L
                        || usage.cacheRead > 0L
                        || usage.cacheWrite > 0L
                    then
                        totalInputUsage usage
                        |> Option.map (fun totalInputTokens ->
                            { totalInputTokens = totalInputTokens
                              outputTokens = usage.output
                              cacheReadTokens = usage.cacheRead
                              cacheWriteTokens = usage.cacheWrite })
                    else
                        None)

            return
                observedUsage
                |> Option.map (fun observed -> ModelResponse.withUsage observed response)
                |> Option.defaultValue response
        }

    let anthropicBody
        (model: string)
        (system: string)
        (msgs: obj list)
        (tools: obj[])
        (maxTokens: int)
        (reasoningEffort: string option)
        : string =
        [ "model", box model
          "max_tokens", box maxTokens
          "stream", box true
          "messages", box (List.toArray msgs) ]
        @ (if system <> "" then [ "system", box system ] else [])
        @ (match reasoningEffort with
           | Some effort -> [ "output_config", box {| effort = effort |} ]
           | None -> [])
        @ (if tools.Length > 0 then [ "tools", box tools ] else [])
        |> Map.ofList
        |> Json.serialize

    let anthropicAuth (key: string) : (string * string) list =
        [ "x-api-key", key; "anthropic-version", "2023-06-01" ]

    let create
        (model: string)
        (baseUrl: string)
        (key: string)
        (maxResponseBytes: int)
        (blobs: BlobReader)
        (maxTokens: int)
        (reasoningEffort: string option)
        : ModelClient =
        { adapter = "anthropic"
          respond =
            fun prompt ct ->
                captureOutcome ct (fun () ->
                    task {
                        do! validateFrameBlobs blobs prompt
                        let! msgs = anthropicMessages blobs prompt.recent

                        let body =
                            anthropicBody
                                model
                                (renderSystem prompt)
                                msgs
                                (anthropicTools prompt.tools)
                                maxTokens
                                reasoningEffort

                        let! reply =
                            anthropicStreamReply
                                maxResponseBytes
                                (baseUrl.TrimEnd '/' + "/v1/messages")
                                (anthropicAuth key)
                                body
                                ct

                        return reply
                    }) }
