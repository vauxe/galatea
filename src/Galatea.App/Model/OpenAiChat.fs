namespace Galatea.App

open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module OpenAiChat =

    open ModelCommon

    type private ChatNativeTool =
        { providerId: string
          name: string
          arguments: string }

    type private ChatArtifact =
        { message: JsonElement
          content: string
          refusal: string
          tools: ChatNativeTool list }

    let private optionalChatString owner name (element: JsonElement) =
        match tryProp element name with
        | None -> None
        | Some value when value.ValueKind = JsonValueKind.Null -> None
        | Some value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
        | Some _ -> invalidOp (sprintf "OpenAI Chat %s %s must be a string or null" owner name)

    let private optionalChatArray owner name (element: JsonElement) =
        match tryProp element name with
        | None -> []
        | Some value when value.ValueKind = JsonValueKind.Null -> []
        | Some value when value.ValueKind = JsonValueKind.Array -> value.EnumerateArray() |> List.ofSeq
        | Some _ -> invalidOp (sprintf "OpenAI Chat %s %s must be an array or null" owner name)

    let private requiredChatString owner name (element: JsonElement) =
        match optionalChatString owner name element with
        | Some value when not (System.String.IsNullOrWhiteSpace value) -> value
        | _ -> invalidOp (sprintf "OpenAI Chat %s %s must be a non-empty string" owner name)

    let private requireOnlyFields owner allowed (element: JsonElement) =
        element.EnumerateObject()
        |> Seq.map _.Name
        |> Seq.tryFind (fun name -> not (Set.contains name allowed))
        |> Option.iter (fun name -> invalidOp (sprintf "OpenAI Chat %s contains unsupported field %s" owner name))

    let private chatArtifact (message: Message) =
        match message.artifact with
        | None -> None
        | Some artifact ->
            let root =
                MachineJson.parseObject "OpenAI Chat continuation artifact" artifact
                |> Result.defaultWith invalidOp

            requireOnlyFields "continuation artifact" (Set.ofList [ "role"; "content"; "refusal"; "tool_calls" ]) root

            if requiredChatString "continuation artifact" "role" root <> "assistant" then
                invalidOp "OpenAI Chat continuation artifact role must be assistant"

            let tools =
                optionalChatArray "continuation artifact" "tool_calls" root
                |> List.map (fun tool ->
                    if tool.ValueKind <> JsonValueKind.Object then
                        invalidOp "OpenAI Chat continuation tool_call must be an object"

                    requireOnlyFields "continuation tool_call" (Set.ofList [ "id"; "type"; "function" ]) tool

                    if requiredChatString "continuation tool_call" "type" tool <> "function" then
                        invalidOp "OpenAI Chat continuation tool_call type must be function"

                    let fn =
                        match tryProp tool "function" with
                        | Some value when value.ValueKind = JsonValueKind.Object -> value
                        | _ -> invalidOp "OpenAI Chat continuation tool_call missing function"

                    requireOnlyFields "continuation tool_call function" (Set.ofList [ "name"; "arguments" ]) fn

                    { providerId = requiredChatString "continuation tool_call" "id" tool
                      name = requiredChatString "continuation tool_call function" "name" fn
                      arguments = requiredChatString "continuation tool_call function" "arguments" fn })

            let providerIds = tools |> List.map _.providerId

            if providerIds.Length <> (providerIds |> Set.ofList |> Set.count) then
                invalidOp "OpenAI Chat continuation contains duplicate tool_call ids"

            if List.isEmpty tools && (tryProp root "content").IsNone then
                invalidOp "OpenAI Chat continuation without tool_calls must include content"

            Some
                { message = root
                  content =
                    optionalChatString "continuation artifact" "content" root
                    |> Option.defaultValue ""
                  refusal =
                    optionalChatString "continuation artifact" "refusal" root
                    |> Option.defaultValue ""
                  tools = tools }

    let openAiMessages (blobs: BlobStore) (recent: Message list) : Task<obj list> =
        task {
            let out = System.Collections.Generic.List<obj>()
            let callIds = System.Collections.Generic.Dictionary<ToolCallId, string>()

            for t in prepare recent do
                match t.role with
                | Agent ->
                    t.content
                    |> List.fold
                        (fun sawCall part ->
                            match part with
                            | MessagePart.ToolCall _ -> true
                            | MessagePart.Content(Text _)
                            | MessagePart.Content(Referenced _) when sawCall ->
                                invalidOp "OpenAI Chat cannot represent assistant text after a tool call"
                            | MessagePart.Content(Image _) ->
                                invalidOp "OpenAI Chat cannot represent an assistant-authored image"
                            | MessagePart.ToolResult _ -> invalidOp "an agent message cannot contain a tool result"
                            | MessagePart.Content(Text _)
                            | MessagePart.Content(Referenced _) -> sawCall)
                        false
                    |> ignore

                    let toolCalls = callsOf t.content

                    match chatArtifact t with
                    | Some artifact ->
                        let expectedCalls =
                            toolCalls |> List.map (fun (_, name, arguments) -> name, arguments)

                        let actualCalls = artifact.tools |> List.map (fun tool -> tool.name, tool.arguments)

                        if expectedCalls <> actualCalls then
                            invalidOp "OpenAI Chat continuation does not match the accepted tool calls"

                        let acceptedText = textOf t.content
                        let nativeText = artifact.content + artifact.refusal
                        let explicitEmpty = acceptedText = "(empty reply)" && nativeText = ""

                        if not explicitEmpty && acceptedText <> nativeText then
                            invalidOp "OpenAI Chat continuation does not match the accepted Agent content"

                        for (semanticId, _, _), native in List.zip toolCalls artifact.tools do
                            callIds.Add(semanticId, native.providerId)

                        out.Add(box artifact.message)
                    | None ->
                        let nativeTools =
                            toolCalls
                            |> List.map (fun (id, name, arguments) ->
                                let providerId = wireId id
                                callIds.Add(id, providerId)

                                box
                                    {| id = providerId
                                       ``type`` = "function"
                                       ``function`` = {| name = name; arguments = arguments |} |})

                        let content = textOf t.content

                        ([ "role", box "assistant" ]
                         @ (if content <> "" || List.isEmpty nativeTools then
                                [ "content", box content ]
                            else
                                [])
                         @ (if List.isEmpty nativeTools then
                                []
                            else
                                [ "tool_calls", box (List.toArray nativeTools) ]))
                        |> Map.ofList
                        |> box
                        |> out.Add
                | Tool ->
                    for id, o in resultsOf t.content do
                        let outcome = ToolOutcome.project o

                        if
                            outcome
                            |> List.exists (function
                                | Image _ -> true
                                | Text _
                                | Referenced _ -> false)
                        then
                            invalidOp "OpenAI Chat tool messages cannot represent an image result"

                        let providerId =
                            match callIds.TryGetValue id with
                            | true, value -> value
                            | _ -> wireId id

                        out.Add(
                            box
                                {| role = "tool"
                                   tool_call_id = providerId
                                   content = Format.partsText outcome |}
                        )
                | User _ ->
                    let semanticContent = contentOf t.content

                    let! content =
                        if
                            semanticContent
                            |> List.exists (function
                                | Image _ -> true
                                | _ -> false)
                        then
                            task {
                                let! parts =
                                    semanticContent
                                    |> List.map (partContent nativeText (openAiImg blobs))
                                    |> List.toArray
                                    |> Task.WhenAll

                                return box (Array.concat parts)
                            }
                        else
                            Task.FromResult(box (textOf t.content))

                    out.Add(box {| role = "user"; content = content |})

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
                 box {| role = "system"; content = system |} :: msgs)
            |> List.toArray

        [ "model", box model
          "messages", box messages
          "stream", box true
          "stream_options", box {| include_usage = true |}
          "store", box false ]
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
            match tryProp root "id" with
            | Some value when
                value.ValueKind = JsonValueKind.String
                && not (System.String.IsNullOrWhiteSpace(value.GetString()))
                ->
                value.GetString()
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

        match tryProp toolDelta "type" with
        | None -> ()
        | Some value when value.ValueKind = JsonValueKind.String && value.GetString() = "function" -> ()
        | Some _ -> invalidOp "OpenAI Chat tool_call type must be function"

        let index =
            match tryProp toolDelta "index" with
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
            match tryProp toolDelta "id" with
            | None -> current
            | Some value when
                value.ValueKind = JsonValueKind.String
                && not (System.String.IsNullOrWhiteSpace(value.GetString()))
                ->
                let providerId = value.GetString()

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
            match tryProp toolDelta "function" with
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

        match tryProp choice "index" with
        | Some value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, 0 -> ()
            | _ -> invalidOp "OpenAI Chat returned a choice other than index zero"
        | _ -> invalidOp "OpenAI Chat returned a choice other than index zero"

        if stream.finish.IsSome then
            invalidOp "OpenAI Chat stream continued after finish_reason"

        let withDelta =
            match tryProp choice "delta" with
            | None -> stream
            | Some delta when delta.ValueKind = JsonValueKind.Object ->
                match tryProp delta "role" with
                | None -> ()
                | Some role when role.ValueKind = JsonValueKind.String && role.GetString() = "assistant" -> ()
                | Some _ -> invalidOp "OpenAI Chat choice delta role must be assistant"

                match tryProp delta "function_call" with
                | None -> ()
                | Some legacy when legacy.ValueKind = JsonValueKind.Null -> ()
                | Some _ -> invalidOp "OpenAI Chat legacy function_call deltas are unsupported"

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

        match tryProp choice "finish_reason" with
        | None -> withDelta
        | Some reason when reason.ValueKind = JsonValueKind.Null -> withDelta
        | Some reason when reason.ValueKind = JsonValueKind.String -> finishChat (reason.GetString()) withDelta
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

                    match tryProp d.RootElement "error" with
                    | Some e when e.ValueKind = JsonValueKind.Object ->
                        stream <-
                            { stream with
                                failure = Some(strProp e "message" "stream error") }
                    | Some _ -> invalidOp "OpenAI Chat error must be an object"
                    | None ->
                        stream <- bindCompletion d.RootElement stream

                        match tryProp d.RootElement "usage" with
                        | Some u when u.ValueKind = JsonValueKind.Object ->
                            let cache =
                                match tryProp u "prompt_tokens_details" with
                                | None -> Some(0L, 0L)
                                | Some details when details.ValueKind = JsonValueKind.Null -> Some(0L, 0L)
                                | Some details when details.ValueKind = JsonValueKind.Object ->
                                    match
                                        optionalTokenProp details "cached_tokens",
                                        optionalTokenProp details "cache_write_tokens"
                                    with
                                    | Some read, Some write -> Some(read, write)
                                    | _ -> None
                                | Some _ -> None

                            match tryTokenProp u "prompt_tokens", tryTokenProp u "completion_tokens", cache with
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
                            match tryProp d.RootElement "choices" with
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
            | Some why -> return failwithf "openai stream failed: %s" why
            | None when not stream.doneMarker -> return failwith "openai stream ended before [DONE]"
            | None when stream.finish.IsNone -> return failwith "openai stream ended without a finish_reason"
            | None when
                (stream.tools |> Map.toList |> List.map fst)
                <> List.init (Map.count stream.tools) id
                ->
                return failwith "openai stream ended with non-contiguous tool_call indexes"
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
                                           arguments = tool.arguments |} |})
                            |> List.toArray

                        let nativeContent: obj = if content = "" then null else box content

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
        (blobs: BlobStore)
        (maxTokens: int option)
        (reasoningEffort: string option)
        : ModelClient =
        { binding = modelBinding "openai-chat" model baseUrl key
          respond =
            fun prompt ct ->
                task {
                    do! validateFrameBlobs blobs prompt
                    let! msgs = openAiMessages blobs prompt.recent

                    let system = renderSystem prompt
                    let tools = openAiTools prompt.catalog
                    let body = openAiBody model system msgs tools maxTokens reasoningEffort

                    return!
                        openAiStreamReply
                            maxResponseBytes
                            (baseUrl.TrimEnd '/' + "/chat/completions")
                            [ "Authorization", "Bearer " + key ]
                            body
                            ct
                } }
