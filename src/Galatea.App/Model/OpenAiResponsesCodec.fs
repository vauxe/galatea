namespace Galatea.App

open System
open System.IO
open System.Net
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module OpenAiResponsesCodec =

    open ModelCommon

    [<Literal>]
    let chatGptBaseUrl = "https://chatgpt.com/backend-api/codex"

    let internal responsesContent (blobs: ContentStore) (content: ContentPart list) : Task<obj[]> =
        task {
            let! chunks =
                content
                |> List.map (partContent nativeInputText (responsesImg blobs))
                |> List.toArray
                |> Task.WhenAll

            return Array.concat chunks
        }

    let internal outputArtifact (message: Message) : JsonElement[] option =
        match message.artifact with
        | None -> None
        | Some artifact ->
            try
                use doc = JsonDocument.Parse artifact

                if doc.RootElement.ValueKind = JsonValueKind.Array then
                    Some [| for item in doc.RootElement.EnumerateArray() -> item.Clone() |]
                else
                    invalidOp "Responses continuation artifact must be an output array"
            with :? JsonException ->
                invalidOp "Responses continuation artifact is malformed"

    type internal OutputPart =
        | OutputText of string
        | OutputCall of callId: string * name: string * arguments: string

    type internal FunctionCallerIdentity =
        | DirectCaller
        | ProgramCaller of callerId: string

    let internal requiredString kind field (item: JsonElement) =
        match tryProp item field with
        | Some value when value.ValueKind = JsonValueKind.String -> value.GetString()
        | _ -> invalidOp (sprintf "Responses %s missing %s" kind field)

    let internal requiredCallString field item =
        let value = requiredString "function_call" field item

        if System.String.IsNullOrWhiteSpace value then
            invalidOp ("Responses function_call missing " + field)
        else
            value

    let internal outputStatus required kind (item: JsonElement) =
        match tryProp item "status" with
        | Some status when
            status.ValueKind = JsonValueKind.String
            && (status.GetString() = "in_progress"
                || status.GetString() = "completed"
                || status.GetString() = "incomplete")
            ->
            Some(status.GetString())
        | None when not required -> None
        | Some status when not required && status.ValueKind = JsonValueKind.Null -> None
        | _ -> invalidOp (sprintf "Responses %s status was malformed" kind)

    let internal requiredOutputId kind (item: JsonElement) =
        let id = requiredString kind "id" item

        if System.String.IsNullOrWhiteSpace id then
            invalidOp (sprintf "Responses %s missing id" kind)

        id

    let internal optionalOutputId kind (item: JsonElement) =
        match tryProp item "id" with
        | None -> None
        | Some itemId when itemId.ValueKind = JsonValueKind.Null -> None
        | Some itemId when
            itemId.ValueKind = JsonValueKind.String
            && not (System.String.IsNullOrWhiteSpace(itemId.GetString()))
            ->
            Some(itemId.GetString())
        | Some _ -> invalidOp (sprintf "Responses %s id was malformed" kind)

    let internal functionAttribution (item: JsonElement) =
        let optionalNonblank field =
            match tryProp item field with
            | None -> None
            | Some value when value.ValueKind = JsonValueKind.Null -> None
            | Some value when
                value.ValueKind = JsonValueKind.String
                && not (System.String.IsNullOrWhiteSpace(value.GetString()))
                ->
                Some(value.GetString())
            | Some _ -> invalidOp ("Responses function_call " + field + " was malformed")

        let caller =
            match tryProp item "caller" with
            | None -> None
            | Some value when value.ValueKind = JsonValueKind.Null -> None
            | Some value when value.ValueKind = JsonValueKind.Object ->
                match strProp value "type" "" with
                | "direct" -> Some DirectCaller
                | "program" ->
                    let callerId = requiredString "function_call caller" "caller_id" value

                    if System.String.IsNullOrWhiteSpace callerId then
                        invalidOp "Responses function_call caller missing caller_id"

                    Some(ProgramCaller callerId)
                | _ -> invalidOp "Responses function_call caller was malformed"
            | Some _ -> invalidOp "Responses function_call caller was malformed"

        optionalNonblank "namespace", caller

    let internal optionalMessagePhase (item: JsonElement) =
        match tryProp item "phase" with
        | None -> None
        | Some phase when phase.ValueKind = JsonValueKind.Null -> None
        | Some phase when
            phase.ValueKind = JsonValueKind.String
            && (phase.GetString() = "commentary" || phase.GetString() = "final_answer")
            ->
            Some(phase.GetString())
        | Some _ -> invalidOp "Responses assistant message phase was malformed"

    let internal dispatchableFunctionAttribution item =
        match functionAttribution item with
        | Some _, _ -> invalidOp "Responses namespaced function calls are not advertised or dispatchable"
        | None, Some(ProgramCaller _) -> invalidOp "Responses program-originated function calls are not dispatchable"
        | None, caller -> caller

    let internal validateOutputTextPart (part: JsonElement) =
        requiredString "output_text" "text" part |> ignore

        match tryProp part "annotations" with
        | Some annotations when annotations.ValueKind = JsonValueKind.Array -> ()
        | _ -> invalidOp "Responses output_text missing annotations"

        match tryProp part "logprobs" with
        | None -> ()
        | Some logprobs when logprobs.ValueKind = JsonValueKind.Null -> ()
        | Some logprobs when logprobs.ValueKind = JsonValueKind.Array -> ()
        | Some _ -> invalidOp "Responses output_text logprobs were malformed"

    let internal validateOutputContentPart (part: JsonElement) =
        if part.ValueKind <> JsonValueKind.Object then
            invalidOp "Responses output content part was malformed"

        match strProp part "type" "" with
        | "output_text" -> validateOutputTextPart part
        | "refusal" -> requiredString "refusal" "refusal" part |> ignore
        | kind -> invalidOp ("unsupported Responses output content type: " + kind)

    let internal validateReasoningItem (item: JsonElement) =
        let validateTextPart expectedType kind (part: JsonElement) =
            if part.ValueKind <> JsonValueKind.Object || strProp part "type" "" <> expectedType then
                invalidOp (sprintf "Responses reasoning %s was malformed" kind)

            requiredString ("reasoning " + kind) "text" part |> ignore

        match tryProp item "summary" with
        | Some summary when summary.ValueKind = JsonValueKind.Array ->
            summary.EnumerateArray() |> Seq.iter (validateTextPart "summary_text" "summary")
        | _ -> invalidOp "Responses reasoning item missing summary"

        match tryProp item "content" with
        | None -> ()
        | Some content when content.ValueKind = JsonValueKind.Null -> ()
        | Some content when content.ValueKind = JsonValueKind.Array ->
            content.EnumerateArray()
            |> Seq.iter (validateTextPart "reasoning_text" "content")
        | Some _ -> invalidOp "Responses reasoning content was malformed"

        match tryProp item "encrypted_content" with
        | None -> ()
        | Some encrypted when encrypted.ValueKind = JsonValueKind.Null -> ()
        | Some encrypted when encrypted.ValueKind = JsonValueKind.String -> ()
        | Some _ -> invalidOp "Responses reasoning encrypted_content was malformed"

        outputStatus false "reasoning" item |> ignore

    let internal requireReasoningContinuation (item: JsonElement) =
        validateReasoningItem item

        match tryProp item "encrypted_content" with
        | Some encrypted when
            encrypted.ValueKind = JsonValueKind.String
            && not (System.String.IsNullOrWhiteSpace(encrypted.GetString()))
            ->
            ()
        | _ -> invalidOp "stateless Responses reasoning item missing encrypted_content"

    let internal outputParts (items: seq<JsonElement>) =
        let items = List.ofSeq items

        let itemIds =
            [ for item in items do
                  match strProp item "type" "" with
                  | "message" -> yield requiredOutputId "message" item
                  | "reasoning" -> yield requiredOutputId "reasoning" item
                  | "function_call" ->
                      match optionalOutputId "function_call" item with
                      | Some id -> yield id
                      | None -> ()
                  | _ -> () ]

        if itemIds.Length <> (itemIds |> Set.ofList |> Set.count) then
            invalidOp "Responses output contains duplicate item ids"

        let parts =
            [ for item in items do
                  match strProp item "type" "" with
                  | "message" ->
                      outputStatus true "message" item |> ignore

                      if requiredString "message" "role" item <> "assistant" then
                          invalidOp "Responses output message role must be assistant"

                      optionalMessagePhase item |> ignore

                      let content =
                          match tryProp item "content" with
                          | Some value when value.ValueKind = JsonValueKind.Array -> value.EnumerateArray()
                          | _ -> invalidOp "Responses message missing content"

                      let text =
                          content
                          |> Seq.map (fun part ->
                              validateOutputContentPart part

                              match strProp part "type" "" with
                              | "output_text" -> requiredString "output_text" "text" part
                              | "refusal" -> requiredString "refusal" "refusal" part
                              | kind -> invalidOp ("unsupported Responses message content type: " + kind))
                          |> String.concat ""

                      if text <> "" then
                          yield OutputText text
                  | "function_call" ->
                      outputStatus false "function_call" item |> ignore
                      dispatchableFunctionAttribution item |> ignore

                      yield
                          OutputCall(
                              requiredCallString "call_id" item,
                              requiredCallString "name" item,
                              requiredCallString "arguments" item
                          )
                  | "reasoning" -> requireReasoningContinuation item
                  | kind -> invalidOp ("unsupported Responses output item type: " + kind) ]

        let callIds =
            parts
            |> List.choose (function
                | OutputCall(callId, _, _) -> Some callId
                | OutputText _ -> None)

        if callIds.Length <> (callIds |> Set.ofList |> Set.count) then
            invalidOp "Responses output contains duplicate function call ids"

        parts

    // The ChatGPT Codex backend emits the semantic item only on output_item.done. Its first-party client deliberately
    // accepts items without the public Responses API's ids, statuses, or annotations, so keep that wire decoder separate
    // instead of weakening the public API contract.
    let internal codexOutputParts (items: seq<JsonElement>) =
        let items = List.ofSeq items

        let itemIds =
            [ for item in items do
                  let kind = strProp item "type" ""

                  match kind with
                  | "message"
                  | "function_call"
                  | "reasoning" ->
                      match optionalOutputId kind item with
                      | Some id -> yield id
                      | None -> ()
                  | _ -> () ]

        if itemIds.Length <> (itemIds |> Set.ofList |> Set.count) then
            invalidOp "Codex Responses output contains duplicate item ids"

        let parts =
            [ for item in items do
                  match strProp item "type" "" with
                  | "message" ->
                      outputStatus false "message" item |> ignore

                      if requiredString "message" "role" item <> "assistant" then
                          invalidOp "Codex Responses output message role must be assistant"

                      optionalMessagePhase item |> ignore

                      let content =
                          match tryProp item "content" with
                          | Some value when value.ValueKind = JsonValueKind.Array -> value.EnumerateArray()
                          | _ -> invalidOp "Codex Responses message missing content"

                      let text =
                          content
                          |> Seq.map (fun part ->
                              if part.ValueKind <> JsonValueKind.Object then
                                  invalidOp "Codex Responses output content part was malformed"

                              match strProp part "type" "" with
                              | "output_text" -> requiredString "output_text" "text" part
                              | "refusal" -> requiredString "refusal" "refusal" part
                              | kind -> invalidOp ("unsupported Codex Responses message content type: " + kind))
                          |> String.concat ""

                      if text <> "" then
                          yield OutputText text
                  | "function_call" ->
                      outputStatus false "function_call" item |> ignore
                      dispatchableFunctionAttribution item |> ignore

                      yield
                          OutputCall(
                              requiredCallString "call_id" item,
                              requiredCallString "name" item,
                              requiredCallString "arguments" item
                          )
                  | "reasoning" -> requireReasoningContinuation item
                  | kind -> invalidOp ("unsupported Codex Responses output item type: " + kind) ]

        let callIds =
            parts
            |> List.choose (function
                | OutputCall(callId, _, _) -> Some callId
                | OutputText _ -> None)

        if callIds.Length <> (callIds |> Set.ofList |> Set.count) then
            invalidOp "Codex Responses output contains duplicate function call ids"

        parts

    let internal acceptedParts (content: MessagePart list) =
        [ for part in content do
              match part with
              | MessagePart.Content(Text text) when text <> "" -> yield OutputText text
              | MessagePart.Content(Text _) -> ()
              | MessagePart.Content(Referenced reference) -> yield OutputText(ContentRef.render reference)
              | MessagePart.Content(Image _) ->
                  invalidOp "OpenAI Responses cannot represent an assistant-authored image"
              | MessagePart.ToolCall call ->
                  let (ToolName name) = call.contract.name
                  let (ToolArgs args) = call.args
                  yield OutputCall("", name, args)
              | MessagePart.ToolResult _ -> invalidOp "an agent message cannot contain a tool result" ]

    let internal semanticPart =
        function
        | OutputText text -> OutputText text
        | OutputCall(_, name, arguments) -> OutputCall("", name, arguments)

    let internal responsesInputWith
        decodeOutput
        (artifactItem: JsonElement -> obj)
        (blobs: ContentStore)
        (recent: Message list)
        : Task<obj list> =
        task {
            let out = System.Collections.Generic.List<obj>()

            let callIds = System.Collections.Generic.Dictionary<ToolCallId, string>()

            for t in prepare recent do
                match t.role with
                | Agent ->
                    let semanticCalls = callsOf t.content

                    match outputArtifact t with
                    | Some items ->
                        let nativeParts = decodeOutput items

                        let nativeCalls =
                            nativeParts
                            |> List.choose (function
                                | OutputCall(callId, name, arguments) -> Some(callId, name, arguments)
                                | OutputText _ -> None)

                        if List.length semanticCalls <> List.length nativeCalls then
                            invalidOp "Responses continuation does not match the accepted tool calls"

                        for (id, expectedName, expectedArgs), (callId, name, args) in List.zip semanticCalls nativeCalls do
                            if name <> expectedName || args <> expectedArgs then
                                invalidOp "Responses continuation does not match the accepted tool call"

                            callIds.Add(id, callId)

                        let expected = acceptedParts t.content
                        let actual = nativeParts |> List.map semanticPart

                        let explicitEmpty = expected = [ OutputText "(empty reply)" ] && List.isEmpty actual

                        if not explicitEmpty && expected <> actual then
                            invalidOp "Responses continuation does not match the accepted Agent content"

                        for item in items do
                            out.Add(artifactItem item)

                        if explicitEmpty then
                            out.Add(
                                box
                                    {| ``type`` = "message"
                                       role = "assistant"
                                       content = "(empty reply)" |}
                            )
                    | None ->
                        let pendingCalls = System.Collections.Generic.Queue<_>(semanticCalls)

                        for part in acceptedParts t.content do
                            match part with
                            | OutputText text ->
                                out.Add(
                                    box
                                        {| ``type`` = "message"
                                           role = "assistant"
                                           content = text |}
                                )
                            | OutputCall(_, name, args) ->
                                let id, expectedName, expectedArgs = pendingCalls.Dequeue()

                                if expectedName <> name || expectedArgs <> args then
                                    invalidOp "Responses accepted tool-call projection changed order"

                                out.Add(
                                    box
                                        {| ``type`` = "function_call"
                                           call_id = wireId id
                                           name = name
                                           arguments = args |}
                                )
                | Tool ->
                    for id, o in resultsOf t.content do
                        let! output = responsesContent blobs (ToolOutcome.project o)

                        let callId =
                            match callIds.TryGetValue id with
                            | true, value -> value
                            | _ -> wireId id

                        out.Add(
                            box
                                {| ``type`` = "function_call_output"
                                   call_id = callId
                                   output = output |}
                        )
                | User _ ->
                    let! parts = responsesContent blobs (contentOf t.content)

                    out.Add(
                        box
                            {| ``type`` = "message"
                               role = "user"
                               content = parts |}
                    )

            return List.ofSeq out
        }

    let responsesInput (blobs: ContentStore) (recent: Message list) : Task<obj list> =
        responsesInputWith outputParts (fun item -> box item) blobs recent

    let internal withoutItemId (item: JsonElement) : obj =
        match JsonNode.Parse(item.GetRawText()) with
        | :? JsonObject as clone ->
            clone.Remove "id" |> ignore
            box clone
        | _ -> invalidOp "Responses continuation item must be an object"

    let chatGptInput (blobs: ContentStore) (recent: Message list) : Task<obj list> =
        responsesInputWith codexOutputParts withoutItemId blobs recent

    let responsesTools (catalog: ToolCatalogView) : obj[] =
        catalog.tools
        |> List.map (fun (s: ToolDefinition) ->
            let (ToolName n) = s.tool in

            box
                {| ``type`` = "function"
                   name = n
                   description = s.description
                   parameters = schemaObj s
                   strict = false |})
        |> List.toArray

    type internal ResponsesDialect =
        | PublicApi
        | ChatGptStandard
        | ChatGptLite

    // Build the body with an EXPLICIT prompt_cache_key. The key is a cache-ROUTING hint: requests sharing it route together
    // for better cache locality. The api-key path derives it from the frame (see responsesBody); the openai-chatgpt path
    // passes a per-session id, so heavily-parallel instances get DISTINCT keys and don't contend on one routing key.
    let internal responsesBodyWith
        (dialect: ResponsesDialect)
        (cacheKey: string)
        (model: string)
        (instructions: string)
        (input: obj list)
        (tools: obj[])
        (maxTokens: int option)
        (reasoningEffort: string option)
        : string =
        let wireReasoningEffort =
            match dialect, reasoningEffort with
            // Ultra is Codex's client-side proactive multi-agent mode; the ChatGPT backend receives Max.
            | ChatGptStandard, Some "ultra"
            | ChatGptLite, Some "ultra" -> Some "max"
            | _ -> reasoningEffort

        let bodyInput =
            match dialect with
            | ChatGptLite ->
                box
                    {| ``type`` = "additional_tools"
                       role = "developer"
                       tools = tools |}
                :: input
            | PublicApi
            | ChatGptStandard -> input

        [ "model", box model
          "input", box (List.toArray bodyInput)
          "store", box false
          "stream", box true
          // Stateless continuation requires every reasoning item to return with encrypted_content
          // (requireReasoningContinuation rejects the replay otherwise). Responses now returns it by default with
          // store:false; keeping the accepted explicit include also matches the first-party Codex request contract.
          "include", box [| "reasoning.encrypted_content" |]
          "prompt_cache_key", box cacheKey ]
        @ (if instructions <> "" && dialect <> ChatGptLite then
               [ "instructions", box instructions ]
           else
               [])
        @ (match maxTokens with
           | Some n -> [ "max_output_tokens", box n ]
           | None -> [])
        @ (match dialect, wireReasoningEffort with
           | ChatGptLite, Some effort ->
               [ "reasoning",
                 box
                     {| effort = effort
                        context = "all_turns" |} ]
           | ChatGptLite, None -> [ "reasoning", box {| context = "all_turns" |} ]
           | _, Some effort -> [ "reasoning", box {| effort = effort |} ]
           | _, None -> [])
        @ (if tools.Length > 0 && dialect <> ChatGptLite then
               [ "tools", box tools ]
           else
               [])
        @ (match dialect with
           | ChatGptStandard -> [ "tool_choice", box "auto"; "parallel_tool_calls", box true ]
           | ChatGptLite -> [ "tool_choice", box "auto"; "parallel_tool_calls", box false ]
           | PublicApi when tools.Length > 0 -> [ "tool_choice", box "auto" ]
           | PublicApi -> [])
        |> Map.ofList
        |> Json.serialize

    // The default: a stable prompt_cache_key derived from the standing frame (used by the api-key Responses path).
    let responsesBody
        (model: string)
        (instructions: string)
        (input: obj list)
        (tools: obj[])
        (maxTokens: int option)
        (reasoningEffort: string option)
        : string =
        responsesBodyWith PublicApi (cacheKeyOf instructions) model instructions input tools maxTokens reasoningEffort

    [<Literal>]
    let internal codexTurnStateHeader = "x-codex-turn-state"

    let internal parseWebSocketRequest (body: string) =
        match JsonNode.Parse body with
        | :? JsonObject as request ->
            match request["input"] with
            | :? JsonArray as input -> request, input |> Seq.toArray
            | _ -> invalidOp "Responses WebSocket request missing input"
        | _ -> invalidOp "Responses WebSocket request must be an object"

    let internal websocketRequestPropertiesMatch (previous: JsonObject) (current: JsonObject) =
        let isModelProperty name =
            name <> "input" && name <> "stream_options" && name <> "client_metadata"

        let previousProperties =
            previous
            |> Seq.filter (fun property -> isModelProperty property.Key)
            |> Seq.toArray

        let currentCount =
            current
            |> Seq.filter (fun property -> isModelProperty property.Key)
            |> Seq.length

        previousProperties.Length = currentCount
        && previousProperties
           |> Array.forall (fun property ->
               let mutable currentValue = null

               current.TryGetPropertyValue(property.Key, &currentValue)
               && JsonNode.DeepEquals(property.Value, currentValue))

    let internal websocketOutputItem (raw: string) =
        match JsonNode.Parse raw with
        | :? JsonObject as item ->
            // ChatGPT continuation requests omit provider item ids on store=false, matching Codex.
            item.Remove "id" |> ignore
            item :> JsonNode
        | _ -> invalidOp "Codex Responses completed output item was malformed"

    // Pure request preparation mirrors Codex's WebSocket v2 reuse rule. The saved body is always the full logical
    // request; previous_response_id is only a transport compression hint when the current input starts with the exact
    // prior request plus its completed output items.
    let internal prepareWebSocketRequest
        (lite: bool)
        (turnState: string option)
        (body: string)
        (previous: (string * string * string list) option)
        : string =
        let request, currentInput = parseWebSocketRequest body

        let incrementalInput =
            previous
            |> Option.bind (fun (previousBody, responseId, responseItems) ->
                let previousRequest, previousInput = parseWebSocketRequest previousBody

                if
                    System.String.IsNullOrWhiteSpace responseId
                    || not (websocketRequestPropertiesMatch previousRequest request)
                then
                    None
                else
                    let baseline =
                        Array.append previousInput (responseItems |> List.map websocketOutputItem |> List.toArray)

                    if currentInput.Length < baseline.Length then
                        None
                    elif
                        Array.forall2
                            (fun expected actual -> JsonNode.DeepEquals(expected, actual))
                            baseline
                            (Array.take baseline.Length currentInput)
                    then
                        Some(responseId, currentInput[baseline.Length ..])
                    else
                        None)

        request["type"] <- JsonValue.Create "response.create"

        match incrementalInput with
        | Some(responseId, input) ->
            request["previous_response_id"] <- JsonValue.Create responseId
            let delta = JsonArray()

            for item in input do
                delta.Add(if isNull item then null else item.DeepClone())

            request["input"] <- delta
        | None -> ()

        let metadata = JsonObject()
        let sessionId = request["prompt_cache_key"].GetValue<string>()
        metadata["session_id"] <- JsonValue.Create sessionId
        metadata["thread_id"] <- JsonValue.Create sessionId

        if lite then
            metadata["ws_request_header_x_openai_internal_codex_responses_lite"] <- JsonValue.Create "true"

        match turnState with
        | Some value -> metadata[codexTurnStateHeader] <- JsonValue.Create value
        | None -> ()

        request["client_metadata"] <- metadata

        request.ToJsonString()

    let internal extractWith decodeOutput (txt: string) : ModelResponse =
        use doc = JsonDocument.Parse txt

        let outputElement =
            match tryProp doc.RootElement "output" with
            | Some output when output.ValueKind = JsonValueKind.Array -> output
            | _ -> failwith "Responses response missing output"

        let parts =
            decodeOutput (outputElement.EnumerateArray())
            |> List.map (function
                | OutputText text -> ModelContent(Text text)
                | OutputCall(_, name, arguments) ->
                    ModelToolCall
                        { tool = ToolName name
                          args = ToolArgs arguments })

        { parts = parts
          artifact =
            if outputElement.GetArrayLength() = 0 then
                None
            else
                Some(outputElement.GetRawText())
          termination = ModelTermination.Complete
          usage = None }

    let extractResponses (txt: string) : ModelResponse = extractWith outputParts txt
