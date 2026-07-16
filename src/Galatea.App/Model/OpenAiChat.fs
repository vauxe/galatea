namespace Galatea.App

open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module OpenAiChat =

    open ModelCommon

    let openAiMessages (blobs: BlobStore) (recent: Message list) : Task<obj list> =
        task {
            let out = System.Collections.Generic.List<obj>()

            for t in prepare recent do
                match t.role with
                | Agent ->
                    let mutable sawCall = false

                    for part in t.content do
                        match part with
                        | MessagePart.ToolCall _ -> sawCall <- true
                        | MessagePart.Content(Text _)
                        | MessagePart.Content(Referenced _) when sawCall ->
                            invalidOp "OpenAI Chat cannot represent assistant text after a tool call"
                        | MessagePart.Content(Image _) ->
                            invalidOp "OpenAI Chat cannot represent an assistant-authored image"
                        | MessagePart.ToolResult _ -> invalidOp "an agent message cannot contain a tool result"
                        | MessagePart.Content(Text _)
                        | MessagePart.Content(Referenced _) -> ()

                    let toolCalls = callsOf t.content

                    let tc =
                        toolCalls
                        |> List.map (fun (id, name, a) ->
                            box
                                {| id = wireId id
                                   ``type`` = "function"
                                   ``function`` = {| name = name; arguments = a |} |})

                    if List.isEmpty tc then
                        out.Add(
                            box
                                {| role = "assistant"
                                   content = textOf t.content |}
                        )
                    else
                        out.Add(
                            box
                                {| role = "assistant"
                                   content = textOf t.content
                                   tool_calls = List.toArray tc |}
                        )
                | Tool ->
                    for id, o in resultsOf t.content do
                        out.Add(
                            box
                                {| role = "tool"
                                   tool_call_id = wireId id
                                   content = outcomeWireText o |}
                        )
                | User _ ->
                    let! parts =
                        contentOf t.content
                        |> List.map (partContent nativeText (openAiImg blobs))
                        |> List.toArray
                        |> Task.WhenAll

                    out.Add(
                        box
                            {| role = "user"
                               content = Array.concat parts |}
                    )

            return List.ofSeq out
        }

    let openAiTools (catalog: ToolCatalogView) : obj[] =
        catalog.tools
        |> List.map (fun (s: ToolDefinition) ->
            let (ToolName n) = s.tool in

            box
                {| ``type`` = "function"
                   ``function`` =
                    {| name = n
                       description = s.description
                       parameters = schemaObj s |} |})
        |> List.toArray

    let openAiBody (model: string) (system: string) (msgs: obj list) (tools: obj[]) (maxTokens: int option) : string =
        let messages =
            (if system = "" then
                 msgs
             else
                 box {| role = "system"; content = system |} :: msgs)
            |> List.toArray

        [ "model", box model
          "messages", box messages
          "stream", box true
          "stream_options", box {| include_usage = true |}
          "prompt_cache_key", box (cacheKeyOf system) ]
        // max_completion_tokens is the current cap field; `max_tokens` is deprecated and rejected by reasoning models.
        @ (match maxTokens with
           | Some n -> [ "max_completion_tokens", box n ]
           | None -> [])
        @ (if tools.Length > 0 then
               [ "tools", box tools; "tool_choice", box "auto" ]
           else
               [])
        |> Map.ofList
        |> Json.serialize

    let openAiStreamReply
        (maxResponseBytes: int)
        (reportUsage: string -> unit)
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (ct: System.Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let text = StringBuilder()

            let toolCalls =
                System.Collections.Generic.SortedDictionary<int, StringBuilder * StringBuilder>()

            let mutable completed = false
            let mutable finishReasonToolCalls = false
            let mutable termination = None
            let mutable failure = None

            let onData (payload: string) =
                if payload = "[DONE]" then
                    completed <- true
                else
                    use d = JsonDocument.Parse payload

                    match tryProp d.RootElement "error" with
                    | Some e when e.ValueKind = JsonValueKind.Object ->
                        failure <- Some(strProp e "message" "stream error")
                    | _ -> ()

                    match tryProp d.RootElement "usage" with
                    | Some u when u.ValueKind = JsonValueKind.Object ->
                        let cached =
                            tryProp u "prompt_tokens_details"
                            |> Option.map (fun pd -> intProp pd "cached_tokens")
                            |> Option.defaultValue 0

                        reportUsage (formatUsage (intProp u "prompt_tokens") (intProp u "completion_tokens") cached 0)
                    | _ -> ()

                    match arrProp d.RootElement "choices" with
                    | first :: _ ->
                        match tryProp first "finish_reason" with
                        | Some fr when fr.ValueKind = JsonValueKind.String ->
                            match fr.GetString() with
                            | "stop" -> termination <- Some ModelTermination.Complete
                            | "tool_calls" ->
                                finishReasonToolCalls <- true
                                termination <- Some ModelTermination.Complete
                            | "length" -> termination <- Some ModelTermination.OutputLimit
                            | "content_filter" -> failure <- Some "content omitted by provider content filter"
                            | reason -> failure <- Some("unsupported OpenAI finish_reason: " + reason)
                        | _ -> ()

                        match tryProp first "delta" with
                        | Some delta ->
                            match strProp delta "content" "" with
                            | "" -> ()
                            | c -> text.Append c |> ignore

                            match strProp delta "refusal" "" with
                            | "" -> ()
                            | r -> text.Append r |> ignore

                            for tc in arrProp delta "tool_calls" do
                                let idx =
                                    match tryProp tc "index" with
                                    | Some v when v.ValueKind = JsonValueKind.Number -> v.GetInt32()
                                    | _ -> 0

                                let nameB, argsB =
                                    match toolCalls.TryGetValue idx with
                                    | true, e -> e
                                    | _ ->
                                        let e = StringBuilder(), StringBuilder() in
                                        toolCalls.[idx] <- e
                                        e

                                match tryProp tc "function" with
                                | Some fn ->
                                    nameB.Append(strProp fn "name" "") |> ignore
                                    argsB.Append(strProp fn "arguments" "") |> ignore
                                | None -> ()
                        | None -> ()
                    | [] -> ()

            do!
                readSse
                    maxResponseBytes
                    url
                    headers
                    body
                    false
                    (fun payload ->
                        onData payload
                        not completed && failure.IsNone)
                    ct

            match failure with
            | Some why -> return failwithf "openai stream failed: %s" why
            | None when not completed -> return failwith "openai stream ended before [DONE]"
            | None when termination.IsNone -> return failwith "openai stream ended without a finish_reason"
            | None when
                toolCalls
                |> Seq.exists (fun kv -> let n, a = kv.Value in n.Length = 0 || a.Length = 0)
                ->
                return failwith "openai stream ended with an incomplete tool_call"
            | None when finishReasonToolCalls && toolCalls.Count = 0 ->
                return failwith "openai stream ended with tool_calls finish_reason but no tool call"
            | None ->
                // the incomplete-tool_call guard above already proved every accumulated name and args non-empty
                let requests =
                    [ for kv in toolCalls do
                          let n, a = kv.Value in

                          { tool = ToolName(n.ToString())
                            args = ToolArgs(a.ToString()) } ]

                return
                    ModelResponse.ofParts
                        ((if text.Length = 0 then
                              []
                          else
                              [ ModelContent(Text(text.ToString())) ])
                         @ (requests |> List.map ModelToolCall))
                        None
                    |> ModelResponse.withTermination termination.Value
        }

    let create
        (model: string)
        (baseUrl: string)
        (key: string)
        (maxResponseBytes: int)
        (blobs: BlobStore)
        (maxTokens: int option)
        (reportUsage: string -> unit)
        : ModelClient =
        { binding = modelBinding "openai-chat" model baseUrl key
          respond =
            fun prompt ct ->
                task {
                    do! validateFrameBlobs blobs prompt
                    let! msgs = openAiMessages blobs prompt.recent

                    let body =
                        openAiBody model (renderSystem prompt) msgs (openAiTools prompt.catalog) maxTokens

                    return!
                        openAiStreamReply
                            maxResponseBytes
                            reportUsage
                            (baseUrl.TrimEnd '/' + "/chat/completions")
                            [ "Authorization", "Bearer " + key ]
                            body
                            ct
                } }
