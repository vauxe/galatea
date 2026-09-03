namespace Galatea.App

open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module OpenAiChat =

    open ProviderJson
    open ProviderContent
    open ProviderHttp

    // Deliberate protocol rejection is data. Unrelated InvalidOperationException values remain programming errors.
    let private invalidOp message = ProviderFailure.invalidResponse message

    type private ChatNativeTool =
        { providerId: string
          name: string
          arguments: string }

    let private optionalChatString owner name (element: JsonElement) =
        match tryProperty element name with
        | None -> None
        | Some value when value.ValueKind = JsonValueKind.Null -> None
        | Some value ->
            match JsonValue.tryString value with
            | Some text -> Some text
            | None -> invalidOp (sprintf "OpenAI Chat %s %s must be a string or null" owner name)

    let private optionalChatArray owner name (element: JsonElement) =
        match tryProperty element name with
        | None -> []
        | Some value when value.ValueKind = JsonValueKind.Null -> []
        | Some value when value.ValueKind = JsonValueKind.Array -> value.EnumerateArray() |> List.ofSeq
        | Some _ -> invalidOp (sprintf "OpenAI Chat %s %s must be an array or null" owner name)

    let openAiMessages (blobs: BlobReader) (recent: Message list) : Task<obj list> =
        task {
            let out = System.Collections.Generic.List<obj>()

            for t in prepareMessages recent do
                match t.role with
                | Agent ->
                    if
                        t.content
                        |> List.exists (function
                            | Image _ -> true
                            | _ -> false)
                    then
                        Microsoft.FSharp.Core.Operators.invalidOp
                            "OpenAI Chat cannot represent an assistant-authored image"

                    out.Add(
                        box
                            {| role = "assistant"
                               content = renderContent t.content |}
                        |> nonNull
                    )
                | User _ ->
                    let! content =
                        if
                            t.content
                            |> List.exists (function
                                | Image _ -> true
                                | _ -> false)
                        then
                            task {
                                let! parts =
                                    t.content
                                    |> List.map (encodeContentPart textPart (openAiImagePart blobs))
                                    |> List.toArray
                                    |> Task.WhenAll

                                return box (Array.concat parts) |> nonNull
                            }
                        else
                            Task.FromResult(box (renderContent t.content) |> nonNull)

                    out.Add(box {| role = "user"; content = content |} |> nonNull)

            return List.ofSeq out
        }

    let openAiTools (tools: ToolDefinition list) : obj[] =
        tools
        |> List.map (fun (s: ToolDefinition) ->
            let (ToolName n) = s.tool in

            box
                {| ``type`` = "function"
                   ``function`` =
                    {| name = n
                       description = s.description
                       parameters = toolSchema s |} |}
            |> nonNull)
        |> List.toArray

    let openAiBody
        (model: string)
        (system: string)
        (msgs: obj list)
        (tools: obj[])
        (maxTokens: int option)
        (reasoningEffort: string option)
        : string =
        let messages =
            (if system = "" then
                 msgs
             else
                 (box {| role = "system"; content = system |} |> nonNull) :: msgs)
            |> List.toArray

        [ "model", box model; "messages", box messages; "stream", box true ]
        @ (match maxTokens with
           | Some n -> [ "max_tokens", box n ]
           | None -> [])
        @ (match reasoningEffort with
           | Some effort -> [ "reasoning_effort", box effort ]
           | None -> [])
        @ (if tools.Length > 0 then [ "tools", box tools ] else [])
        |> Map.ofList
        |> Json.serialize

    type private ChatToolFragments =
        { providerId: string option
          names: string list
          arguments: string list }

    type private ChatFinish =
        | Stop
        | ToolCalls
        | OutputLimit

    type private ChatStream =
        { completionId: string option
          content: string list
          refusal: string list
          tools: Map<int, ChatToolFragments>
          finish: ChatFinish option
          doneMarker: bool
          failure: string option }

    let private appendFragment value fragments =
        if value = "" then fragments else value :: fragments

    let private bindCompletion (root: JsonElement) stream =
        let completionId =
            match tryProperty root "id" with
            | Some value ->
                JsonValue.tryString value
                |> Option.filter (System.String.IsNullOrWhiteSpace >> not)
                |> Option.defaultWith (fun () -> invalidOp "OpenAI Chat chunk is missing its completion id")
            | _ -> invalidOp "OpenAI Chat chunk is missing its completion id"

        match stream.completionId with
        | None ->
            { stream with
                completionId = Some completionId }
        | Some current when current = completionId -> stream
        | Some _ -> invalidOp "OpenAI Chat stream mixed completion ids"

    let private finishChat reason stream =
        if stream.finish.IsSome then
            invalidOp "OpenAI Chat stream reported more than one finish_reason"

        match reason with
        | "stop" -> { stream with finish = Some Stop }
        | "tool_calls" -> { stream with finish = Some ToolCalls }
        | "length" ->
            { stream with
                finish = Some OutputLimit }
        | "content_filter" ->
            { stream with
                failure = Some "content omitted by provider content filter" }
        | unsupported ->
            { stream with
                failure = Some("unsupported OpenAI finish_reason: " + unsupported) }

    let private addChatToolFragment (toolDelta: JsonElement) stream =
        if toolDelta.ValueKind <> JsonValueKind.Object then
            invalidOp "OpenAI Chat tool_call delta must be an object"

        match tryProperty toolDelta "type" with
        | None -> ()
        | Some value when JsonValue.tryString value = Some "function" -> ()
        | Some _ -> invalidOp "OpenAI Chat tool_call type must be function"

        let index =
            match tryProperty toolDelta "index" with
            | Some value when value.ValueKind = JsonValueKind.Number ->
                match value.TryGetInt32() with
                | true, index when index >= 0 -> index
                | _ -> invalidOp "OpenAI Chat tool_call index must be a non-negative integer"
            | _ -> invalidOp "OpenAI Chat tool_call delta is missing its index"

        let current =
            stream.tools
            |> Map.tryFind index
            |> Option.defaultValue
                { providerId = None
                  names = []
                  arguments = [] }

        let withId =
            match tryProperty toolDelta "id" with
            | None -> current
            | Some value when value.ValueKind = JsonValueKind.String ->
                let providerId =
                    JsonValue.tryString value
                    |> Option.filter (System.String.IsNullOrWhiteSpace >> not)
                    |> Option.defaultWith (fun () -> invalidOp "OpenAI Chat tool_call id must be a non-empty string")

                if
                    stream.tools
                    |> Map.exists (fun otherIndex fragments ->
                        otherIndex <> index && fragments.providerId = Some providerId)
                then
                    invalidOp "OpenAI Chat stream reused a tool_call id"

                match current.providerId with
                | None ->
                    { current with
                        providerId = Some providerId }
                | Some existing when existing = providerId -> current
                | Some _ -> invalidOp "OpenAI Chat stream changed a tool_call id"
            | Some _ -> invalidOp "OpenAI Chat tool_call id must be a non-empty string"

        let next =
            match tryProperty toolDelta "function" with
            | None -> withId
            | Some fn when fn.ValueKind = JsonValueKind.Object ->
                let name =
                    optionalChatString "tool_call function" "name" fn |> Option.defaultValue ""

                let arguments =
                    optionalChatString "tool_call function" "arguments" fn |> Option.defaultValue ""

                { withId with
                    names = appendFragment name withId.names
                    arguments = appendFragment arguments withId.arguments }
            | Some _ -> invalidOp "OpenAI Chat tool_call function delta must be an object"

        { stream with
            tools = Map.add index next stream.tools }

    let private addChatChoice (choice: JsonElement) stream =
        if choice.ValueKind <> JsonValueKind.Object then
            invalidOp "OpenAI Chat choice must be an object"

        match tryProperty choice "index" with
        | Some value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, 0 -> ()
            | _ -> invalidOp "OpenAI Chat returned a choice other than index zero"
        | _ -> invalidOp "OpenAI Chat returned a choice other than index zero"

        if stream.finish.IsSome then
            invalidOp "OpenAI Chat stream continued after finish_reason"

        let withDelta =
            match tryProperty choice "delta" with
            | None -> stream
            | Some delta when delta.ValueKind = JsonValueKind.Object ->
                match tryProperty delta "role" with
                | None -> ()
                | Some role when JsonValue.tryString role = Some "assistant" -> ()
                | Some _ -> invalidOp "OpenAI Chat choice delta role must be assistant"

                match tryProperty delta "function_call" with
                | None -> ()
                | Some functionCall when functionCall.ValueKind = JsonValueKind.Null -> ()
                | Some _ -> invalidOp "OpenAI Chat function_call deltas are unsupported"

                let content =
                    appendFragment
                        (optionalChatString "choice delta" "content" delta |> Option.defaultValue "")
                        stream.content

                let refusal =
                    appendFragment
                        (optionalChatString "choice delta" "refusal" delta |> Option.defaultValue "")
                        stream.refusal

                (stream, optionalChatArray "choice delta" "tool_calls" delta)
                ||> List.fold (fun state toolDelta -> addChatToolFragment toolDelta state)
                |> fun state ->
                    { state with
                        content = content
                        refusal = refusal }
            | Some _ -> invalidOp "OpenAI Chat choice delta must be an object"

        match tryProperty choice "finish_reason" with
        | None -> withDelta
        | Some reason when reason.ValueKind = JsonValueKind.Null -> withDelta
        | Some reason when reason.ValueKind = JsonValueKind.String ->
            finishChat
                (JsonValue.stringOr (fun () -> invalidOp "OpenAI Chat finish_reason must not be null") reason)
                withDelta
        | Some _ -> invalidOp "OpenAI Chat finish_reason must be a string or null"

    let openAiStreamReply
        (maxResponseBytes: int)
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (ct: System.Threading.CancellationToken)
        : Task<ModelResponse> =
        task {
            let mutable stream =
                { completionId = None
                  content = []
                  refusal = []
                  tools = Map.empty
                  finish = None
                  doneMarker = false
                  failure = None }

            let mutable usage: ModelUsage option = None

            let onData (payload: string) =
                if payload = "[DONE]" then
                    stream <- { stream with doneMarker = true }
                else
                    use d = JsonDocument.Parse payload

                    match tryProperty d.RootElement "error" with
                    | Some e when e.ValueKind = JsonValueKind.Object ->
                        stream <-
                            { stream with
                                failure = Some(stringPropertyOr e "message" "stream error") }
                    | Some _ -> invalidOp "OpenAI Chat error must be an object"
                    | None ->
                        stream <- bindCompletion d.RootElement stream

                        match tryProperty d.RootElement "usage" with
                        | Some u when u.ValueKind = JsonValueKind.Object ->
                            let cache =
                                match tryProperty u "prompt_tokens_details" with
                                | None -> Some(0L, 0L)
                                | Some details when details.ValueKind = JsonValueKind.Null -> Some(0L, 0L)
                                | Some details when details.ValueKind = JsonValueKind.Object ->
                                    match
                                        tryOptionalTokenCount details "cached_tokens",
                                        tryOptionalTokenCount details "cache_write_tokens"
                                    with
                                    | Some read, Some write -> Some(read, write)
                                    | _ -> None
                                | Some _ -> None

                            match tryTokenCount u "prompt_tokens", tryTokenCount u "completion_tokens", cache with
                            | Some input, Some output, Some(cacheRead, cacheWrite) ->
                                usage <-
                                    Some
                                        { totalInputTokens = input
                                          outputTokens = output
                                          cacheReadTokens = cacheRead
                                          cacheWriteTokens = cacheWrite }
                            | _ -> ()
                        | Some u when u.ValueKind = JsonValueKind.Null -> ()
                        | Some _ -> ()
                        | None -> ()

                        let choices =
                            match tryProperty d.RootElement "choices" with
                            | Some value when value.ValueKind = JsonValueKind.Array ->
                                value.EnumerateArray() |> List.ofSeq
                            | _ -> invalidOp "OpenAI Chat choices must be an array"

                        match choices with
                        | [] -> ()
                        | [ choice ] -> stream <- addChatChoice choice stream
                        | _ -> invalidOp "OpenAI Chat returned more than one choice"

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
                        not stream.doneMarker && stream.failure.IsNone)
                    ct

            match stream.failure with
            | Some why -> return invalidOp ("openai stream failed: " + why)
            | None when not stream.doneMarker -> return invalidOp "openai stream ended before [DONE]"
            | None when stream.finish.IsNone -> return invalidOp "openai stream ended without a finish_reason"
            | None when
                (stream.tools |> Map.toList |> List.map fst)
                <> List.init (Map.count stream.tools) id
                ->
                return invalidOp "openai stream ended with non-contiguous tool_call indexes"
            | None ->
                let nativeTools =
                    stream.tools
                    |> Map.toList
                    |> List.map (fun (_, fragments) ->
                        let name = fragments.names |> List.rev |> String.concat ""
                        let arguments = fragments.arguments |> List.rev |> String.concat ""

                        let providerId =
                            fragments.providerId
                            |> Option.defaultWith (fun () ->
                                invalidOp "OpenAI Chat stream ended with an incomplete tool_call")

                        if
                            System.String.IsNullOrWhiteSpace name
                            || System.String.IsNullOrWhiteSpace arguments
                        then
                            invalidOp "OpenAI Chat stream ended with an incomplete tool_call"

                        { providerId = providerId
                          name = name
                          arguments = arguments })

                match stream.finish, nativeTools with
                | Some ToolCalls, [] ->
                    invalidOp "OpenAI Chat stream ended with tool_calls finish_reason but no tool call"
                | Some Stop, _ :: _ -> invalidOp "OpenAI Chat stream ended with tool calls but stop finish_reason"
                | _ -> ()

                let content = stream.content |> List.rev |> String.concat ""
                let refusal = stream.refusal |> List.rev |> String.concat ""
                let text = content + refusal

                let artifact =
                    if refusal = "" && List.isEmpty nativeTools then
                        None
                    else
                        let toolCalls =
                            nativeTools
                            |> List.map (fun tool ->
                                box
                                    {| id = tool.providerId
                                       ``type`` = "function"
                                       ``function`` =
                                        {| name = tool.name
                                           arguments = tool.arguments |} |}
                                |> nonNull)
                            |> List.toArray

                        let nativeContent: objnull = if content = "" then null else box content

                        ([ "role", box "assistant" ]
                         @ [ "content", nativeContent ]
                         @ (if refusal = "" then [] else [ "refusal", box refusal ])
                         @ (if Array.isEmpty toolCalls then
                                []
                            else
                                [ "tool_calls", box toolCalls ]))
                        |> Map.ofList
                        |> Json.serialize
                        |> Some

                let requests =
                    nativeTools
                    |> List.map (fun tool ->
                        { tool = ToolName tool.name
                          args = ToolArgs tool.arguments })

                let termination =
                    match stream.finish with
                    | Some Stop
                    | Some ToolCalls -> ModelTermination.Complete
                    | Some OutputLimit -> ModelTermination.OutputLimit
                    | None -> invalidOp "the finish_reason was checked above"

                let response =
                    ModelResponse.ofParts
                        ((if text = "" then [] else [ ModelContent(Text text) ])
                         @ (requests |> List.map ModelToolCall))
                        artifact
                    |> ModelResponse.withTermination termination

                return
                    usage
                    |> Option.map (fun observed -> ModelResponse.withUsage observed response)
                    |> Option.defaultValue response
        }

    let create
        (model: string)
        (baseUrl: string)
        (key: string)
        (maxResponseBytes: int)
        (blobs: BlobReader)
        (maxTokens: int option)
        (reasoningEffort: string option)
        : ModelClient =
        { adapter = "openai-chat"
          respond =
            fun prompt ct ->
                captureOutcome ct (fun () ->
                    task {
                        do! validateFrameBlobs blobs prompt
                        let! msgs = openAiMessages blobs prompt.recent

                        let system = renderSystem prompt
                        let tools = openAiTools prompt.tools
                        let body = openAiBody model system msgs tools maxTokens reasoningEffort

                        return!
                            openAiStreamReply
                                maxResponseBytes
                                (baseUrl.TrimEnd '/' + "/chat/completions")
                                [ "Authorization", "Bearer " + key ]
                                body
                                ct
                    }) }
