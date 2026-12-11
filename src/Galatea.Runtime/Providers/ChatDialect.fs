namespace Galatea.App.Providers

open System
open Galatea.App.Common
open System.Text.Json
open Galatea.Agent
open RequestPayload
open Galatea.App.Common.ResultWorkflow

/// OpenAI-compatible Chat Completions requests and streams.
/// Native data: plaintext reasoning and signed extensions, replayed at their original levels.
module internal ChatDialect =
    let private chatBlock (block: Block) : RequestPayload =
        match block with
        | Block.Text value -> node [ "type", text "text"; "text", text value ]
        | Block.Image(mediaType, data, detail) ->
            node
                [
                    "type", text "image_url"
                    "image_url", node [ "url", Blocks.dataUrl mediaType data; "detail", text detail ]
                ]

    let private messageContent blocks =
        if Blocks.hasImage blocks then
            blocks |> List.map chatBlock |> array
        else
            text (Blocks.joinedText blocks)

    let private userMessage blocks : RequestPayload =
        node [ "role", text "user"; "content", messageContent blocks ]

    let private assistant (model: RequestModel) (turn: AssistantTurn) : RequestPayload =
        let replay =
            match Native.matching model turn.native with
            | Some(NativeData.ChatContent chat) -> Some chat
            | _ -> None

        let visible = Presentation.assistantText turn.parts

        node
            [
                "role", text "assistant"
                if visible <> "" || turn.calls.IsEmpty || not model.configuration.isDefaultEndpoint then
                    "content", text visible
                if not turn.calls.IsEmpty then
                    "tool_calls",
                    turn.calls
                    |> List.map (fun call ->
                        node
                            [
                                "id", text call.id
                                "type", text "function"
                                "function", node [ "name", text call.name; "arguments", text call.arguments ]
                                match replay |> Option.bind (fun chat -> chat.toolExtras.TryFind call.id) with
                                | Some extra -> "extra_content", RequestPayload.Json extra
                                | None -> ()
                            ])
                    |> array
                match replay with
                | Some chat ->
                    if chat.reasoning <> "" then
                        "reasoning_content", text chat.reasoning

                    match chat.messageExtra with
                    | Some extra -> "extra_content", RequestPayload.Json extra
                    | None -> ()
                | None -> ()
            ]

    /// Rendered messages and the tool-result images waiting for the next non-result message (newest first).
    [<NoEquality; NoComparison>]
    type private Rendering =
        {
            messages: RequestPayload list
            images: Block list
        }

    /// Endpoints with text-only tool messages receive their images in a user message after the results.
    let private flush (rendering: Rendering) =
        match rendering.images with
        | [] -> rendering
        | images ->
            {
                messages = userMessage (List.rev images) :: rendering.messages
                images = []
            }

    let private add (model: RequestModel) images toolImages (rendering: Rendering) (message: Message) =
        match message.body with
        | MessageBody.Result(callId, reply) ->
            let blocks = Blocks.ofReply model.imageInput images message.session reply

            let tool =
                node
                    [
                        "role", text "tool"
                        "tool_call_id", text callId
                        "content",
                        (if toolImages then
                             messageContent blocks
                         else
                             text (Blocks.joinedText blocks))
                    ]

            let pending =
                if not toolImages && Blocks.hasImage blocks then
                    List.rev (Block.Text("Images from tool call " + callId + ":") :: blocks)
                else
                    []

            {
                messages = tool :: rendering.messages
                images = pending @ rendering.images
            }
        | MessageBody.Input _
        | MessageBody.Summary _
        | MessageBody.Notice _ ->
            let flushed = flush rendering

            match Blocks.ofInput model.imageInput images message.session message.body with
            | Some blocks ->
                { flushed with
                    messages = userMessage blocks :: flushed.messages
                }
            | None -> flushed
        | MessageBody.Assistant turn ->
            let flushed = flush rendering

            { flushed with
                messages = assistant model turn :: flushed.messages
            }

    let private isDeepSeek (model: RequestModel) =
        ProviderPresets.officialCompatibleAt (Some model.configuration.baseUrl) = Some ProviderPresets.deepSeek

    let render (model: RequestModel) (images: Images) (request: ModelRequest) =
        let deepSeek = isDeepSeek model

        let instructions =
            [
                if not (String.IsNullOrWhiteSpace request.instructions) then
                    node [ "role", text "system"; "content", text request.instructions ]
            ]

        let rendered =
            request.messages
            |> List.fold (add model images deepSeek) { messages = []; images = [] }
            |> flush

        let tools =
            request.tools
            |> List.map (fun tool ->
                node
                    [
                        "type", text "function"
                        "function",
                        node
                            [
                                "name", text tool.name
                                "description", text tool.description
                                "parameters", RequestPayload.Json(parse tool.schema)
                            ]
                    ])

        node
            [
                "model", text model.model
                "messages", array (instructions @ List.rev rendered.messages)
                if model.configuration.isDefaultEndpoint then
                    "max_completion_tokens", number model.configuration.maxOutputTokens
                else
                    "max_tokens", number model.configuration.maxOutputTokens
                "stream", boolean true
                "stream_options", node [ "include_usage", boolean true ]
                if not tools.IsEmpty then
                    "tools", array tools
                match request.responseSchema with
                | Some raw ->
                    let schema = parse raw
                    let fineTuned = model.model.StartsWith("ft:", StringComparison.Ordinal)

                    "response_format",
                    node
                        [
                            "type", text "json_schema"
                            "json_schema",
                            node
                                [
                                    "name", text "response"
                                    "schema", RequestPayload.Json schema
                                    "strict",
                                    boolean (ProviderJson.supportsStrict ProviderDialect.Chat fineTuned schema)
                                ]
                        ]
                | None -> ()
                match model.reasoning with
                | RequestReasoning.ThinkingDisabled -> "enable_thinking", boolean false
                | RequestReasoning.Effort(Some "none") when deepSeek -> "thinking", node [ "type", text "disabled" ]
                | RequestReasoning.Effort(Some effort) -> "reasoning_effort", text effort
                | RequestReasoning.Effort None -> ()
            ]

    type TokenCounts =
        {
            prompt: int64 option
            completion: int64 option
            total: int64 option
            cacheRead: int64
            cacheWrite: int64
        }

        member this.HasCounts =
            this.prompt.IsSome && (this.completion.IsSome || this.total.IsSome)

    let private noCounts =
        {
            prompt = None
            completion = None
            total = None
            cacheRead = 0L
            cacheWrite = 0L
        }

    let private mergeUsage prior root =
        Json.present "usage" root
        |> Option.map (fun value ->
            let detail name =
                Json.present "prompt_tokens_details" value |> Option.bind (Json.count name)

            let count name previous =
                Json.count name value |> Option.orElse previous

            {
                prompt = count "prompt_tokens" prior.prompt
                completion = count "completion_tokens" prior.completion
                total = count "total_tokens" prior.total
                cacheRead =
                    detail "cached_tokens"
                    |> Option.orElseWith (fun () -> Json.count "prompt_cache_hit_tokens" value)
                    |> Option.defaultValue prior.cacheRead
                cacheWrite = detail "cache_write_tokens" |> Option.defaultValue prior.cacheWrite
            })
        |> Option.defaultValue prior

    let private usage (model: RequestModel) (counts: TokenCounts) : Usage =
        let output =
            match counts.total, counts.prompt with
            | Some total, Some prompt when
                total >= prompt
                && (counts.completion.IsNone
                    || ProviderPresets.officialCompatibleAt (Some model.configuration.baseUrl) =
                        Some ProviderPresets.grok)
                ->
                total - prompt
            | _ -> defaultArg counts.completion 0L

        {
            input = defaultArg counts.prompt 0L
            output = output
            cacheRead = counts.cacheRead
            cacheWrite = counts.cacheWrite
        }

    let private allowsCalls =
        function
        | "tool_calls"
        | "function_call"
        | "stop" -> true
        | _ -> false

    let stopReason (calls: ToolCall list) =
        function
        | "stop" when not calls.IsEmpty -> StopReason.ToolUse
        | "stop" -> StopReason.Natural
        | "tool_calls" -> StopReason.ToolUse
        | "function_call" when not calls.IsEmpty -> StopReason.ToolUse
        | "length" -> StopReason.OutputLimit
        | other -> StopReason.Other other

    let private addCall contribution extra (acc: TurnAccumulator, extras: Map<string, JsonElement>) =
        let next = TurnAccumulator.add acc contribution

        match contribution, extra with
        | TurnContribution.Call(id, _, _, _), Some value when
            next.calls.ids.Contains id && not (acc.calls.ids.Contains id)
            ->
            next, extras.Add(id, value)
        | _ -> next, extras

    let private turn model parts reasoning messageExtra finish usage (acc, toolExtras) =
        let acc = TurnAccumulator.add acc (TurnContribution.Text(parts, None))

        let acc =
            TurnAccumulator.add acc (TurnContribution.Reasoning(Option.toList reasoning, None))

        let stop = stopReason (Calls.toList acc.calls) finish

        let native =
            if
                Option.isSome reasoning
                || Option.isSome messageExtra
                || not (Map.isEmpty toolExtras)
            then
                Some(
                    NativeData.ChatContent
                        {
                            reasoning = Option.defaultValue "" reasoning
                            messageExtra = messageExtra
                            toolExtras = toolExtras
                        }
                )
            else
                None

        TurnAccumulator.toTurnWithNative model native [] usage stop acc

    let private messageCall (call: JsonElement) =
        result {
            let! kind = Json.optText "type" call

            match kind with
            | Some value when value <> "function" -> return TurnContribution.Rejected "unsupported Chat tool type."
            | _ ->
                let! definition = Json.obj "function" call
                let! id = Json.text "id" call
                let! name = Json.text "name" definition
                let! arguments = Json.text "arguments" definition
                return TurnContribution.Call(id, name, arguments, None)
        }
        |> Result.defaultWith (fun failure -> TurnContribution.Rejected failure.message)

    let decode (model: RequestModel) (root: JsonElement) =
        result {
            do! ProviderErrors.check root
            let! choices = Json.items "choices" root

            let! choice =
                choices
                |> List.tryHead
                |> Option.map Ok
                |> Option.defaultValue (Error(Fault.malformed "Chat response has no choice."))

            let! message = Json.obj "message" choice
            let! visible = Json.optText "content" message
            let! refusal = Json.optText "refusal" message
            let! finish = Json.text "finish_reason" choice

            let! toolCalls =
                if allowsCalls finish then
                    Json.optItems "tool_calls" message
                else
                    Ok []

            let! reasoning = Json.optText "reasoning_content" message

            let parts =
                (visible |> Option.filter ((<>) "") |> Option.toList) @ Option.toList refusal

            let acc =
                toolCalls
                |> List.fold
                    (fun acc call -> addCall (messageCall call) (ChatReplay.extraContent call) acc)
                    (TurnAccumulator.empty, Map.empty)

            return
                turn
                    model
                    parts
                    reasoning
                    (ChatReplay.extraContent message)
                    finish
                    (mergeUsage (mergeUsage noCounts choice) root |> usage model)
                    acc
        }

    /// One streamed tool call. `arguments` holds fragments newest first.
    [<NoComparison>]
    type ToolParts =
        {
            id: string option
            name: string option
            arguments: string list
            extra: JsonElement option
            supported: bool
        }

    /// Stream state. Text lists hold fragments newest first.
    [<NoComparison>]
    type State =
        {
            text: string list
            reasoning: string list
            refusal: string list
            calls: Map<int, ToolParts>
            messageExtra: JsonElement option
            stop: string option
            usage: TokenCounts
            usageTrailer: bool
            complete: AssistantTurn option
        }

    let initial =
        {
            text = []
            reasoning = []
            refusal = []
            calls = Map.empty
            messageExtra = None
            stop = None
            usage = noCounts
            usageTrailer = false
            complete = None
        }

    /// A Chat stream ends with `[DONE]` or the end of the body, except for a complete reply.
    let isTerminal state = state.complete.IsSome

    /// Servers may repeat id and name on every fragment. A conflicting repeat invalidates the call.
    let private settle (current: string option) (next: string option) =
        match current, next with
        | Some value, Some other when value <> other -> current, false
        | None, _ -> next, true
        | Some _, _ -> current, true

    let private callIndex (calls: Map<int, ToolParts>) (id: string option) (explicitIndex: int option) =
        let knownIndex =
            id
            |> Option.bind (fun id ->
                calls
                |> Map.toSeq
                |> Seq.tryPick (fun (index, parts) -> if parts.id = Some id then Some index else None))

        match explicitIndex, knownIndex with
        | Some index, Some known when index <> known ->
            Error(Fault.malformed "Chat tool index conflicts with its call ID.")
        | Some index, _
        | None, Some index -> Ok index
        | None, None ->
            match Seq.tryLast (Map.toSeq calls) with
            | None when id.IsNone -> Error(Fault.malformed "Chat tool fragment has no index or ID.")
            | None -> Ok 0
            | Some(_, _) when id.IsNone && calls.Count > 1 ->
                Error(Fault.malformed "Chat tool fragment has no index or ID and matches multiple calls.")
            | Some(last, parts) when id.IsSome && parts.id.IsSome -> Ok(last + 1)
            | Some(last, _) -> Ok last

    let private settleExtra prior next =
        match prior, next with
        | Some first, Some second when ChatReplay.signature first <> ChatReplay.signature second ->
            Error(Fault.malformed "Chat reported conflicting extra_content signatures.")
        | _ ->
            Ok(
                prior
                |> Option.orElseWith (fun () -> next |> Option.map (fun (value: JsonElement) -> value.Clone()))
            )

    let private toolFragment (calls: Map<int, ToolParts>) (item: JsonElement) =
        result {
            let! id = Json.optText "id" item |> Result.map (Option.filter ((<>) ""))

            let! explicitIndex =
                match Json.field "index" item with
                | Some _ -> Json.int32 "index" item |> Result.map Some
                | None -> Ok None

            let! index = callIndex calls id explicitIndex
            do! Json.check (index >= 0) "Invalid Chat tool index."
            let! kind = Json.optText "type" item
            let! definition = Json.optObj "function" item

            let! name, fragment =
                match definition with
                | None -> Ok(None, None)
                | Some fn ->
                    result {
                        let! name = Json.optText "name" fn
                        let! arguments = Json.optText "arguments" fn
                        return name |> Option.filter ((<>) ""), arguments
                    }

            let parts =
                calls.TryFind index
                |> Option.defaultValue
                    {
                        id = None
                        name = None
                        arguments = []
                        extra = None
                        supported = true
                    }

            let settledId, idAgrees = settle parts.id id
            do! Json.check idAgrees "Chat tool index conflicts with its call ID."
            let settledName, nameAgrees = settle parts.name name
            let! extra = settleExtra parts.extra (ChatReplay.extraContent item)

            return
                calls.Add(
                    index,
                    {
                        id = settledId
                        name = settledName
                        arguments = Option.toList fragment @ parts.arguments
                        extra = extra
                        supported = parts.supported && nameAgrees && (kind |> Option.forall ((=) "function"))
                    }
                )
        }

    let private choiceDelta (state: State) (choice: JsonElement) =
        result {
            let! index = Json.int32 "index" choice

            if index <> 0 then
                return state, []
            else
                let! finish =
                    Json.optText "finish_reason" choice |> Result.map (Option.filter ((<>) ""))

                do!
                    Json.check
                        (state.stop.IsNone || finish.IsNone || state.stop = finish)
                        "Chat choice reported a conflicting finish reason."

                let stop = finish |> Option.orElse state.stop
                let! delta = Json.optObj "delta" choice

                match delta with
                | None -> return { state with stop = stop }, []
                | Some delta ->
                    let nonEmpty name =
                        Json.optText name delta |> Result.map (Option.filter ((<>) ""))

                    let! visible = nonEmpty "content"
                    let! refusal = nonEmpty "refusal"
                    let! reasoning = nonEmpty "reasoning_content"
                    let! fragments = Json.optItems "tool_calls" delta
                    let extra = ChatReplay.extraContent delta
                    let! messageExtra = settleExtra state.messageExtra extra

                    do!
                        Json.check
                            (state.stop.IsNone
                             || (visible.IsNone
                                 && refusal.IsNone
                                 && reasoning.IsNone
                                 && fragments.IsEmpty
                                 && extra.IsNone))
                            "Chat choice continued after its finish reason."

                    let! calls =
                        fragments
                        |> List.fold
                            (fun acc item -> acc |> Result.bind (fun calls -> toolFragment calls item))
                            (Ok state.calls)

                    let deltas =
                        [
                            yield!
                                visible
                                |> Option.map (fun text -> { reasoning = false; text = text })
                                |> Option.toList
                            yield!
                                refusal
                                |> Option.map (fun text -> { reasoning = false; text = text })
                                |> Option.toList
                            yield!
                                reasoning
                                |> Option.map (fun text -> { reasoning = true; text = text })
                                |> Option.toList
                        ]

                    return
                        { state with
                            text = Option.toList visible @ state.text
                            reasoning = Option.toList reasoning @ state.reasoning
                            refusal = Option.toList refusal @ state.refusal
                            calls = calls
                            messageExtra = messageExtra
                            stop = stop
                        },
                        deltas
        }

    /// Applies one stream event.
    let step (model: RequestModel) (state: State) (event: JsonElement) =
        result {
            if
                (Json.field "choices" event).IsSome
                && Json.peekText "object" event = Some "chat.completion"
            then
                do! Json.check state.stop.IsNone "Chat choice continued after its finish reason."
                let! complete = decode model event
                return { state with complete = Some complete }, []
            else
                do! ProviderErrors.check event
                let! choices = Json.optItems "choices" event

                let! next, deltas =
                    choices
                    |> List.fold
                        (fun acc choice ->
                            acc
                            |> Result.bind (fun (current, deltas) ->
                                choiceDelta current choice
                                |> Result.map (fun (next, more) -> next, deltas @ more)))
                        (Ok(state, []))

                let choice =
                    choices |> List.tryFind (fun choice -> Json.count "index" choice = Some 0L)

                let observed =
                    choice
                    |> Option.map (mergeUsage state.usage)
                    |> Option.defaultValue state.usage
                    |> fun counts -> mergeUsage counts event

                let usagePresent =
                    (Json.present "usage" event).IsSome
                    || (choice |> Option.bind (Json.present "usage")).IsSome

                return
                    { next with
                        usage = observed
                        usageTrailer = state.usageTrailer || (next.stop.IsSome && usagePresent && observed.HasCounts)
                    },
                    deltas
        }

    let finish (model: RequestModel) ending (state: State) =
        let vendor = ProviderPresets.officialCompatibleAt (Some model.configuration.baseUrl)

        let expectsUsage =
            model.configuration.isDefaultEndpoint
            || vendor
               |> Option.exists (fun v ->
                   v = ProviderPresets.deepSeek
                   || v = ProviderPresets.qwen
                   || v = ProviderPresets.kimi
                   || v = ProviderPresets.grok)

        let expectsDone = expectsUsage || vendor = Some ProviderPresets.glm

        match state.complete, state.stop with
        | Some complete, _ -> Ok complete
        | None, None -> Error(Fault.malformed "Chat stream ended without a finish reason.")
        | None, Some _ when expectsDone && ending <> StreamEnd.Done ->
            Error(Fault.malformed "Chat stream ended before [DONE].")
        | None, Some _ when expectsUsage && not state.usageTrailer ->
            Error(Fault.malformed "Chat stream ended without the requested usage trailer.")
        | None, Some reason ->
            let joined values = values |> List.rev |> String.concat ""

            let parts = [ joined state.text; joined state.refusal ] |> List.filter ((<>) "")

            let acc =
                (if allowsCalls reason then state.calls else Map.empty)
                |> Map.fold
                    (fun acc index parts ->
                        let contribution =
                            if parts.arguments.IsEmpty then
                                TurnContribution.Rejected $"Chat tool call %d{index} had no arguments fragment."
                            elif parts.supported then
                                TurnContribution.Call(
                                    Option.defaultValue "" parts.id,
                                    Option.defaultValue "" parts.name,
                                    joined parts.arguments,
                                    None
                                )
                            else
                                TurnContribution.Rejected
                                    $"Chat tool call %d{index} had an unsupported type or conflicting identity."

                        addCall contribution parts.extra acc)
                    (TurnAccumulator.empty, Map.empty)

            let reasoning =
                state.reasoning |> List.tryHead |> Option.map (fun _ -> joined state.reasoning)

            Ok(turn model parts reasoning state.messageExtra reason (usage model state.usage) acc)
