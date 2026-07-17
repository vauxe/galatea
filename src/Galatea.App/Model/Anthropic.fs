namespace Galatea.App

open System
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module Anthropic =

    open ModelCommon

    let private anthropicToolResultContent (blobs: BlobStore) (o: ToolOutcome) : Task<obj> =
        task {
            match o with
            | Refused(refusal: ToolRefusal) -> return box ("refused — " + ToolOutcome.refusalText refusal)
            | Uncertain _ -> return box (ModelCommon.outcomeWireText o)
            | Returned returned when
                returned.content
                |> List.exists (function
                    | Image _ -> true
                    | _ -> false)
                ->
                let! chunks =
                    returned.content
                    |> List.map (partContent nativeText (anthropicImg blobs))
                    |> List.toArray
                    |> Task.WhenAll

                return box (Array.concat chunks)
            | Returned returned -> return box (Format.partsText returned.content)
        }

    type private AnthropicPart =
        | AnthropicText of string
        | AnthropicCall of id: string * name: string * arguments: string

    let private requiredString kind field (block: JsonElement) =
        match tryProp block field with
        | Some value when value.ValueKind = JsonValueKind.String -> value.GetString()
        | _ -> invalidOp (sprintf "Anthropic %s block missing %s" kind field)

    let private requiredNonBlank kind field block =
        let value = requiredString kind field block

        if String.IsNullOrWhiteSpace value then
            invalidOp (sprintf "Anthropic %s block missing %s" kind field)
        else
            value

    let private requireDirectCaller (block: JsonElement) =
        match tryProp block "caller" with
        | None -> ()
        | Some caller when caller.ValueKind = JsonValueKind.Null -> ()
        | Some caller when caller.ValueKind = JsonValueKind.Object && strProp caller "type" "" = "direct" -> ()
        | _ -> invalidOp "Anthropic tool_use caller must be direct"

    let private artifactBlocks (message: Message) : JsonElement[] option =
        match message.artifact with
        | None -> None
        | Some artifact ->
            try
                use doc = JsonDocument.Parse artifact

                if doc.RootElement.ValueKind = JsonValueKind.Array then
                    Some [| for block in doc.RootElement.EnumerateArray() -> block.Clone() |]
                else
                    invalidOp "Anthropic continuation artifact must be a content array"
            with :? JsonException ->
                invalidOp "Anthropic continuation artifact is malformed"

    let private anthropicParts (blocks: seq<JsonElement>) =
        let parts =
            [ for block in blocks do
                  match strProp block "type" "" with
                  | "text" ->
                      let text = requiredString "text" "text" block

                      if text <> "" then
                          yield AnthropicText text
                  | "tool_use" ->
                      requireDirectCaller block

                      let input =
                          match tryProp block "input" with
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

    let private acceptedParts content =
        [ for part in content do
              match part with
              | MessagePart.Content(Text text) when text <> "" -> yield AnthropicText text
              | MessagePart.Content(Text _) -> ()
              | MessagePart.Content(Referenced reference) -> yield AnthropicText(ContentRef.render reference)
              | MessagePart.Content(Image _) -> invalidOp "Anthropic cannot represent an assistant-authored image"
              | MessagePart.ToolCall call ->
                  let (ToolName name) = call.contract.name
                  let (ToolArgs args) = call.args
                  yield AnthropicCall("", name, args)
              | MessagePart.ToolResult _ -> invalidOp "an agent message cannot contain a tool result" ]

    let private semanticPart =
        function
        | AnthropicText text -> AnthropicText text
        | AnthropicCall(_, name, arguments) -> AnthropicCall("", name, arguments)

    let anthropicMessages (blobs: BlobStore) (recent: Message list) : Task<obj list> =
        task {
            let partOf = partContent nativeText (anthropicImg blobs)
            let entries = Collections.Generic.List<string * obj[]>()
            let callIds = Collections.Generic.Dictionary<ToolCallId, string>()

            for t in prepare recent do
                match t.role with
                | Agent ->
                    let blocks = Collections.Generic.List<obj>()
                    let semanticCalls = callsOf t.content

                    match artifactBlocks t with
                    | Some wireBlocks ->
                        let nativeParts = anthropicParts wireBlocks

                        let nativeCalls =
                            nativeParts
                            |> List.choose (function
                                | AnthropicCall(id, name, arguments) -> Some(id, name, arguments)
                                | AnthropicText _ -> None)

                        if semanticCalls.Length <> nativeCalls.Length then
                            invalidOp "Anthropic continuation does not match the accepted tool calls"

                        for (semanticId, expectedName, expectedArgs), (providerId, name, args) in
                            List.zip semanticCalls nativeCalls do
                            if name <> expectedName || args <> expectedArgs then
                                invalidOp "Anthropic continuation does not match the accepted tool call"

                            callIds.Add(semanticId, providerId)

                        let expected = acceptedParts t.content
                        let actual = nativeParts |> List.map semanticPart

                        let explicitEmpty =
                            expected = [ AnthropicText "(empty reply)" ] && List.isEmpty actual

                        if not explicitEmpty && expected <> actual then
                            invalidOp "Anthropic continuation does not match the accepted Agent content"

                        for block in wireBlocks do
                            blocks.Add(box block)

                        if explicitEmpty then
                            blocks.Add(nativeText "(empty reply)")
                    | None ->
                        for part in t.content do
                            match part with
                            | MessagePart.Content content ->
                                let! rendered = partOf content

                                for block in rendered do
                                    blocks.Add block
                            | MessagePart.ToolCall call ->
                                let (ToolName name) = call.contract.name
                                let (ToolArgs args) = call.args

                                blocks.Add(
                                    box
                                        {| ``type`` = "tool_use"
                                           id = wireId call.id
                                           name = name
                                           caller = {| ``type`` = "direct" |}
                                           input = argsObj args |}
                                )
                            | MessagePart.ToolResult _ -> invalidOp "an agent message cannot contain a tool result"

                    entries.Add("assistant", blocks.ToArray())
                | Tool ->
                    let trs = Collections.Generic.List<obj>()

                    for id, o in resultsOf t.content do
                        let! content = anthropicToolResultContent blobs o

                        let toolUseId =
                            match callIds.TryGetValue id with
                            | true, value -> value
                            | _ -> wireId id

                        match o with
                        | Returned _ ->
                            trs.Add(
                                box
                                    {| ``type`` = "tool_result"
                                       tool_use_id = toolUseId
                                       content = content |}
                            )
                        | Refused _
                        | Uncertain _ ->
                            trs.Add(
                                box
                                    {| ``type`` = "tool_result"
                                       tool_use_id = toolUseId
                                       content = content
                                       is_error = true |}
                            )

                    entries.Add("user", trs.ToArray())
                | User _ ->
                    let! parts = contentOf t.content |> List.map partOf |> List.toArray |> Task.WhenAll
                    entries.Add("user", Array.concat parts)

            // A Tool entry always immediately follows its Agent reply (Core projection), so within a merged
            // user-role group tool results already lead in natural order.
            let groups =
                ([], List.ofSeq entries)
                ||> List.fold (fun acc (role, content) ->
                    match acc with
                    | (pr, items) :: rest when pr = role -> (pr, content :: items) :: rest
                    | _ -> (role, [ content ]) :: acc)
                |> List.rev
                |> List.map (fun (role, items) -> role, List.rev items)

            return
                groups
                |> List.map (fun (role, items) ->
                    box
                        {| role = role
                           content = Array.concat items |})
        }

    let anthropicTools (catalog: ToolCatalogView) : obj[] =
        catalog.tools
        |> List.map (fun (s: ToolDefinition) ->
            let (ToolName n) = s.tool in

            box
                {| name = n
                   description = s.description
                   input_schema = schemaObj s |})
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
        { input: int
          output: int
          cacheRead: int
          cacheWrite: int }

    type private AnthropicStream =
        { started: bool
          nextIndex: int
          current: (int * AnthropicBlock) option
          blocks: obj list
          sawMessageDelta: bool
          stop: AnthropicStop option
          stopped: bool
          usage: AnthropicUsage }

    let private fragments value = if value = "" then [] else [ value ]

    let private completed fragments =
        fragments |> List.rev |> String.concat ""

    let private startBlock (block: JsonElement) =
        let source = block.Clone()

        match strProp block "type" "" with
        | "text" -> TextBlock(source, fragments (requiredString "text" "text" block))
        | "tool_use" ->
            requireDirectCaller block

            let initialInput =
                match tryProp block "input" with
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
        match block, strProp delta "type" "" with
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
            block.Add(field.Name, box (field.Value.Clone()))

        for name, value in replacements do
            block.[name] <- value

        box block

    let private finishBlock =
        function
        | TextBlock(source, text) -> replaceBlockFields source [ "text", box (completed text) ]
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

            replaceBlockFields source [ "input", argsObj arguments ]
        | ThinkingBlock(source, thinking, signature) ->
            let signature =
                signature
                |> Option.defaultWith (fun () -> invalidOp "Anthropic thinking block missing signature")

            replaceBlockFields source [ "thinking", box (completed thinking); "signature", box signature ]
        | RedactedThinkingBlock source -> box source

    let private eventIndex (root: JsonElement) =
        match tryProp root "index" with
        | Some value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, index when index >= 0 -> index
            | _ -> invalidOp "Anthropic stream event has an invalid content block index"
        | _ -> invalidOp "Anthropic stream event is missing a content block index"

    let private usageValue name current (usage: JsonElement) =
        match tryProp usage name with
        | Some value when value.ValueKind = JsonValueKind.Number -> intProp usage name
        | Some value when value.ValueKind = JsonValueKind.Null -> current
        | Some _ -> invalidOp ("Anthropic usage field is malformed: " + name)
        | None -> current

    let private absentOrNull field (element: JsonElement) =
        match tryProp element field with
        | None -> true
        | Some value -> value.ValueKind = JsonValueKind.Null

    let private requireNoStopDetail field (delta: JsonElement) =
        if not (absentOrNull field delta) then
            invalidOp ("Anthropic " + field + " contradicted stop_reason")

    let private refusalDetail (delta: JsonElement) =
        match tryProp delta "stop_details" with
        | None -> "Anthropic response was refused"
        | Some details when details.ValueKind = JsonValueKind.Null -> "Anthropic response was refused"
        | Some details when details.ValueKind = JsonValueKind.Object ->
            if strProp details "type" "" <> "refusal" then
                invalidOp "Anthropic refusal stop_details type was malformed"

            let optionalString field =
                match tryProp details field with
                | None -> None
                | Some value when value.ValueKind = JsonValueKind.Null -> None
                | Some value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
                | Some _ -> invalidOp ("Anthropic refusal stop_details " + field + " was malformed")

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
            match tryProp delta "stop_sequence" with
            | Some value when
                value.ValueKind = JsonValueKind.String
                && not (String.IsNullOrWhiteSpace(value.GetString()))
                ->
                ()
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

        match strProp root "type" "" with
        | "message_start" ->
            if state.started then
                invalidOp "Anthropic stream started more than one message"

            let message =
                match tryProp root "message" with
                | Some value when value.ValueKind = JsonValueKind.Object -> value
                | _ -> invalidOp "Anthropic message_start is missing its message"

            requiredNonBlank "message" "id" message |> ignore

            if requiredString "message" "role" message <> "assistant" then
                invalidOp "Anthropic streamed message role must be assistant"

            match tryProp message "content" with
            | Some content when content.ValueKind = JsonValueKind.Array && content.GetArrayLength() = 0 -> ()
            | _ -> invalidOp "Anthropic message_start content must be empty"

            for field in [ "stop_reason"; "stop_sequence"; "stop_details" ] do
                if not (absentOrNull field message) then
                    invalidOp ("Anthropic message_start " + field + " must be null")

            let usage =
                match tryProp message "usage" with
                | Some value when value.ValueKind = JsonValueKind.Object ->
                    { input = usageValue "input_tokens" state.usage.input value
                      output = usageValue "output_tokens" state.usage.output value
                      cacheRead = usageValue "cache_read_input_tokens" state.usage.cacheRead value
                      cacheWrite = usageValue "cache_creation_input_tokens" state.usage.cacheWrite value }
                | _ -> state.usage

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
                match tryProp root "content_block" with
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
                match tryProp root "delta" with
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
                match tryProp root "delta" with
                | Some value when value.ValueKind = JsonValueKind.Object -> value
                | _ -> invalidOp "Anthropic message_delta is missing its delta"

            let stop =
                match tryProp delta "stop_reason" with
                | Some value when value.ValueKind = JsonValueKind.String ->
                    if state.stop.IsSome then
                        invalidOp "Anthropic stream reported more than one stop reason"

                    Some(streamTermination delta (value.GetString()))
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
                match tryProp root "usage" with
                | Some value when value.ValueKind = JsonValueKind.Object ->
                    { input = usageValue "input_tokens" state.usage.input value
                      output = usageValue "output_tokens" state.usage.output value
                      cacheRead = usageValue "cache_read_input_tokens" state.usage.cacheRead value
                      cacheWrite = usageValue "cache_creation_input_tokens" state.usage.cacheWrite value }
                | _ -> state.usage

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
                match tryProp root "error" |> Option.bind (fun error -> tryProp error "message") with
                | Some value when value.ValueKind = JsonValueKind.String -> value.GetString()
                | _ -> "stream error"

            invalidOp ("Anthropic stream failed: " + why)
        | "ping" -> state
        | _ -> state

    let anthropicStreamReply
        (maxResponseBytes: int)
        (reportUsage: string -> unit)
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
                    { input = 0
                      output = 0
                      cacheRead = 0
                      cacheWrite = 0 } }

            let onData (payload: string) =
                use d = JsonDocument.Parse payload
                stream <- updateStream stream d.RootElement

            do!
                readSse
                    maxResponseBytes
                    url
                    headers
                    body
                    false
                    (fun payload ->
                        onData payload
                        not stream.stopped)
                    ct

            if not stream.stopped then
                failwith "anthropic stream ended before message_stop"

            let usage = stream.usage

            if
                usage.input > 0
                || usage.output > 0
                || usage.cacheRead > 0
                || usage.cacheWrite > 0
            then
                reportUsage (formatUsage usage.input usage.output usage.cacheRead usage.cacheWrite)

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

            return
                { parts = parts
                  artifact = artifact
                  termination = termination }
        }

    let anthropicBody
        (model: string)
        (system: string)
        (msgs: obj list)
        (tools: obj[])
        (maxTokens: int)
        (automaticCaching: bool)
        (reasoningEffort: string option)
        : string =
        [ "model", box model
          "max_tokens", box maxTokens
          "stream", box true
          "messages", box (List.toArray msgs) ]
        @ (if system <> "" then [ "system", box system ] else [])
        @ (if automaticCaching then
               [ "cache_control", box {| ``type`` = "ephemeral" |} ]
           else
               [])
        @ (match reasoningEffort with
           | Some effort -> [ "output_config", box {| effort = effort |} ]
           | None -> [])
        @ (if tools.Length > 0 then [ "tools", box tools ] else [])
        |> Map.ofList
        |> Json.serialize

    let isOfficialAnthropic (baseUrl: string) : bool =
        match Uri.TryCreate(baseUrl, UriKind.Absolute) with
        | true, u ->
            u.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase)
            || u.Host.Equals("anthropic.com", StringComparison.OrdinalIgnoreCase)
        | _ -> false

    let anthropicAuth (baseUrl: string) (key: string) : (string * string) list =
        [ if isOfficialAnthropic baseUrl then
              "x-api-key", key
          else
              "Authorization", "Bearer " + key
          "anthropic-version", "2023-06-01" ]

    let create
        (model: string)
        (baseUrl: string)
        (key: string)
        (maxResponseBytes: int)
        (blobs: BlobStore)
        (maxTokens: int)
        (reasoningEffort: string option)
        (reportUsage: string -> unit)
        : ModelClient =
        let automaticCaching = isOfficialAnthropic baseUrl

        { binding = modelBinding "anthropic" model baseUrl key
          respond =
            fun prompt ct ->
                task {
                    do! validateFrameBlobs blobs prompt
                    let! msgs = anthropicMessages blobs prompt.recent

                    let body =
                        anthropicBody
                            model
                            (renderSystem prompt)
                            msgs
                            (anthropicTools prompt.catalog)
                            maxTokens
                            automaticCaching
                            reasoningEffort

                    let! reply =
                        anthropicStreamReply
                            maxResponseBytes
                            reportUsage
                            (baseUrl.TrimEnd '/' + "/v1/messages")
                            (anthropicAuth baseUrl key)
                            body
                            ct

                    return reply
                } }
