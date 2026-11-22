namespace Galatea.App.Providers

open Galatea.App.Common
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Agent
open ProviderJson
open Galatea.App.Common.ResultWorkflow

/// OpenAI-compatible Chat Completions and DeepSeek Chat requests and streams.
/// Native data (DeepSeek only): the plaintext `reasoning_content`, replayed on its assistant message.
module internal ChatDialect =
    let private isDeepSeek (model: RequestModel) =
        model.configuration.kind = ProviderKind.DeepSeekChat

    let private chatBlock (block: Block) : JsonNode =
        match block with
        | Block.Text value -> node [ "type", text "text"; "text", text value ]
        | Block.Image(mediaType, data) ->
            node
                [ "type", text "image_url"
                  "image_url", node [ "url", text (Blocks.dataUrl mediaType data); "detail", text "high" ] ]

    let private content (blocks: Block list) : JsonNode =
        if Blocks.hasImage blocks then
            blocks |> List.map chatBlock |> array
        else
            text (Blocks.joinedText blocks)

    let private userMessage blocks : JsonNode =
        node [ "role", text "user"; "content", content blocks ]

    let private assistant (model: RequestModel) (turn: AssistantTurn) : JsonNode =
        node
            [ "role", text "assistant"
              "content", text (Presentation.assistantText turn.parts)
              if not turn.calls.IsEmpty then
                  "tool_calls",
                  turn.calls
                  |> List.map (fun call ->
                      node
                          [ "id", text call.id
                            "type", text "function"
                            "function", node [ "name", text call.name; "arguments", text call.arguments ] ]
                      :> JsonNode)
                  |> array
              if isDeepSeek model then
                  match Native.matching model turn.native with
                  | Some(NativeData.ChatReasoning reasoning) -> "reasoning_content", text reasoning
                  | _ when model.effort <> Some "none" && not turn.calls.IsEmpty ->
                      "reasoning_content", text (Option.defaultValue "" turn.reasoning)
                  | _ -> () ]

    /// Rendered messages and the tool-result images waiting for the next non-result message (newest first).
    type private Rendering =
        { messages: JsonNode list
          images: Block list }

    /// Chat tool messages carry text only; their images follow in one user message after the results.
    let private flush (rendering: Rendering) =
        match rendering.images with
        | [] -> rendering
        | images ->
            { messages = userMessage (List.rev images) :: rendering.messages
              images = [] }

    let private add model images (rendering: Rendering) (message: Message) =
        match message.body with
        | MessageBody.Result(callId, reply) ->
            let blocks = Blocks.ofReply model images message.session reply

            let tool =
                node
                    [ "role", text "tool"
                      "tool_call_id", text callId
                      "content", text (Blocks.joinedText blocks) ]

            let pending =
                if Blocks.hasImage blocks then
                    List.rev (Block.Text("Images from tool call " + callId + ":") :: blocks)
                else
                    []

            { messages = tool :: rendering.messages
              images = pending @ rendering.images }
        | MessageBody.Input _
        | MessageBody.Summary _
        | MessageBody.Notice _ ->
            let flushed = flush rendering

            match Blocks.ofInput model images message.session message.body with
            | Some blocks ->
                { flushed with
                    messages = userMessage blocks :: flushed.messages }
            | None -> flushed
        | MessageBody.Assistant turn ->
            let flushed = flush rendering

            { flushed with
                messages = assistant model turn :: flushed.messages }

    let render (model: RequestModel) (images: Images) (request: ModelRequest) =
        let deepSeek = isDeepSeek model

        let instructions =
            node
                [ "role", text (if deepSeek then "system" else "developer")
                  "content", text request.instructions ]

        let rendered =
            request.messages
            |> List.fold (add model images) { messages = []; images = [] }
            |> flush

        let tools =
            request.tools
            |> List.map (fun tool ->
                node
                    [ "type", text "function"
                      "function",
                      node
                          [ "name", text tool.name
                            "description", text tool.description
                            "parameters", JsonNode.Parse tool.schema ] ]
                :> JsonNode)

        (node
            [ "model", text model.model
              "messages", array ((instructions :> JsonNode) :: List.rev rendered.messages)
              (if deepSeek then "max_tokens" else "max_completion_tokens"), number model.configuration.maxOutputTokens
              "stream", boolean true
              "stream_options", node [ "include_usage", boolean true ]
              if not tools.IsEmpty then
                  "tools", array tools

                  if not deepSeek then
                      "parallel_tool_calls", boolean false
              match model.effort with
              | Some "none" when deepSeek -> "thinking", node [ "type", text "disabled" ]
              | Some _ when deepSeek -> "thinking", node [ "type", text "enabled" ]
              | Some effort -> "reasoning_effort", text effort
              | None -> () ])
            .ToJsonString()

    /// `prompt_tokens` counts all input tokens, including cached ones.
    let usage root =
        Json.present "usage" root
        |> Option.map (fun value ->
            let detail name =
                Json.present "prompt_tokens_details" value |> Option.bind (Json.count name)

            { input = Json.count "prompt_tokens" value |> Option.defaultValue 0L
              output = Json.count "completion_tokens" value |> Option.defaultValue 0L
              cacheRead =
                detail "cached_tokens"
                |> Option.orElseWith (fun () -> Json.count "prompt_cache_hit_tokens" value)
                |> Option.defaultValue 0L
              cacheWrite = detail "cache_write_tokens" |> Option.defaultValue 0L })

    let stopReason (calls: ToolCall list) =
        function
        | "stop" -> StopReason.Natural
        | "tool_calls" -> StopReason.ToolUse
        | "function_call" when not calls.IsEmpty -> StopReason.ToolUse
        | "length" -> StopReason.OutputLimit
        | other -> StopReason.Other other

    let private turn model parts reasoning finish usage acc =
        let acc = TurnAccumulator.add acc (TurnContribution.Text(parts, None))

        let acc =
            TurnAccumulator.add acc (TurnContribution.Reasoning(Option.toList reasoning, None))

        let stop = stopReason (Calls.toList acc.calls) finish
        let native = reasoning |> Option.map NativeData.ChatReasoning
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
            let! toolCalls = Json.optItems "tool_calls" message
            let! finish = Json.text "finish_reason" choice

            let! reasoning =
                if isDeepSeek model then
                    Json.optText "reasoning_content" message
                else
                    Ok None

            let parts =
                (visible |> Option.filter ((<>) "") |> Option.toList) @ Option.toList refusal

            let acc =
                toolCalls
                |> List.fold (fun acc call -> TurnAccumulator.add acc (messageCall call)) TurnAccumulator.empty

            return turn model parts reasoning finish (usage root |> Option.defaultValue Usage.zero) acc
        }

    /// One streamed tool call. `arguments` holds fragments newest first.
    type ToolParts =
        { id: string option
          name: string option
          arguments: string list
          supported: bool }

    /// Stream state. Text lists hold fragments newest first.
    type State =
        { turn: TurnAccumulator
          refusal: string list
          calls: Map<int, ToolParts>
          stop: string option
          usage: Usage
          complete: AssistantTurn option }

    let initial =
        { turn = TurnAccumulator.empty
          refusal = []
          calls = Map.empty
          stop = None
          usage = Usage.zero
          complete = None }

    /// A Chat stream ends with `[DONE]` or the end of the body, except for a complete reply.
    let isTerminal state = state.complete.IsSome

    /// Servers may repeat id and name on every fragment. A conflicting repeat invalidates the call.
    let private settle (current: string option) (next: string option) =
        match current, next with
        | Some value, Some other when value <> other -> current, false
        | None, _ -> next, true
        | Some _, _ -> current, true

    /// Without an index, a new id starts the next call; other fragments continue the last.
    let private callIndex (calls: Map<int, ToolParts>) (id: string option) (explicitIndex: int option) =
        match explicitIndex with
        | Some index -> index
        | None ->
            match Seq.tryLast (Map.toSeq calls) with
            | None -> 0
            | Some(last, parts) ->
                match id, parts.id with
                | Some next, Some current when next <> current -> last + 1
                | _ -> last

    let private toolFragment (calls: Map<int, ToolParts>) (item: JsonElement) =
        result {
            let! id = Json.optText "id" item |> Result.map (Option.filter ((<>) ""))

            let! explicitIndex =
                match Json.field "index" item with
                | Some _ -> Json.int32 "index" item |> Result.map Some
                | None -> Ok None

            let index = callIndex calls id explicitIndex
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
                    { id = None
                      name = None
                      arguments = []
                      supported = true }

            let settledId, idAgrees = settle parts.id id
            let settledName, nameAgrees = settle parts.name name

            return
                calls.Add(
                    index,
                    { id = settledId
                      name = settledName
                      arguments = Option.toList fragment @ parts.arguments
                      supported =
                        parts.supported
                        && idAgrees
                        && nameAgrees
                        && (kind |> Option.forall ((=) "function")) }
                )
        }

    let private choiceDelta (model: RequestModel) (state: State) (choice: JsonElement) =
        result {
            let! index = Json.int32 "index" choice

            if index <> 0 then
                return state, []
            else
                do! Json.check state.stop.IsNone "Chat choice continued after its finish reason."
                let! finish = Json.optText "finish_reason" choice
                let! delta = Json.optObj "delta" choice

                match delta with
                | None -> return { state with stop = finish }, []
                | Some delta ->
                    let! visible = Json.optText "content" delta
                    let! refusal = Json.optText "refusal" delta

                    let! reasoning =
                        if isDeepSeek model then
                            Json.optText "reasoning_content" delta
                        else
                            Ok None

                    let! fragments = Json.optItems "tool_calls" delta

                    let! calls =
                        fragments
                        |> List.fold
                            (fun acc item -> acc |> Result.bind (fun calls -> toolFragment calls item))
                            (Ok state.calls)

                    let turn =
                        TurnContribution.Text(Option.toList visible, None)
                        |> TurnAccumulator.add state.turn

                    let turn =
                        TurnAccumulator.add turn (TurnContribution.Reasoning(Option.toList reasoning, None))

                    let deltas =
                        [ yield!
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
                              |> Option.toList ]

                    return
                        { state with
                            turn = turn
                            refusal = Option.toList refusal @ state.refusal
                            calls = calls
                            stop = finish },
                        deltas
        }

    /// Applies one stream event.
    let step (model: RequestModel) (state: State) (event: JsonElement) =
        result {
            if
                (Json.field "choices" event).IsSome
                && Json.peekText "object" event = Some "chat.completion"
            then
                let! complete = decode model event
                return { state with complete = Some complete }, []
            else
                let observed = usage event |> Option.defaultValue state.usage
                do! ProviderErrors.check event
                let! choices = Json.optItems "choices" event

                return!
                    choices
                    |> List.fold
                        (fun acc choice ->
                            acc
                            |> Result.bind (fun (current, deltas) ->
                                choiceDelta model current choice
                                |> Result.map (fun (next, more) -> next, deltas @ more)))
                        (Ok({ state with usage = observed }, []))
        }

    let finish (model: RequestModel) (state: State) =
        match state.complete, state.stop with
        | Some complete, _ -> Ok complete
        | None, None -> Error(Fault.malformed "Chat stream ended without a finish reason.")
        | None, Some reason ->
            let joined values = values |> List.rev |> String.concat ""

            let parts =
                [ joined state.turn.parts; joined state.refusal ] |> List.filter ((<>) "")

            let acc =
                state.calls
                |> Map.fold
                    (fun acc index parts ->
                        let contribution =
                            if parts.supported then
                                TurnContribution.Call(
                                    Option.defaultValue "" parts.id,
                                    Option.defaultValue "" parts.name,
                                    joined parts.arguments,
                                    None
                                )
                            else
                                TurnContribution.Rejected
                                    $"Chat tool call %d{index} had an unsupported type or conflicting identity."

                        TurnAccumulator.add acc contribution)
                    TurnAccumulator.empty

            let reasoning =
                if isDeepSeek model then
                    Some(joined state.turn.summaries)
                else
                    None

            Ok(turn model parts reasoning reason state.usage acc)
