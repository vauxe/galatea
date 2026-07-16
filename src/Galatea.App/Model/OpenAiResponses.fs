namespace Galatea.App

open System.Text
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

    let responsesInput (blobs: BlobStore) (binding: string) (recent: Message list) : Task<obj list> =
        task {
            let out = System.Collections.Generic.List<obj>()

            for t in prepare recent do
                match t.role with
                | Agent ->
                    for r in replayArtifact binding t do
                        out.Add r

                    for part in t.content do
                        match part with
                        | MessagePart.Content(Text text) when text <> "" ->
                            out.Add(
                                box
                                    {| ``type`` = "message"
                                       role = "assistant"
                                       content =
                                        [| box
                                               {| ``type`` = "output_text"
                                                  text = text |} |] |}
                            )
                        | MessagePart.Content(Text _) -> ()
                        | MessagePart.Content(Referenced reference) ->
                            out.Add(
                                box
                                    {| ``type`` = "message"
                                       role = "assistant"
                                       content =
                                        [| box
                                               {| ``type`` = "output_text"
                                                  text = ContentRef.render reference |} |] |}
                            )
                        | MessagePart.Content(Image _) ->
                            invalidOp "OpenAI Responses cannot represent an assistant-authored image"
                        | MessagePart.ToolCall call ->
                            let (ToolName name) = call.contract.name
                            let (ToolArgs args) = call.args

                            out.Add(
                                box
                                    {| ``type`` = "function_call"
                                       call_id = wireId call.id
                                       name = name
                                       arguments = args |}
                            )
                        | MessagePart.ToolResult _ -> invalidOp "an agent message cannot contain a tool result"
                | Tool ->
                    for id, o in resultsOf t.content do
                        let! output = responsesContent blobs (ToolOutcome.project o)

                        out.Add(
                            box
                                {| ``type`` = "function_call_output"
                                   call_id = wireId id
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
        let output = arrProp doc.RootElement "output"

        let requiredString kind field (it: JsonElement) =
            match tryProp it field with
            | Some value when value.ValueKind = JsonValueKind.String -> value.GetString()
            | _ -> failwithf "responses %s missing %s" kind field

        let requiredCallString field (it: JsonElement) =
            let value = requiredString "function_call" field it

            if System.String.IsNullOrWhiteSpace value then
                failwithf "responses function_call missing %s" field
            else
                value

        let parts =
            [ for item in output do
                  match strProp item "type" "" with
                  | "message" ->
                      let text =
                          arrProp item "content"
                          |> List.map (fun content ->
                              match strProp content "type" "" with
                              | "output_text" -> requiredString "output_text" "text" content
                              | "refusal" -> requiredString "refusal" "refusal" content
                              | kind -> failwithf "unsupported responses message content type: %s" kind)
                          |> String.concat ""

                      if text <> "" then
                          yield ModelContent(Text text)
                  | "function_call" ->
                      yield
                          ModelToolCall
                              { tool = ToolName(requiredCallString "name" item)
                                args = ToolArgs(requiredCallString "arguments" item) }
                  | "reasoning" -> ()
                  | kind -> failwithf "unsupported responses output item type: %s" kind ]

        let reasoning =
            output
            |> List.filter (fun it -> strProp it "type" "" = "reasoning")
            |> List.choose (fun it ->
                match tryProp it "encrypted_content" with
                | Some ec when ec.ValueKind = JsonValueKind.String ->
                    let summary =
                        match tryProp it "summary" with
                        | Some s when s.ValueKind = JsonValueKind.Array -> s.GetRawText()
                        | _ -> "[]"

                    Some(
                        sprintf
                            "{\"type\":\"reasoning\",\"summary\":%s,\"encrypted_content\":%s}"
                            summary
                            (ec.GetRawText())
                    )
                | _ -> None)
            |> function
                | [] -> None
                | xs -> Some("[" + String.concat "," xs + "]")

        { parts = parts
          artifact = reasoning
          termination = ModelTermination.Complete }

    let responsesStreamReply
        (maxResponseBytes: int)
        (reportUsage: string -> unit)
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (compress: bool)
        (ct: System.Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let items = System.Collections.Generic.List<string>()
            let outputText = StringBuilder()
            let mutable outputTextDone = None
            let refusalText = StringBuilder()
            let mutable refusalTextDone = None
            let mutable hasMessageItem = false
            let mutable pendingFunctionCall = false
            let mutable termination = None
            let mutable failure = None

            let messageItem text =
                sprintf
                    """{"type":"message","role":"assistant","content":[{"type":"output_text","text":%s}]}"""
                    (JsonSerializer.Serialize text)

            let addItem (it: JsonElement) =
                let kind = strProp it "type" ""

                if kind = "message" then
                    hasMessageItem <- true

                if kind = "function_call" then
                    pendingFunctionCall <- false

                items.Add(it.GetRawText())

            let terminalResponse evidence (root: JsonElement) =
                termination <- Some evidence

                match tryProp root "response" with
                | Some r ->
                    match tryProp r "usage" with
                    | Some u ->
                        let cached =
                            tryProp u "input_tokens_details"
                            |> Option.map (fun d -> intProp d "cached_tokens")
                            |> Option.defaultValue 0

                        reportUsage (formatUsage (intProp u "input_tokens") (intProp u "output_tokens") cached 0)
                    | None -> ()

                    match tryProp r "output" with
                    | Some output when output.ValueKind = JsonValueKind.Array ->
                        if output.GetArrayLength() > 0 then
                            items.Clear()
                            hasMessageItem <- false

                            for it in output.EnumerateArray() do
                                addItem it

                            pendingFunctionCall <- false
                    | _ -> ()
                | None -> ()

            let incompleteReason (root: JsonElement) =
                tryProp root "response"
                |> Option.bind (fun r -> tryProp r "incomplete_details")
                |> Option.bind (fun d -> tryProp d "reason")
                |> Option.bind (fun v ->
                    if v.ValueKind = JsonValueKind.String then
                        Some(v.GetString())
                    else
                        None)

            let onData (payload: string) =
                use d = JsonDocument.Parse payload
                let root = d.RootElement

                match strProp root "type" "" with
                | "response.output_text.delta" -> outputText.Append(strProp root "delta" "") |> ignore
                | "response.output_text.done" ->
                    let text =
                        match tryProp root "text" with
                        | Some t when t.ValueKind = JsonValueKind.String -> t.GetString()
                        | _ -> outputText.ToString()

                    outputTextDone <- Some text
                | "response.output_item.added" ->
                    match tryProp root "item" with
                    | Some it when strProp it "type" "" = "function_call" -> pendingFunctionCall <- true
                    | _ -> ()
                | "response.function_call_arguments.delta"
                | "response.function_call_arguments.done" -> pendingFunctionCall <- true
                | "response.output_item.done" ->
                    match tryProp root "item" with
                    | Some it -> addItem it
                    | None -> failure <- Some "response output_item.done was missing item"
                | "response.refusal.delta"
                | "response.refusal.done" ->
                    let text =
                        match tryProp root "refusal" with
                        | Some r when r.ValueKind = JsonValueKind.String -> r.GetString()
                        | _ -> strProp root "delta" ""

                    if text <> "" then
                        if strProp root "type" "" = "response.refusal.done" then
                            refusalTextDone <- Some text
                        else
                            refusalText.Append text |> ignore
                | "response.completed" -> terminalResponse ModelTermination.Complete root
                | "response.incomplete" ->
                    match incompleteReason root with
                    | Some "max_output_tokens" -> terminalResponse ModelTermination.OutputLimit root
                    | Some reason -> failure <- Some("responses stream incomplete: " + reason)
                    | None -> failure <- Some "responses stream incomplete without a usable reason"
                | "response.failed"
                | "error" ->
                    let strAt (path: string list) =
                        (Some root, path)
                        ||> List.fold (fun el k -> el |> Option.bind (fun e -> tryProp e k))
                        |> Option.bind (fun v ->
                            if v.ValueKind = JsonValueKind.String then
                                Some(v.GetString())
                            else
                                None)

                    failure <-
                        Some(
                            [ [ "message" ]; [ "error"; "message" ]; [ "response"; "error"; "message" ] ]
                            |> List.tryPick strAt
                            |> Option.defaultValue (strProp root "type" "stream failed")
                        )
                | _ -> ()

            do!
                readSse
                    maxResponseBytes
                    url
                    headers
                    body
                    compress
                    (fun payload ->
                        onData payload
                        termination.IsNone && failure.IsNone)
                    ct

            match failure with
            | Some why -> return failwithf "responses stream failed: %s" why
            | None when pendingFunctionCall -> return failwith "responses stream ended with an incomplete function_call"
            | None when termination.IsNone -> return failwith "responses stream ended before a terminal response event"
            | None ->
                let text =
                    let output = outputTextDone |> Option.defaultValue (outputText.ToString())

                    if output <> "" then
                        output
                    else
                        refusalTextDone |> Option.defaultValue (refusalText.ToString())

                let finalItems =
                    [ if text <> "" && not hasMessageItem then
                          yield messageItem text
                      for it in items -> it ]

                return
                    extractResponses (sprintf "{\"output\":[%s]}" (String.concat "," finalItems))
                    |> ModelResponse.withTermination termination.Value
        }

    // The Responses respond loop, parameterized by its auth. `bindingKey` is immutable for the client's lifetime and
    // supplies both attempt identity and the credential binding for reasoning replay. `authHeaders` may still refresh an
    // access token within that stable principal before each ChatGPT-subscription dispatch. `dialect` names the wire so
    // reasoning is never replayed across dialects. Shared by static-key `create` and dynamic `createWithAuth`.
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
        let artifact = artifactBinding dialect model baseUrl bindingKey

        { binding = modelBinding dialect model baseUrl bindingKey
          respond =
            fun prompt ct ->
                task {
                    do! validateFrameBlobs blobs prompt
                    let! input = responsesInput blobs artifact prompt.recent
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
                        responsesStreamReply maxResponseBytes reportUsage url (authHeaders ()) body compress ct

                    let! reply =
                        task {
                            try
                                return! send ()
                            with ProviderUnauthorized _ as error when onUnauthorized.IsSome ->
                                onUnauthorized.Value() // prepare credentials for a later Runtime-owned attempt
                                return raise error
                        }

                    return envelopeArtifact artifact reply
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
