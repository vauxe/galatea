namespace Galatea.App.Providers

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Agent
open Galatea.App.Common
open RequestPayload
open Galatea.App.Common.ResultWorkflow

/// OpenAI and ChatGPT Responses requests and streams.
/// Native data: the turn's replayable output items in output order.
module internal ResponsesDialect =
    let private replayable (item: JsonElement) =
        item.ValueKind = JsonValueKind.Object
        && match Json.field "id" item with
           | None -> true
           | Some id -> id.ValueKind = JsonValueKind.String || id.ValueKind = JsonValueKind.Null

    let private replayItems items =
        let _, replay =
            items
            |> Seq.fold
                (fun (pending, replay) item ->
                    match item with
                    | Some item ->
                        match Json.peekText "type" item with
                        | Some "reasoning" -> item :: pending, replay
                        | Some("message" | "function_call") -> [], item :: (pending @ replay)
                        | _ -> [], replay
                    | None -> [], replay)
                ([], [])

        List.rev replay

    let private isSubscription (model: RequestModel) =
        ProviderKinds.isSubscription model.configuration.kind

    // Responses strict schemas require every property. A null content represents omission on the wire.
    let private toolParameters (tool: ToolSpec) =
        let schema = parse tool.schema

        if tool.name <> BuiltInTool.Memory then
            schema
        else
            let parameters = ProviderJson.objectNode schema
            let properties = nonNull parameters["properties"]
            let content = nonNull properties["content"]
            content["type"] <- JsonNode.Parse """["string","null"]"""

            content["description"] <-
                ProviderJson.text "Provide text for write and append. Use null for read and clear."

            (nonNull parameters["required"]).AsArray().Add(ProviderJson.text "content")
            parse (parameters.ToJsonString())

    let private memoryArguments arguments =
        match Json.parse arguments with
        | Ok root when root.EnumerateObject() |> Seq.length = 2 ->
            match Json.peekText "action" root, Json.field "content" root with
            | Some(("read" | "clear") as action), Some content when content.ValueKind = JsonValueKind.Null ->
                $"""{{"action":"{action}"}}"""
            | _ -> arguments
        | _ -> arguments

    let private content (blocks: Block list) : RequestPayload =
        if Blocks.hasImage blocks then
            blocks
            |> List.map (fun block ->
                match block with
                | Block.Text value -> node [ "type", text "input_text"; "text", text value ]
                | Block.Image(mediaType, data, detail) ->
                    node
                        [
                            "type", text "input_image"
                            "image_url", Blocks.dataUrl mediaType data
                            "detail", text detail
                        ])
            |> array
        else
            text (Blocks.joinedText blocks)

    let private call (model: RequestModel) (value: ToolCall) : RequestPayload =
        node
            [
                "type", text "function_call"
                if isSubscription model then
                    "namespace", text "functions"
                "call_id", text value.id
                "name", text value.name
                "arguments", text value.arguments
            ]

    let private contribution (model: RequestModel) (item: JsonElement) =
        let native = if replayable item then Some item else None

        result {
            let! kind = Json.text "type" item

            match kind with
            | "message" ->
                let! parts = Json.items "content" item

                let! texts =
                    parts
                    |> Json.traverse (fun part ->
                        result {
                            let! partKind = Json.text "type" part

                            match partKind with
                            | "output_text" -> return! Json.text "text" part |> Result.map Some
                            | "refusal" -> return! Json.text "refusal" part |> Result.map Some
                            | _ -> return None
                        })

                let assistant =
                    native |> Option.filter (Json.peekText "role" >> (=) (Some "assistant"))

                return TurnContribution.Text(List.choose id texts, assistant)
            | "function_call" ->
                let! ns = Json.optText "namespace" item
                let! status = Json.optText "status" item

                match ns, status with
                | Some value, _ when not (isSubscription model && value = "functions") ->
                    return TurnContribution.Rejected "the call uses an unsupported tool namespace."
                | _, Some value when value <> "completed" -> return TurnContribution.Rejected "the call was incomplete."
                | _ ->
                    let! callId = Json.text "call_id" item
                    let! name = Json.text "name" item
                    let! arguments = Json.text "arguments" item

                    let arguments =
                        if name = BuiltInTool.Memory then
                            memoryArguments arguments
                        else
                            arguments

                    return TurnContribution.Call(callId, name, arguments, native)
            | "reasoning" ->
                let texts field expected =
                    result {
                        let! parts = Json.optItems field item

                        return!
                            parts
                            |> Json.traverse (fun part ->
                                result {
                                    let! kind = Json.text "type" part

                                    if kind = expected then
                                        return! Json.text "text" part |> Result.map Some
                                    else
                                        return None
                                })
                            |> Result.map (List.choose id)
                    }

                let! summary = texts "summary" "summary_text"

                let! visible =
                    if summary.IsEmpty then
                        texts "content" "reasoning_text"
                    else
                        Ok summary

                return TurnContribution.Reasoning(visible, native)
            | _ -> return TurnContribution.Ignored
        }
        |> Result.defaultWith (fun failure ->
            TurnContribution.Rejected $"a malformed output item was discarded (%s{failure.message})")

    let private storedItem model item =
        match contribution model item with
        | TurnContribution.Text(_, native)
        | TurnContribution.Reasoning(_, native) -> native
        | TurnContribution.Call(id, name, arguments, native) when
            not (String.IsNullOrWhiteSpace id || String.IsNullOrWhiteSpace name)
            ->
            Calls.arguments arguments |> Result.toOption |> Option.bind (fun _ -> native)
        | _ -> None

    /// The input items one stored message contributes.
    let private items (model: RequestModel) images (message: Message) : RequestPayload list =
        match message.body with
        | MessageBody.Input _
        | MessageBody.Summary _
        | MessageBody.Notice _ ->
            Blocks.ofInput model.imageInput images message.session message.body
            |> Option.map (fun blocks -> [ node [ "role", text "user"; "content", content blocks ] ])
            |> Option.defaultValue []
        | MessageBody.Result(callId, reply) ->
            [
                node
                    [
                        "type", text "function_call_output"
                        "call_id", text callId
                        "output", content (Blocks.ofReply model.imageInput images message.session reply)
                    ]
            ]
        | MessageBody.Assistant turn ->
            let neutral () =
                let visible = Presentation.assistantText turn.parts

                [
                    if visible <> "" then
                        node [ "role", text "assistant"; "content", text visible ]
                    yield! turn.calls |> List.map (call model)
                ]

            match Native.matching model turn.native with
            | Some(NativeData.ResponsesItems saved) ->
                let replay = saved |> Seq.map (storedItem model) |> replayItems

                let replayedCalls =
                    replay
                    |> List.choose (fun item ->
                        if Json.peekText "type" item = Some "function_call" then
                            Json.peekText "call_id" item
                        else
                            None)

                if not replay.IsEmpty && replayedCalls = (turn.calls |> List.map _.id) then
                    replay |> List.map RequestPayload.Json
                else
                    neutral ()
            | _ -> neutral ()

    /// Session identity for prompt caching and prefix item identities.
    let session (request: ModelRequest) =
        request.messages
        |> List.tryLast
        |> Option.map (fun message ->
            let (SessionId id) = message.session
            id)
        |> Option.defaultValue ""

    let render (model: RequestModel) (images: Images) (request: ModelRequest) =
        let subscription = isSubscription model
        let key = session request

        let fineTuned = model.model.StartsWith("ft:", StringComparison.Ordinal)

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = toolParameters tool

                node
                    [
                        "type", text "function"
                        "name", text tool.name
                        "description", text tool.description
                        "parameters", RequestPayload.Json schema
                        "strict", boolean (ProviderJson.supportsStrict ProviderDialect.Responses fineTuned schema)
                    ])

        let prefixId kind (value: string) =
            text (kind + "_" + (Digest.hex (key + "\n" + value)).Substring(0, 48))

        let declarations () =
            array
                [
                    node
                        [
                            "type", text "namespace"
                            "name", text "functions"
                            "description", text ""
                            "tools", array tools
                        ]
                ]

        let prefix: RequestPayload list =
            [
                if subscription && not tools.IsEmpty then
                    let declared = declarations ()

                    node
                        [
                            "type", text "additional_tools"
                            "id", prefixId "at" (toJson declared)
                            "role", text "developer"
                            "tools", declared
                        ]
                if not (String.IsNullOrEmpty request.instructions) then
                    node
                        [
                            "type", text "message"
                            if subscription then
                                "id", prefixId "msg" request.instructions
                            "role", text "developer"
                            "content", array [ node [ "type", text "input_text"; "text", text request.instructions ] ]
                        ]
            ]

        let input =
            prefix @ (request.messages |> List.collect (items model images)) |> array

        let reasoning =
            [
                match model.reasoning with
                | RequestReasoning.Effort(Some effort) -> "effort", text effort
                | _ -> ()
                if not model.suppressThinking then
                    match model.configuration.reasoningSummary with
                    | Some ReasoningSummary.None -> ()
                    | Some value -> "summary", text value.key
                    | None when subscription -> "summary", text "auto"
                    | None -> ()
            ]

        node
            [
                "model", text model.model
                "stream", boolean true
                "input", input
                "tool_choice", text "auto"
                "store", boolean false
                "parallel_tool_calls", boolean true
                // The API limits cache keys to 64 characters; a SHA-256 hex digest is exactly 64.
                "prompt_cache_key", text (Digest.hex key)
                "include", array [ text "reasoning.encrypted_content" ]
                if not subscription then
                    "tools", array tools
                    "max_output_tokens", number model.configuration.maxOutputTokens
                if not reasoning.IsEmpty then
                    "reasoning", node reasoning
                match request.responseSchema with
                | Some raw ->
                    let schema = parse raw

                    "text",
                    node
                        [
                            "format",
                            node
                                [
                                    "type", text "json_schema"
                                    "name", text "response"
                                    "schema", RequestPayload.Json schema
                                    "strict",
                                    boolean (ProviderJson.supportsStrict ProviderDialect.Responses fineTuned schema)
                                ]
                        ]
                | None -> ()
            ]

    /// `input_tokens` counts all input tokens, including cached ones.
    let usage root =
        match Json.present "usage" root with
        | Some value ->
            let detail name =
                Json.present "input_tokens_details" value
                |> Option.bind (Json.count name)
                |> Option.defaultValue 0L

            {
                input = Json.count "input_tokens" value |> Option.defaultValue 0L
                output = Json.count "output_tokens" value |> Option.defaultValue 0L
                cacheRead = detail "cached_tokens"
                cacheWrite = detail "cache_write_tokens"
            }
        | None -> Usage.zero

    let private stopReason (calls: ToolCall list) (status: string option) (reason: string option) =
        match status, reason with
        | Some "completed", _ when calls.IsEmpty -> Ok StopReason.Natural
        | Some "completed", _ -> Ok StopReason.ToolUse
        | Some "incomplete", Some "max_output_tokens" -> Ok StopReason.OutputLimit
        | Some "incomplete", Some other -> Ok(StopReason.Other other)
        | Some "incomplete", None -> Ok(StopReason.Other "incomplete")
        | _ -> Error(Fault.malformed "Response is not terminal.")

    let internal decodeOutput model streamedReasoning status root (output: JsonElement list) =
        result {
            let items, acc =
                output
                |> List.mapFold
                    (fun acc item ->
                        let entry =
                            if status <> Some "completed" && Json.peekText "type" item = Some "function_call" then
                                TurnContribution.Ignored
                            else
                                contribution model item

                        let next = TurnAccumulator.add acc entry
                        List.tryHead next.native, { next with native = [] })
                    TurnAccumulator.empty

            let acc =
                { acc with
                    native = replayItems items |> List.rev
                }

            let reason =
                Json.present "incomplete_details" root |> Option.bind (Json.peekText "reason")

            let! stop = stopReason (Calls.toList acc.calls) status reason

            return TurnAccumulator.toTurn model NativeData.ResponsesItems [ streamedReasoning ] (usage root) stop acc
        }

    let private cancelled =
        Fault.create ProviderErrorKind.Other "Provider cancelled the response."

    /// Stream state. `summary` holds reasoning deltas newest first.
    [<NoComparison>]
    type State =
        {
            completed: Map<int, JsonElement>
            finalArguments: Map<int, string * string>
            summary: string list
            terminal: AssistantTurn option
        }

    let initial =
        {
            completed = Map.empty
            finalArguments = Map.empty
            summary = []
            terminal = None
        }

    let isTerminal state = state.terminal.IsSome

    let private checkItem (terminal: JsonElement) (doneItem: JsonElement) =
        let compatible name =
            match Json.peekText name terminal, Json.peekText name doneItem with
            | Some left, Some right -> left = right
            | _ -> true

        Json.check
            (terminal.ValueKind = JsonValueKind.Object
             && doneItem.ValueKind = JsonValueKind.Object
             && Json.peekText "type" terminal = Json.peekText "type" doneItem
             && List.forall compatible [ "id"; "call_id"; "name"; "role"; "namespace"; "status"; "arguments" ])
            "Response output item conflicts with its output_item.done event."

    let private mergeItem (terminal: JsonElement) (doneItem: JsonElement) =
        result {
            do! checkItem terminal doneItem
            let merged = ProviderJson.objectNode terminal

            for field in doneItem.EnumerateObject() do
                if
                    not (merged.ContainsKey field.Name)
                    || ((field.Name = "id" || field.Name = "encrypted_content")
                        && isNull merged[field.Name])
                then
                    merged[field.Name] <- ProviderJson.valueNode field.Value

            return Json.element merged
        }

    let private checkArguments (itemId, arguments) item =
        Json.check
            (Json.peekText "type" item = Some "function_call"
             && Json.peekText "id" item = Some itemId
             && Json.peekText "arguments" item = Some arguments)
            "Response function call conflicts with its function_call_arguments.done event."

    let private assemble (state: State) (response: JsonElement) =
        result {
            let! assembled =
                match Json.field "output" response with
                | Some _ ->
                    result {
                        let! output = Json.items "output" response
                        let count = output.Length

                        do!
                            Json.check
                                (state.completed |> Map.forall (fun index _ -> index < count))
                                "Terminal response omits an output_item.done item."

                        return!
                            output
                            |> List.indexed
                            |> Json.traverse (fun (index, item) ->
                                match state.completed.TryFind index with
                                | Some doneItem -> mergeItem item doneItem
                                | None -> Ok item)
                            |> Result.map (List.indexed >> Map.ofList)
                    }
                | None -> Ok state.completed

            let indexed = Map.toList assembled

            do!
                Json.check
                    (indexed |> List.mapi (fun index (key, _) -> index = key) |> List.forall id)
                    "Response output has missing items."

            for KeyValue(index, finalArguments) in state.finalArguments do
                match assembled.TryFind index with
                | Some item -> do! checkArguments finalArguments item
                | None -> do! Json.check false "Terminal response omits a function_call_arguments.done item."

            return List.map snd indexed
        }

    let private complete model state status response =
        result {
            let! output = assemble state response
            let summary = state.summary |> List.rev |> String.concat ""
            let! turn = decodeOutput model summary status response output
            return { state with terminal = Some turn }, []
        }

    /// Applies one stream event.
    let step (model: RequestModel) (state: State) (event: JsonElement) =
        result {
            if
                Json.peekText "type" event = Some "response.cancelled"
                || Json.peekText "status" event = Some "cancelled"
                || (Json.field "response" event |> Option.bind (Json.peekText "status") = Some "cancelled")
            then
                return! Error cancelled

            if
                (Json.field "output" event).IsSome
                && Json.peekText "type" event
                   |> Option.forall (fun kind -> not (kind.StartsWith("response.", StringComparison.Ordinal)))
            then
                do!
                    Json.check
                        (not (isSubscription model))
                        "ChatGPT plan requests require a response.completed stream event."

                do! ProviderErrors.check event
                return! complete model state (Json.peekText "status" event) event
            else
                do! ProviderErrors.check event
                let! kind = Json.text "type" event

                match kind with
                | "response.output_text.delta"
                | "response.refusal.delta" ->
                    let! delta = Json.text "delta" event
                    return state, [ { reasoning = false; text = delta } ]
                | "response.reasoning_text.delta"
                | "response.reasoning_summary_text.delta" when RequestModel.visibleReasoning model ->
                    let! delta = Json.text "delta" event

                    return
                        { state with
                            summary = delta :: state.summary
                        },
                        [ { reasoning = true; text = delta } ]
                | "response.function_call_arguments.done" ->
                    let! index = Json.int32 "output_index" event
                    let! itemId = Json.text "item_id" event
                    let! arguments = Json.text "arguments" event
                    let finalArguments = itemId, arguments

                    do!
                        Json.check
                            (index >= 0
                             && (state.finalArguments.TryFind index |> Option.forall ((=) finalArguments)))
                            "Invalid or conflicting function_call_arguments.done event."

                    match state.completed.TryFind index with
                    | Some item -> do! checkArguments finalArguments item
                    | None -> ()

                    return
                        { state with
                            finalArguments = state.finalArguments.Add(index, finalArguments)
                        },
                        []
                | "response.output_item.done" ->
                    let! index = Json.int32 "output_index" event
                    let! item = Json.required "item" event

                    do!
                        Json.check
                            (index >= 0 && not (state.completed.ContainsKey index))
                            "Invalid or repeated response output index."

                    match state.finalArguments.TryFind index with
                    | Some finalArguments -> do! checkArguments finalArguments item
                    | None -> ()

                    return
                        { state with
                            completed = state.completed.Add(index, item.Clone())
                        },
                        []
                | "response.completed"
                | "response.incomplete" ->
                    let! response = Json.obj "response" event

                    do!
                        Json.check
                            (not (isSubscription model) || kind = "response.completed")
                            "ChatGPT plan inference was incomplete; no completed response was received."

                    do! ProviderErrors.check response

                    let expected =
                        if kind = "response.completed" then
                            "completed"
                        else
                            "incomplete"

                    let! status =
                        match Json.field "status" response with
                        | None -> Ok None
                        | Some status -> Json.textValue "status" (Some status) |> Result.map Some

                    do!
                        Json.check
                            (status |> Option.forall ((=) expected))
                            "Response terminal event has a conflicting status."

                    do!
                        Json.check
                            ((Json.field "output" response).IsSome
                             || (not state.completed.IsEmpty
                                 && (status.IsSome || (Json.peekText "id" response).IsSome)))
                            "Response terminal event is missing output."

                    return! complete model state (Some expected) response
                | "response.failed"
                | "error" -> return! Error(Fault.malformed "Provider returned a failed response.")
                | _ -> return state, []
        }

    let finish state =
        state.terminal
        |> Option.map Ok
        |> Option.defaultValue (Error(Fault.malformed "Stream ended without a terminal response."))
