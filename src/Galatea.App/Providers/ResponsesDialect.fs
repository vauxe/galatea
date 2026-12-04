namespace Galatea.App.Providers

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Agent
open Galatea.App.Common
open ProviderJson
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

    let private content (model: RequestModel) (blocks: Block list) : JsonNode =
        match ModelCapabilities.imageDetail model.configuration model.model with
        | Some detail when Blocks.hasImage blocks ->
            blocks
            |> List.map (fun block ->
                match block with
                | Block.Text value -> node [ "type", text "input_text"; "text", text value ] :> JsonNode
                | Block.Image(mediaType, data) ->
                    node
                        [
                            "type", text "input_image"
                            "image_url", text (Blocks.dataUrl mediaType data)
                            "detail", text detail
                        ])
            |> array
        | Some _ -> text (Blocks.joinedText blocks)
        | None -> text (Blocks.joinedText (Blocks.omitImages blocks))

    let private call (model: RequestModel) (value: ToolCall) : JsonNode =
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
                    return TurnContribution.Call(callId, name, arguments, native)
            | "reasoning" ->
                let! parts = Json.optItems "summary" item

                let! summaries =
                    parts
                    |> Json.traverse (fun part ->
                        result {
                            let! partKind = Json.text "type" part

                            match partKind with
                            | "summary_text" -> return! Json.text "text" part |> Result.map Some
                            | _ -> return None
                        })

                return TurnContribution.Reasoning(List.choose id summaries, native)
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
    let private items (model: RequestModel) images (message: Message) : JsonNode list =
        match message.body with
        | MessageBody.Input _
        | MessageBody.Summary _
        | MessageBody.Notice _ ->
            Blocks.ofInput images message.session message.body
            |> Option.map (fun blocks -> [ node [ "role", text "user"; "content", content model blocks ] :> JsonNode ])
            |> Option.defaultValue []
        | MessageBody.Result(callId, reply) ->
            [
                node
                    [
                        "type", text "function_call_output"
                        "call_id", text callId
                        "output", content model (Blocks.ofReply images message.session reply)
                    ]
            ]
        | MessageBody.Assistant turn ->
            let neutral () =
                let visible = Presentation.assistantText turn.parts

                [
                    if visible <> "" then
                        node [ "role", text "assistant"; "content", text visible ] :> JsonNode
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
                    replay |> List.map (valueNode >> nonNull)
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

        let tools =
            request.tools
            |> List.map (fun tool ->
                let schema = JsonNode.Parse tool.schema

                node
                    [
                        "type", text "function"
                        "name", text tool.name
                        "description", text tool.description
                        "parameters", schema
                        "strict", boolean (supportsStrict ProviderDialect.Responses schema)
                    ]
                :> JsonNode)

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

        let prefix: JsonNode list =
            [
                if subscription && not tools.IsEmpty then
                    let declared = declarations ()

                    node
                        [
                            "type", text "additional_tools"
                            "id", prefixId "at" (declared.ToJsonString())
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
                match model.effort with
                | Some effort -> "effort", text effort
                | None -> ()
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

    let private decodeOutput model streamedReasoning status root (output: JsonElement list) =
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

    /// Decodes a terminal response object into a turn.
    let decode model streamedReasoning root =
        result {
            if Json.peekText "status" root = Some "cancelled" then
                return! Error cancelled

            do! ProviderErrors.check root
            let! output = Json.items "output" root
            return! decodeOutput model streamedReasoning (Json.peekText "status" root) root output
        }

    /// Stream state. `summary` holds reasoning deltas newest first.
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
            let merged = objectNode terminal

            for field in doneItem.EnumerateObject() do
                if
                    not (merged.ContainsKey field.Name)
                    || ((field.Name = "id" || field.Name = "encrypted_content")
                        && isNull merged[field.Name])
                then
                    merged[field.Name] <- valueNode field.Value

            return JsonSerializer.SerializeToElement merged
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
                let! output = assemble state event

                let! terminal =
                    decodeOutput
                        model
                        (state.summary |> List.rev |> String.concat "")
                        (Json.peekText "status" event)
                        event
                        output

                return { state with terminal = Some terminal }, []
            else
                do! ProviderErrors.check event
                let! kind = Json.text "type" event

                match kind with
                | "response.output_text.delta"
                | "response.refusal.delta" ->
                    let! delta = Json.text "delta" event
                    return state, [ { reasoning = false; text = delta } ]
                | "response.reasoning_summary_text.delta" when not (RequestModel.visibleReasoning model) ->
                    return state, []
                | "response.reasoning_summary_text.delta" ->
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

                    let! output = assemble state response
                    let status = Some expected

                    let! terminal =
                        decodeOutput model (state.summary |> List.rev |> String.concat "") status response output

                    return { state with terminal = Some terminal }, []
                | "response.failed"
                | "error" -> return! Error(Fault.malformed "Provider returned a failed response.")
                | _ -> return state, []
        }

    let finish state =
        state.terminal
        |> Option.map Ok
        |> Option.defaultValue (Error(Fault.malformed "Stream ended without a terminal response."))
