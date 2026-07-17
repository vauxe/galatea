namespace Galatea.App

open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module OpenAiResponses =

    open ModelCommon

    let private responsesContent (blobs: BlobStore) (content: ContentPart list) : Task<obj[]> =
        task {
            let! chunks =
                content
                |> List.map (partContent nativeInputText (responsesImg blobs))
                |> List.toArray
                |> Task.WhenAll

            return Array.concat chunks
        }

    let private outputArtifact (message: Message) : JsonElement[] option =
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

    type private OutputPart =
        | OutputText of string
        | OutputCall of callId: string * name: string * arguments: string

    type private FunctionCallerIdentity =
        | DirectCaller
        | ProgramCaller of callerId: string

    let private requiredString kind field (item: JsonElement) =
        match tryProp item field with
        | Some value when value.ValueKind = JsonValueKind.String -> value.GetString()
        | _ -> invalidOp (sprintf "Responses %s missing %s" kind field)

    let private requiredCallString field item =
        let value = requiredString "function_call" field item

        if System.String.IsNullOrWhiteSpace value then
            invalidOp ("Responses function_call missing " + field)
        else
            value

    let private outputStatus required kind (item: JsonElement) =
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

    let private requiredOutputId kind (item: JsonElement) =
        let id = requiredString kind "id" item

        if System.String.IsNullOrWhiteSpace id then
            invalidOp (sprintf "Responses %s missing id" kind)

        id

    let private optionalOutputId kind (item: JsonElement) =
        match tryProp item "id" with
        | None -> None
        | Some itemId when itemId.ValueKind = JsonValueKind.Null -> None
        | Some itemId when
            itemId.ValueKind = JsonValueKind.String
            && not (System.String.IsNullOrWhiteSpace(itemId.GetString()))
            ->
            Some(itemId.GetString())
        | Some _ -> invalidOp (sprintf "Responses %s id was malformed" kind)

    let private functionAttribution (item: JsonElement) =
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

    let private optionalMessagePhase (item: JsonElement) =
        match tryProp item "phase" with
        | None -> None
        | Some phase when phase.ValueKind = JsonValueKind.Null -> None
        | Some phase when
            phase.ValueKind = JsonValueKind.String
            && (phase.GetString() = "commentary" || phase.GetString() = "final_answer")
            ->
            Some(phase.GetString())
        | Some _ -> invalidOp "Responses assistant message phase was malformed"

    let private dispatchableFunctionAttribution item =
        match functionAttribution item with
        | Some _, _ -> invalidOp "Responses namespaced function calls are not advertised or dispatchable"
        | None, Some(ProgramCaller _) -> invalidOp "Responses program-originated function calls are not dispatchable"
        | None, caller -> caller

    let private validateOutputTextPart (part: JsonElement) =
        requiredString "output_text" "text" part |> ignore

        match tryProp part "annotations" with
        | Some annotations when annotations.ValueKind = JsonValueKind.Array -> ()
        | _ -> invalidOp "Responses output_text missing annotations"

        match tryProp part "logprobs" with
        | None -> ()
        | Some logprobs when logprobs.ValueKind = JsonValueKind.Null -> ()
        | Some logprobs when logprobs.ValueKind = JsonValueKind.Array -> ()
        | Some _ -> invalidOp "Responses output_text logprobs were malformed"

    let private validateOutputContentPart (part: JsonElement) =
        if part.ValueKind <> JsonValueKind.Object then
            invalidOp "Responses output content part was malformed"

        match strProp part "type" "" with
        | "output_text" -> validateOutputTextPart part
        | "refusal" -> requiredString "refusal" "refusal" part |> ignore
        | kind -> invalidOp ("unsupported Responses output content type: " + kind)

    let private validateReasoningItem (item: JsonElement) =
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

    let private requireReasoningContinuation (item: JsonElement) =
        validateReasoningItem item

        match tryProp item "encrypted_content" with
        | Some encrypted when
            encrypted.ValueKind = JsonValueKind.String
            && not (System.String.IsNullOrWhiteSpace(encrypted.GetString()))
            ->
            ()
        | _ -> invalidOp "stateless Responses reasoning item missing encrypted_content"

    let private outputParts (items: seq<JsonElement>) =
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

    let private acceptedParts (content: MessagePart list) =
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

    let private semanticPart =
        function
        | OutputText text -> OutputText text
        | OutputCall(_, name, arguments) -> OutputCall("", name, arguments)

    let responsesInput (blobs: BlobStore) (recent: Message list) : Task<obj list> =
        task {
            let out = System.Collections.Generic.List<obj>()

            let callIds = System.Collections.Generic.Dictionary<ToolCallId, string>()

            for t in prepare recent do
                match t.role with
                | Agent ->
                    let semanticCalls = callsOf t.content

                    match outputArtifact t with
                    | Some items ->
                        let nativeParts = outputParts items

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
                            out.Add(box item)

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

    // Build the body with an EXPLICIT prompt_cache_key. The key is a cache-ROUTING hint: requests sharing it route together
    // for better cache locality. The api-key path derives it from the frame (see responsesBody); the openai-chatgpt path
    // passes a per-session id, so heavily-parallel instances get DISTINCT keys and don't contend on one routing key.
    let responsesBodyWith
        (cacheKey: string)
        (model: string)
        (instructions: string)
        (input: obj list)
        (tools: obj[])
        (maxTokens: int option)
        (reasoningEffort: string option)
        : string =
        [ "model", box model
          "input", box (List.toArray input)
          "store", box false
          "stream", box true
          // Stateless continuation requires every reasoning item to return with encrypted_content
          // (requireReasoningContinuation rejects the replay otherwise), so request it explicitly on every call;
          // store:false alone is not documented to imply it.
          "include", box [| "reasoning.encrypted_content" |]
          "prompt_cache_key", box cacheKey ]
        @ (if instructions <> "" then
               [ "instructions", box instructions ]
           else
               [])
        @ (match maxTokens with
           | Some n -> [ "max_output_tokens", box n ]
           | None -> [])
        @ (match reasoningEffort with
           | Some effort -> [ "reasoning", box {| effort = effort |} ]
           | None -> [])
        @ (if tools.Length > 0 then
               [ "tools", box tools; "tool_choice", box "auto" ]
           else
               [])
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
        responsesBodyWith (cacheKeyOf instructions) model instructions input tools maxTokens reasoningEffort

    let extractResponses (txt: string) : ModelResponse =
        use doc = JsonDocument.Parse txt

        let outputElement =
            match tryProp doc.RootElement "output" with
            | Some output when output.ValueKind = JsonValueKind.Array -> output
            | _ -> failwith "Responses response missing output"

        let parts =
            outputParts (outputElement.EnumerateArray())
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
          termination = ModelTermination.Complete }

    type private ResponsesTerminal =
        { termination: ModelTermination
          outputJson: string }

    type private ResponsesFallbackIdentity =
        | FallbackMessage of id: string * phase: string option
        | FallbackFunctionCall of callId: string * name: string * id: string option * hasDirectCaller: bool
        | FallbackReasoning of id: string

    type private ResponsesStream =
        { responseId: string option
          activeItems: Map<int, ResponsesFallbackIdentity option>
          completedItems: Map<int, string>
          outcome: Result<ResponsesTerminal, string> option }

    let responsesStreamReply
        (maxResponseBytes: int)
        (reportUsage: string -> unit)
        (allowNullTerminalOutput: bool)
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (compress: bool)
        (ct: System.Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let mutable stream =
                { responseId = None
                  activeItems = Map.empty
                  completedItems = Map.empty
                  outcome = None }

            let fail why state =
                { state with outcome = Some(Error why) }

            let responseData (root: JsonElement) =
                match tryProp root "response" with
                | Some response when response.ValueKind = JsonValueKind.Object ->
                    match tryProp response "id" with
                    | Some id when
                        id.ValueKind = JsonValueKind.String
                        && not (System.String.IsNullOrWhiteSpace(id.GetString()))
                        ->
                        Ok(response, id.GetString())
                    | _ -> Error "response event was missing id"
                | _ -> Error "response event was missing response"

            let startResponse root state =
                match state.responseId, responseData root with
                | None, Ok(_, responseId) ->
                    { state with
                        responseId = Some responseId }
                | Some _, _ -> fail "Responses stream started more than one response" state
                | None, Error why -> fail why state

            let requireResponse root state =
                match state.responseId, responseData root with
                | None, _ -> Error "Responses terminal event occurred before response.created"
                | Some current, Ok(response, responseId) when current = responseId -> Ok response
                | Some _, Ok _ -> Error "Responses stream mixed response ids"
                | Some _, Error why -> Error why

            let responseStatus (element: JsonElement) =
                match tryProp element "status" with
                | Some value when value.ValueKind = JsonValueKind.String && value.GetString() <> "" ->
                    Ok(value.GetString())
                | _ -> Error "terminal response status was missing or malformed"

            let completedOutput state =
                let indexed = state.completedItems |> Map.toList
                let indexes = indexed |> List.map fst

                if not (Map.isEmpty state.activeItems) then
                    Error "Responses stream ended with incomplete output activity"
                elif indexes <> List.init indexed.Length id then
                    Error "Responses stream completed with a sparse output index"
                else
                    indexed |> List.map snd |> String.concat "," |> sprintf "[%s]" |> Ok

            let terminalOutput (response: JsonElement) state =
                match tryProp response "output" with
                | Some output when output.ValueKind = JsonValueKind.Array -> Ok(output.GetRawText())
                | Some output when allowNullTerminalOutput && output.ValueKind = JsonValueKind.Null ->
                    completedOutput state
                | None -> Error "terminal response was missing output"
                | Some _ -> Error "terminal response output must be an array"

            let validateTerminalStatuses (termination: ModelTermination) (outputJson: string) =
                use document = JsonDocument.Parse outputJson

                for item in document.RootElement.EnumerateArray() do
                    let status =
                        match strProp item "type" "" with
                        | "message" -> outputStatus true "message" item
                        | "function_call" -> outputStatus false "function_call" item
                        | "reasoning" -> outputStatus false "reasoning" item
                        | _ -> None

                    match termination, status with
                    | ModelTermination.Complete, Some "completed"
                    | ModelTermination.Complete, None
                    | ModelTermination.OutputLimit, Some "completed"
                    | ModelTermination.OutputLimit, Some "incomplete"
                    | ModelTermination.OutputLimit, None -> ()
                    | _ -> invalidOp "terminal output item status contradicted the response termination"

            let reportTerminalUsage (response: JsonElement) =
                match tryProp response "usage" with
                | Some usage when usage.ValueKind = JsonValueKind.Object ->
                    let cached =
                        tryProp usage "input_tokens_details"
                        |> Option.map (fun details -> intProp details "cached_tokens")
                        |> Option.defaultValue 0

                    reportUsage (formatUsage (intProp usage "input_tokens") (intProp usage "output_tokens") cached 0)

                    Ok()
                | Some usage when usage.ValueKind = JsonValueKind.Null -> Ok()
                | None -> Ok()
                | Some _ -> Error "terminal response usage was malformed"

            let terminalResponse termination expectedStatus root state =
                match requireResponse root state with
                | Error why -> fail why state
                | Ok response ->
                    let absentOrNull field =
                        match tryProp response field with
                        | None -> true
                        | Some value -> value.ValueKind = JsonValueKind.Null

                    let detailsValid =
                        absentOrNull "error"
                        && (termination <> ModelTermination.Complete || absentOrNull "incomplete_details")

                    match responseStatus response with
                    | Error why -> fail why state
                    | Ok status when status <> expectedStatus ->
                        fail "terminal response status contradicted its event type" state
                    | _ when not detailsValid ->
                        fail "terminal response carried contradictory error or incomplete details" state
                    | _ ->
                        match terminalOutput response state, reportTerminalUsage response with
                        | Ok outputJson, Ok() ->
                            validateTerminalStatuses termination outputJson

                            { state with
                                outcome =
                                    Some(
                                        Ok
                                            { termination = termination
                                              outputJson = outputJson }
                                    ) }
                        | Error why, _
                        | _, Error why -> fail why state

            let incompleteReason (root: JsonElement) =
                tryProp root "response"
                |> Option.bind (fun response -> tryProp response "incomplete_details")
                |> Option.bind (fun details -> tryProp details "reason")
                |> Option.bind (fun reason ->
                    if reason.ValueKind = JsonValueKind.String then
                        Some(reason.GetString())
                    else
                        None)

            let errorMessage (root: JsonElement) =
                let stringAt (path: string list) =
                    (Some root, path)
                    ||> List.fold (fun element field -> element |> Option.bind (fun value -> tryProp value field))
                    |> Option.bind (fun value ->
                        if value.ValueKind = JsonValueKind.String then
                            Some(value.GetString())
                        else
                            None)

                [ [ "message" ]; [ "error"; "message" ]; [ "response"; "error"; "message" ] ]
                |> List.tryPick stringAt
                |> Option.defaultValue (strProp root "type" "stream failed")

            let fallbackIdentity (item: JsonElement) =
                match strProp item "type" "" with
                | "message" -> FallbackMessage(requiredOutputId "message" item, optionalMessagePhase item)
                | "function_call" ->
                    let caller = dispatchableFunctionAttribution item

                    FallbackFunctionCall(
                        requiredCallString "call_id" item,
                        requiredCallString "name" item,
                        optionalOutputId "function_call" item,
                        caller.IsSome
                    )
                | "reasoning" -> FallbackReasoning(requiredOutputId "reasoning" item)
                | kind -> invalidOp ("unsupported Responses fallback output item type: " + kind)

            let fallbackIdentityMatches expected actual =
                let preserves expectedValue actualValue =
                    match expectedValue with
                    | None -> true
                    | Some value -> actualValue = Some value

                match expected, actual with
                | FallbackReasoning expectedId, FallbackReasoning actualId -> expectedId = actualId
                | FallbackMessage(expectedId, expectedPhase), FallbackMessage(actualId, actualPhase) ->
                    expectedId = actualId && preserves expectedPhase actualPhase
                | FallbackFunctionCall(expectedCallId, expectedName, expectedId, expectedCaller),
                  FallbackFunctionCall(actualCallId, actualName, actualId, actualCaller) ->
                    expectedCallId = actualCallId
                    && expectedName = actualName
                    && preserves expectedId actualId
                    && (not expectedCaller || actualCaller)
                | _ -> false

            let rememberCompletedItem root state =
                if not allowNullTerminalOutput then
                    state
                elif state.responseId.IsNone then
                    fail "Responses output item completed before response.created" state
                else
                    match tryProp root "output_index", tryProp root "item" with
                    | Some index, Some item when
                        index.ValueKind = JsonValueKind.Number && item.ValueKind = JsonValueKind.Object
                        ->
                        match index.TryGetInt32() with
                        | true, value when value >= 0 && not (Map.containsKey value state.completedItems) ->
                            let actual = fallbackIdentity item

                            match Map.tryFind value state.activeItems with
                            | Some(Some expected) when not (fallbackIdentityMatches expected actual) ->
                                fail "Responses completed output item changed identity" state
                            | _ ->
                                { state with
                                    activeItems = Map.remove value state.activeItems
                                    completedItems = Map.add value (item.GetRawText()) state.completedItems }
                        | true, value when value >= 0 ->
                            fail "Responses stream completed a duplicate output index" state
                        | _ -> fail "Responses completed output item was malformed" state
                    | _ -> fail "Responses completed output item was malformed" state

            let outputIndex root =
                match tryProp root "output_index" with
                | Some index when index.ValueKind = JsonValueKind.Number ->
                    match index.TryGetInt32() with
                    | true, value when value >= 0 -> Some value
                    | _ -> None
                | _ -> None

            let rememberAddedItem root state =
                if not allowNullTerminalOutput then
                    state
                elif state.responseId.IsNone then
                    fail "Responses output activity occurred before response.created" state
                else
                    match outputIndex root, tryProp root "item" with
                    | Some index, Some item when
                        item.ValueKind = JsonValueKind.Object
                        && not (Map.containsKey index state.activeItems)
                        && not (Map.containsKey index state.completedItems)
                        ->
                        { state with
                            activeItems = Map.add index (Some(fallbackIdentity item)) state.activeItems }
                    | _ -> fail "Responses output activity was malformed" state

            let rememberOutputActivity root state =
                if not allowNullTerminalOutput then
                    state
                elif state.responseId.IsNone then
                    fail "Responses output activity occurred before response.created" state
                else
                    match outputIndex root with
                    | Some index when not (Map.containsKey index state.completedItems) ->
                        { state with
                            activeItems =
                                if Map.containsKey index state.activeItems then
                                    state.activeItems
                                else
                                    Map.add index None state.activeItems }
                    | _ -> fail "Responses output activity was malformed" state

            let onData state (payload: string) =
                use document = JsonDocument.Parse payload
                let root = document.RootElement
                let eventType = strProp root "type" ""

                match eventType with
                | "response.created" -> startResponse root state
                | "response.output_item.added" -> rememberAddedItem root state
                | "response.output_item.done" -> rememberCompletedItem root state
                | "response.completed" -> terminalResponse ModelTermination.Complete "completed" root state
                | "response.incomplete" ->
                    match incompleteReason root with
                    | Some "max_output_tokens" -> terminalResponse ModelTermination.OutputLimit "incomplete" root state
                    | Some reason -> fail ("responses stream incomplete: " + reason) state
                    | None -> fail "responses stream incomplete without a usable reason" state
                | "response.failed"
                | "error" -> fail (errorMessage root) state
                | _ when allowNullTerminalOutput && (tryProp root "output_index").IsSome ->
                    rememberOutputActivity root state
                | _ when state.responseId.IsNone -> fail "Responses event occurred before response.created" state
                | _ -> state

            do!
                readSse
                    maxResponseBytes
                    url
                    headers
                    body
                    compress
                    (fun payload ->
                        stream <- onData stream payload
                        stream.outcome.IsNone)
                    ct

            match stream.outcome with
            | Some(Error why) -> return failwithf "responses stream failed: %s" why
            | None -> return failwith "responses stream ended before a terminal response event"
            | Some(Ok terminal) ->
                return
                    extractResponses (sprintf "{\"output\":%s}" terminal.outputJson)
                    |> ModelResponse.withTermination terminal.termination
        }

    // The Responses respond loop, parameterized by its auth. `bindingKey` is immutable for the client's lifetime and
    // supplies the credential principal recorded by Runtime. Runtime alone attaches continuation artifacts whose full
    // model/provider/endpoint/credential/authority/catalog lineage matches this client. `authHeaders` may still refresh
    // an access token within that stable principal before each ChatGPT-subscription dispatch.
    // `promptCacheKey`: None → derive a stable key from the frame (api-key path); Some k → use k as the cache-routing key
    // (the openai-chatgpt path passes its per-session id, so parallel instances route independently). `onUnauthorized`
    // may prepare fresh credentials after a 401, but the rejection is still surfaced; a later model dispatch requires a
    // new Runtime-owned attempt.
    let private makeModel
        (dialect: string)
        (model: string)
        (baseUrl: string)
        (maxResponseBytes: int)
        (authHeaders: unit -> (string * string) list)
        (bindingKey: string)
        (promptCacheKey: string option)
        (onUnauthorized: (unit -> unit) option)
        (blobs: BlobStore)
        (maxTokens: int option)
        (reasoningEffort: string option)
        (reportUsage: string -> unit)
        : ModelClient =
        { binding = modelBinding dialect model baseUrl bindingKey
          respond =
            fun prompt ct ->
                task {
                    do! validateFrameBlobs blobs prompt
                    let! input = responsesInput blobs prompt.recent
                    let instructions = renderSystem prompt
                    let cacheKey = promptCacheKey |> Option.defaultValue (cacheKeyOf instructions)

                    let body =
                        responsesBodyWith
                            cacheKey
                            model
                            instructions
                            input
                            (responsesTools prompt.catalog)
                            maxTokens
                            reasoningEffort
                    // zstd-compress the request body only for the ChatGPT-subscription backend (which accepts it); the
                    // api.openai.com Responses path sends plain JSON.
                    let compress = dialect = "openai-chatgpt"
                    let url = baseUrl.TrimEnd '/' + "/responses"
                    // authHeaders () performs any needed pre-dispatch refresh. This send is deliberately single-shot:
                    // credential rejection belongs to this model attempt and cannot authorize another model dispatch.
                    let send () =
                        responsesStreamReply
                            maxResponseBytes
                            reportUsage
                            (dialect = "openai-chatgpt")
                            url
                            (authHeaders ())
                            body
                            compress
                            ct

                    let! reply =
                        task {
                            try
                                return! send ()
                            with ProviderUnauthorized _ as error when onUnauthorized.IsSome ->
                                onUnauthorized.Value() // prepare credentials for a later Runtime-owned attempt
                                return raise error
                        }

                    return reply
                } }

    let create
        (model: string)
        (baseUrl: string)
        (key: string)
        (maxResponseBytes: int)
        (blobs: BlobStore)
        (maxTokens: int option)
        (reasoningEffort: string option)
        (reportUsage: string -> unit)
        : ModelClient =
        makeModel
            "openai-responses"
            model
            baseUrl
            maxResponseBytes
            (fun () -> [ "Authorization", "Bearer " + key ])
            key
            None
            None
            blobs
            maxTokens
            reasoningEffort
            reportUsage

    // As `create`, but authenticated by a caller-supplied dynamic header set (evaluated per call) under an explicit wire
    // dialect, a STABLE binding key, a per-session `promptCacheKey`, and an `onUnauthorized` refresh hook. Used by the
    // openai-chatgpt provider kind, whose ChatGPT-subscription access token rotates (so the per-call headers change) while
    // its account id — the binding key — stays fixed; the session id keys cache routing; onUnauthorized prepares the next
    // explicitly authorized attempt after a surfaced 401.
    let createWithAuth
        (dialect: string)
        (model: string)
        (baseUrl: string)
        (maxResponseBytes: int)
        (authHeaders: unit -> (string * string) list)
        (bindingKey: string)
        (promptCacheKey: string)
        (onUnauthorized: unit -> unit)
        (blobs: BlobStore)
        (maxTokens: int option)
        (reasoningEffort: string option)
        (reportUsage: string -> unit)
        : ModelClient =
        makeModel
            dialect
            model
            baseUrl
            maxResponseBytes
            authHeaders
            bindingKey
            (Some promptCacheKey)
            (Some onUnauthorized)
            blobs
            maxTokens
            reasoningEffort
            reportUsage
