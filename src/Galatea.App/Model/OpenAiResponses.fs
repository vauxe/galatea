namespace Galatea.App

open System.Text.Json
open System.Text.Json.Nodes
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module OpenAiResponses =

    open ModelCommon

    [<Literal>]
    let chatGptBaseUrl = "https://chatgpt.com/backend-api/codex"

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

    // The ChatGPT Codex backend emits the semantic item only on output_item.done. Its first-party client deliberately
    // accepts items without the public Responses API's ids, statuses, or annotations, so keep that wire decoder separate
    // instead of weakening the public API contract.
    let private codexOutputParts (items: seq<JsonElement>) =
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

    let private responsesInputWith
        decodeOutput
        (artifactItem: JsonElement -> obj)
        (blobs: BlobStore)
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

    let responsesInput (blobs: BlobStore) (recent: Message list) : Task<obj list> =
        responsesInputWith outputParts (fun item -> box item) blobs recent

    let private withoutItemId (item: JsonElement) : obj =
        match JsonNode.Parse(item.GetRawText()) with
        | :? JsonObject as clone ->
            clone.Remove "id" |> ignore
            box clone
        | _ -> invalidOp "Responses continuation item must be an object"

    let chatGptInput (blobs: BlobStore) (recent: Message list) : Task<obj list> =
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

    type private ResponsesDialect =
        | PublicApi
        | ChatGptStandard
        | ChatGptLite

    // Build the body with an EXPLICIT prompt_cache_key. The key is a cache-ROUTING hint: requests sharing it route together
    // for better cache locality. The api-key path derives it from the frame (see responsesBody); the openai-chatgpt path
    // passes a per-session id, so heavily-parallel instances get DISTINCT keys and don't contend on one routing key.
    let private responsesBodyWith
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

    let chatGptBody
        (lite: bool)
        (cacheKey: string)
        (model: string)
        (instructions: string)
        (input: obj list)
        (tools: obj[])
        (reasoningEffort: string option)
        : string =
        responsesBodyWith
            (if lite then ChatGptLite else ChatGptStandard)
            cacheKey
            model
            instructions
            input
            tools
            None
            reasoningEffort

    let private extractWith decodeOutput (txt: string) : ModelResponse =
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
          termination = ModelTermination.Complete }

    let extractResponses (txt: string) : ModelResponse = extractWith outputParts txt

    type private ResponsesTerminal =
        { termination: ModelTermination
          outputJson: string }

    let private responseData (root: JsonElement) =
        match tryProp root "response" with
        | Some response when response.ValueKind = JsonValueKind.Object ->
            match tryProp response "id" with
            | Some id when
                id.ValueKind = JsonValueKind.String
                && not (System.String.IsNullOrWhiteSpace(id.GetString()))
                ->
                response, id.GetString()
            | _ -> invalidOp "Responses event was missing response id"
        | _ -> invalidOp "Responses event was missing response"

    let private reportResponseUsage reportUsage (response: JsonElement) =
        match tryProp response "usage" with
        | Some usage when usage.ValueKind = JsonValueKind.Object ->
            let cached =
                tryProp usage "input_tokens_details"
                |> Option.map (fun details -> intProp details "cached_tokens")
                |> Option.defaultValue 0

            reportUsage (formatUsage (intProp usage "input_tokens") (intProp usage "output_tokens") cached 0)
        | Some usage when usage.ValueKind = JsonValueKind.Null -> ()
        | None -> ()
        | Some _ -> invalidOp "terminal response usage was malformed"

    let private streamErrorMessage (root: JsonElement) =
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

    let private validateTerminalStatuses (termination: ModelTermination) (output: JsonElement) =
        for item in output.EnumerateArray() do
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

    let responsesStreamReply
        (maxResponseBytes: int)
        (reportUsage: string -> unit)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (compress: bool)
        (ct: System.Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let mutable responseId: string option = None
            let mutable terminal: ResponsesTerminal option = None

            let startResponse root =
                let _, id = responseData root

                match responseId with
                | None -> responseId <- Some id
                | Some _ -> invalidOp "Responses stream started more than one response"

            let terminalResponse termination expectedStatus root =
                let response, id = responseData root

                match responseId with
                | None -> invalidOp "Responses terminal event occurred before response.created"
                | Some current when current <> id -> invalidOp "Responses stream mixed response ids"
                | Some _ -> ()

                match tryProp response "status" with
                | Some value when value.ValueKind = JsonValueKind.String && value.GetString() = expectedStatus -> ()
                | _ -> invalidOp "terminal response status contradicted its event type"

                let absentOrNull field =
                    match tryProp response field with
                    | None -> true
                    | Some value -> value.ValueKind = JsonValueKind.Null

                if
                    not (absentOrNull "error")
                    || (termination = ModelTermination.Complete
                        && not (absentOrNull "incomplete_details"))
                then
                    invalidOp "terminal response carried contradictory error or incomplete details"

                let output =
                    match tryProp response "output" with
                    | Some value when value.ValueKind = JsonValueKind.Array -> value
                    | _ -> invalidOp "terminal response was missing output"

                outputParts (output.EnumerateArray()) |> ignore
                validateTerminalStatuses termination output
                reportResponseUsage reportUsage response

                terminal <-
                    Some
                        { termination = termination
                          outputJson = output.GetRawText() }

            let incompleteReason (root: JsonElement) =
                tryProp root "response"
                |> Option.bind (fun response -> tryProp response "incomplete_details")
                |> Option.bind (fun details -> tryProp details "reason")
                |> Option.bind (fun reason ->
                    if reason.ValueKind = JsonValueKind.String then
                        Some(reason.GetString())
                    else
                        None)

            let onData (payload: string) =
                use document = JsonDocument.Parse payload
                let root = document.RootElement
                let eventType = strProp root "type" ""

                match eventType with
                | "response.created" -> startResponse root
                | "response.completed" -> terminalResponse ModelTermination.Complete "completed" root
                | "response.incomplete" ->
                    match incompleteReason root with
                    | Some "max_output_tokens" -> terminalResponse ModelTermination.OutputLimit "incomplete" root
                    | Some reason -> invalidOp ("Responses stream incomplete: " + reason)
                    | None -> invalidOp "Responses stream incomplete without a usable reason"
                | "response.failed"
                | "error" -> invalidOp (streamErrorMessage root)
                | _ when responseId.IsNone -> invalidOp "Responses event occurred before response.created"
                | _ -> ()

            do!
                readSse
                    maxResponseBytes
                    url
                    authorize
                    body
                    compress
                    (fun payload ->
                        onData payload
                        terminal.IsNone)
                    ct

            match terminal with
            | None -> return failwith "Responses stream ended before a terminal response event"
            | Some completed ->
                return
                    extractResponses (sprintf "{\"output\":%s}" completed.outputJson)
                    |> ModelResponse.withTermination completed.termination
        }

    // The first-party Codex client accepts only semantic output_item.done events plus a terminal response id. Galatea does
    // the same and stores those exact items as its continuation artifact; delta events are transport progress, not a second
    // source of accepted semantics.
    let codexStreamReply
        (maxResponseBytes: int)
        (reportUsage: string -> unit)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (compress: bool)
        (ct: System.Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let mutable responseId: string option = None
            let completedItems = System.Collections.Generic.List<string>()
            let mutable terminalId: string option = None

            let onData (payload: string) =
                use document = JsonDocument.Parse payload
                let root = document.RootElement

                match strProp root "type" "" with
                | "response.created" ->
                    let _, id = responseData root

                    match responseId with
                    | None -> responseId <- Some id
                    | Some _ -> invalidOp "Codex Responses stream started more than one response"
                | "response.output_item.done" ->
                    match tryProp root "item" with
                    | Some item when item.ValueKind = JsonValueKind.Object ->
                        codexOutputParts [ item ] |> ignore
                        completedItems.Add(item.GetRawText())
                    | _ -> invalidOp "Codex Responses completed output item was malformed"
                | "response.completed" ->
                    let response, id = responseData root

                    match responseId with
                    | Some current when current <> id -> invalidOp "Codex Responses stream mixed response ids"
                    | _ -> ()

                    match tryProp response "end_turn" with
                    | None -> ()
                    | Some value when value.ValueKind = JsonValueKind.Null || value.ValueKind = JsonValueKind.True -> ()
                    | Some value when value.ValueKind = JsonValueKind.False ->
                        invalidOp "Codex Responses requested an unsupported follow-up turn"
                    | Some _ -> invalidOp "Codex Responses end_turn was malformed"

                    reportResponseUsage reportUsage response
                    terminalId <- Some id
                | "response.incomplete" -> invalidOp "Codex Responses stream was incomplete"
                | "response.failed"
                | "error" -> invalidOp (streamErrorMessage root)
                | _ -> ()

            do!
                readSse
                    maxResponseBytes
                    url
                    authorize
                    body
                    compress
                    (fun payload ->
                        onData payload
                        terminalId.IsNone)
                    ct

            match terminalId with
            | None -> return failwith "Codex Responses stream ended before response.completed"
            | Some _ ->
                let outputJson = completedItems |> String.concat "," |> sprintf "[%s]"
                return extractWith codexOutputParts (sprintf "{\"output\":%s}" outputJson)
        }

    type private ResponsesTarget =
        { dialect: ResponsesDialect
          provider: string
          baseUrl: string
          authorize: RequestAuthorizer
          bindingKey: string
          cacheKey: string -> string
          maxTokens: int option
          compressRequest: bool }

    // The target owns the few transport differences between the public Responses API and the ChatGPT subscription
    // backend. Its binding key is immutable for the client's lifetime; authorization may rotate an access token only
    // within that stable principal. Request-scoped 401 recovery may update that credential for a later Runtime-owned
    // attempt, never dispatch the rejected model request a second time here.
    let private makeModel
        (target: ResponsesTarget)
        (model: string)
        (maxResponseBytes: int)
        (blobs: BlobStore)
        (reasoningEffort: string option)
        (reportUsage: string -> unit)
        : ModelClient =
        { binding = modelBinding target.provider model target.baseUrl target.bindingKey
          respond =
            fun prompt ct ->
                task {
                    do! validateFrameBlobs blobs prompt

                    let! recentInput =
                        match target.dialect with
                        | PublicApi -> responsesInput blobs prompt.recent
                        | ChatGptStandard
                        | ChatGptLite -> chatGptInput blobs prompt.recent

                    let systemParts = Assemble.systemParts prompt
                    let systemText = Format.partsText systemParts

                    let hasSystemImage =
                        systemParts
                        |> List.exists (function
                            | Image _ -> true
                            | Text _
                            | Referenced _ -> false)

                    let! input, instructions =
                        task {
                            match target.dialect with
                            | ChatGptLite ->
                                if List.isEmpty systemParts then
                                    return recentInput, ""
                                else
                                    let! content = responsesContent blobs systemParts

                                    return
                                        box
                                            {| ``type`` = "message"
                                               role = "developer"
                                               content = content |}
                                        :: recentInput,
                                        ""
                            | PublicApi
                            | ChatGptStandard ->
                                if hasSystemImage then
                                    let! content = responsesContent blobs systemParts

                                    return
                                        box
                                            {| ``type`` = "message"
                                               role = "developer"
                                               content = content |}
                                        :: recentInput,
                                        ""
                                else
                                    return recentInput, systemText
                        }

                    let body =
                        responsesBodyWith
                            target.dialect
                            (target.cacheKey systemText)
                            model
                            instructions
                            input
                            (responsesTools prompt.catalog)
                            target.maxTokens
                            reasoningEffort

                    let url = target.baseUrl.TrimEnd '/' + "/responses"
                    // Authentication is resolved inside sendOnce after body compression, at the last application-controlled
                    // boundary before SendAsync. This send is deliberately single-shot: credential rejection belongs to this
                    // model attempt and cannot authorize another model dispatch.
                    match target.dialect with
                    | PublicApi ->
                        return!
                            responsesStreamReply
                                maxResponseBytes
                                reportUsage
                                url
                                target.authorize
                                body
                                target.compressRequest
                                ct
                    | ChatGptStandard
                    | ChatGptLite ->
                        return!
                            codexStreamReply
                                maxResponseBytes
                                reportUsage
                                url
                                target.authorize
                                body
                                target.compressRequest
                                ct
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
            { dialect = PublicApi
              provider = "openai-responses"
              baseUrl = baseUrl
              authorize =
                fun _ ->
                    Task.FromResult
                        { headers = [ "Authorization", "Bearer " + key ]
                          onUnauthorized = None }
              bindingKey = key
              cacheKey = cacheKeyOf
              maxTokens = maxTokens
              compressRequest = false }
            model
            maxResponseBytes
            blobs
            reasoningEffort
            reportUsage

    let createChatGpt
        (model: string)
        (maxResponseBytes: int)
        (source: CodexAuth.Source)
        (blobs: BlobStore)
        (reasoningEffort: string option)
        (reportUsage: string -> unit)
        : ModelClient =
        makeModel
            { dialect = ChatGptStandard
              provider = "openai-chatgpt"
              baseUrl = chatGptBaseUrl
              authorize = source.authorize
              bindingKey = source.bindingKey
              cacheKey = fun _ -> source.sessionId
              maxTokens = None
              compressRequest = true }
            model
            maxResponseBytes
            blobs
            reasoningEffort
            reportUsage

    let createChatGptLite
        (model: string)
        (maxResponseBytes: int)
        (source: CodexAuth.Source)
        (blobs: BlobStore)
        (reasoningEffort: string option)
        (reportUsage: string -> unit)
        : ModelClient =
        let authorize ct =
            task {
                let! authorization = source.authorize ct

                return
                    { authorization with
                        headers = ("x-openai-internal-codex-responses-lite", "true") :: authorization.headers }
            }

        makeModel
            { dialect = ChatGptLite
              provider = "openai-chatgpt-lite"
              baseUrl = chatGptBaseUrl
              authorize = authorize
              bindingKey = source.bindingKey
              cacheKey = fun _ -> source.sessionId
              maxTokens = None
              compressRequest = true }
            model
            maxResponseBytes
            blobs
            reasoningEffort
            reportUsage
