namespace Galatea.App.Providers

open System
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Agent
open Galatea.App
open Galatea.App.ProviderJson
open Galatea.App.Providers.JsonWrite
open Galatea.App.ResultWorkflow

/// Anthropic Messages requests and streams.
/// Native data: the turn's accepted content blocks in order, including signed `thinking` and `redacted_thinking`.
module internal MessagesDialect =
    // Request limits count optional properties and unions, including nested schemas.
    let rec private schemaCosts (schema: JsonNode | null) =
        match schema with
        | :? JsonObject as value ->
            let union =
                if value["type"] :? JsonArray || value["anyOf"] :? JsonArray then
                    1
                else
                    0

            let fields =
                match value["properties"] with
                | :? JsonObject as fields ->
                    let required =
                        match value["required"] with
                        | :? JsonArray as names ->
                            names |> Seq.map (fun name -> (nonNull name).GetValue<string>()) |> Set.ofSeq
                        | _ -> Set.empty

                    fields
                    |> Seq.map (fun field ->
                        let optional, unions = schemaCosts field.Value
                        optional + (if required.Contains field.Key then 0 else 1), unions)
                    |> Seq.toList
                | _ -> []

            let choices =
                match value["anyOf"] with
                | :? JsonArray as choices -> choices |> Seq.map schemaCosts |> Seq.toList
                | _ -> []

            (schemaCosts value["items"] :: fields @ choices)
            |> List.fold (fun (o, u) (optional, unions) -> o + optional, u + unions) (0, union)
        | _ -> 0, 0

    type private StrictBudget =
        { tools: int
          unions: int
          optional: int }

    /// Strict mode in declaration order within the request limits; others keep their schema non-strict.
    let private tools (request: ModelRequest) =
        request.tools
        |> List.mapFold
            (fun (budget: StrictBudget) declaration ->
                let schema = JsonNode.Parse declaration.schema
                let eligible = supportsStrict ProviderDialect.Messages schema
                let optional, unions = if eligible then schemaCosts schema else 0, 0

                let strict =
                    eligible
                    && budget.tools < 20
                    && budget.unions + unions <= 16
                    && budget.optional + optional <= 24

                let tool =
                    node
                        [ "name", text declaration.name
                          "description", text declaration.description
                          "input_schema", schema
                          if strict then
                              "strict", boolean true ]
                    :> JsonNode

                tool,
                if strict then
                    { tools = budget.tools + 1
                      unions = budget.unions + unions
                      optional = budget.optional + optional }
                else
                    budget)
            { tools = 0; unions = 0; optional = 0 }
        |> fst

    let private block (value: Block) : JsonNode =
        match value with
        | Block.Text value -> node [ "type", text "text"; "text", text value ]
        | Block.Image(mediaType, data) ->
            node
                [ "type", text "image"
                  "source",
                  node
                      [ "type", text "base64"
                        "media_type", text mediaType
                        "data", text (Convert.ToBase64String data) ] ]

    /// Empty text blocks are rejected by the API and never rendered.
    let private nonEmptyText (value: JsonNode) =
        match value["type"], value["text"] with
        | :? JsonValue as kind, (:? JsonValue as content) when kind.GetValue<string>() = "text" ->
            content.GetValue<string>() <> ""
        | _ -> true

    /// The (role, block) entries one stored message contributes.
    let private entries (model: RequestModel) images (message: Message) : (string * JsonNode) list =
        match message.body with
        | MessageBody.Input _
        | MessageBody.Summary _
        | MessageBody.Notice _ ->
            Blocks.ofInput model images message.session message.body
            |> Option.defaultValue []
            |> List.map (fun value -> "user", block value)
        | MessageBody.Result(callId, reply) ->
            let content =
                Blocks.ofReply model images message.session reply |> List.map block |> array

            [ "user",
              node
                  [ "type", text "tool_result"
                    "tool_use_id", text callId
                    "content", content
                    if Blocks.isError reply then
                        "is_error", boolean true ] ]
        | MessageBody.Assistant turn ->
            match Native.matching model turn.native with
            | Some(NativeData.MessagesContent saved) ->
                saved |> List.map (fun raw -> "assistant", JsonNode.Parse raw |> nonNull)
            | Some(NativeData.ResponsesItems _)
            | Some(NativeData.ChatReasoning _)
            | None ->
                [ yield!
                      turn.parts
                      |> List.map (fun part -> "assistant", block (Block.Text(Presentation.assistantText [ part ])))
                  yield!
                      turn.calls
                      |> List.map (fun call ->
                          "assistant",
                          node
                              [ "type", text "tool_use"
                                "id", text call.id
                                "name", text call.name
                                "input", Calls.objectNode call.arguments ]
                          :> JsonNode) ]

    /// Consecutive blocks with the same role form one message, as the API requires alternating roles.
    let private group (entries: (string * JsonNode) list) =
        entries
        |> List.fold
            (fun groups (role, value) ->
                match groups with
                | (current, blocks) :: rest when current = role -> (current, value :: blocks) :: rest
                | _ -> (role, [ value ]) :: groups)
            []
        |> List.rev
        |> List.map (fun (role, blocks) -> role, List.rev blocks)

    let private cacheable (value: JsonNode) =
        match value["type"] with
        | :? JsonValue as kind when
            (let name = kind.GetValue<string>() in name = "thinking" || name = "redacted_thinking")
            ->
            false
        | _ -> nonEmptyText value

    let render (model: RequestModel) (images: Images) (request: ModelRequest) =
        let grouped =
            request.messages
            |> List.collect (entries model images)
            |> List.filter (snd >> nonEmptyText)
            |> group

        // The request's own fresh nodes: marking the last cacheable block changes nothing shared.
        grouped
        |> List.collect snd
        |> List.tryFindBack cacheable
        |> Option.iter (fun value -> value["cache_control"] <- node [ "type", text "ephemeral" ])

        let declared = tools request

        (node
            [ if not declared.IsEmpty then
                  "tools", array declared
              if not (String.IsNullOrEmpty request.instructions) then
                  "system",
                  array
                      [ node
                            [ "type", text "text"
                              "text", text request.instructions
                              "cache_control", node [ "type", text "ephemeral" ] ] ]
              "model", text model.model
              "max_tokens", number model.configuration.maxOutputTokens
              "messages",
              grouped
              |> List.map (fun (role, blocks) -> node [ "role", text role; "content", array blocks ] :> JsonNode)
              |> array
              "stream", boolean true
              match model.effort with
              | Some effort -> "output_config", node [ "effort", text effort ]
              | None -> () ])
            .ToJsonString()

    /// Messages reports uncached input separately; `Usage.input` counts all input tokens.
    let usage root =
        match Json.present "usage" root with
        | None -> Usage.zero
        | Some value ->
            let read name =
                Json.count name value |> Option.defaultValue 0L

            let cached = read "cache_read_input_tokens"
            let created = read "cache_creation_input_tokens"

            { input = read "input_tokens" + cached + created
              output = read "output_tokens"
              cacheRead = cached
              cacheWrite = created }

    let stopReason =
        function
        | "end_turn"
        | "stop_sequence" -> StopReason.Natural
        | "tool_use" -> StopReason.ToolUse
        | "model_context_window_exceeded" -> StopReason.ContextLimit
        | "max_tokens" -> StopReason.OutputLimit
        | other -> StopReason.Other other

    [<RequireQualifiedAccess>]
    type private Contribution =
        | Text of string * raw: string
        | Call of id: string * name: string * arguments: string * raw: string
        | Thinking of summary: string option * raw: string
        | Rejected of string
        | Ignored

    type private Accumulated =
        { parts: string list
          calls: Calls
          summaries: string list
          native: string list }

    let private contribution (item: JsonElement) =
        result {
            let! kind = Json.text "type" item
            let raw = item.GetRawText()

            match kind with
            | "text" ->
                let! value = Json.text "text" item
                return Contribution.Text(value, raw)
            | "tool_use" ->
                let! id = Json.text "id" item
                let! name = Json.text "name" item
                let! input = Json.required "input" item
                return Contribution.Call(id, name, input.GetRawText(), raw)
            | "thinking" ->
                let! value = Json.text "thinking" item
                return Contribution.Thinking(Some value, raw)
            | "redacted_thinking" -> return Contribution.Thinking(None, raw)
            | "invalid" -> return Contribution.Rejected "an incomplete content block was discarded."
            | _ -> return Contribution.Ignored
        }
        |> Result.defaultWith (fun failure ->
            Contribution.Rejected $"a malformed content block was discarded (%s{failure.message})")

    let private accumulate (acc: Accumulated) =
        function
        | Contribution.Text(value, raw) ->
            { acc with
                parts = value :: acc.parts
                native = raw :: acc.native }
        | Contribution.Call(id, name, arguments, raw) ->
            match Calls.add id name arguments acc.calls with
            | calls, true ->
                { acc with
                    calls = calls
                    native = raw :: acc.native }
            | calls, false -> { acc with calls = calls }
        | Contribution.Thinking(summary, raw) ->
            { acc with
                summaries = Option.toList summary @ acc.summaries
                native = raw :: acc.native }
        | Contribution.Rejected reason ->
            { acc with
                calls = Calls.reject reason acc.calls }
        | Contribution.Ignored -> acc

    let decode (model: RequestModel) (root: JsonElement) =
        result {
            do! Failures.check root
            let! content = Json.items "content" root
            let! reason = Json.text "stop_reason" root

            let acc =
                content
                |> List.map contribution
                |> List.fold
                    accumulate
                    { parts = []
                      calls = Calls.empty
                      summaries = []
                      native = [] }

            return
                { model = model.model
                  parts = (List.rev acc.parts |> List.map Part.Text) @ Calls.notes acc.calls
                  calls = Calls.toList acc.calls
                  reasoning = Presentation.visibleReasoning (List.rev acc.summaries)
                  native =
                    match acc.native with
                    | [] -> None
                    | values -> Some(Native.encode model (NativeData.MessagesContent(List.rev values)))
                  usage = usage root
                  stop = stopReason reason }
        }

    /// One streamed content block. Fragment lists are newest first.
    type OpenBlock =
        { start: JsonElement
          fragments: Map<string, string list>
          arguments: string list
          closed: bool }

    /// Stream state. `fields` and `usageFields` hold `message_delta` values over the `message_start` message.
    type State =
        { message: JsonElement option
          blocks: Map<int, OpenBlock>
          fields: Map<string, JsonElement>
          usageFields: Map<string, JsonElement>
          complete: AssistantTurn option
          stopped: bool }

    let initial =
        { message = None
          blocks = Map.empty
          fields = Map.empty
          usageFields = Map.empty
          complete = None
          stopped = false }

    let isTerminal state = state.stopped || state.complete.IsSome

    let private openBlock verb event (state: State) =
        result {
            let! index = Json.int32 "index" event

            match state.blocks.TryFind index with
            | Some block when not block.closed -> return index, block
            | _ -> return! Error(Fault.malformed (verb + " does not name an open content block."))
        }

    let private properties (value: JsonElement) =
        value.EnumerateObject()
        |> Seq.map (fun property -> property.Name, property.Value.Clone())
        |> Map.ofSeq

    let private delta (state: State) event =
        result {
            let! index, block = openBlock "Delta" event state
            let! value = Json.obj "delta" event
            let! kind = Json.text "type" value

            let append name fragment =
                { block with
                    fragments =
                        block.fragments
                        |> Map.add name (fragment :: (block.fragments.TryFind name |> Option.defaultValue [])) }

            let! next, deltas =
                match kind with
                | "text_delta" ->
                    Json.text "text" value
                    |> Result.map (fun text -> append "text" text, [ { reasoning = false; text = text } ])
                | "thinking_delta" ->
                    Json.text "thinking" value
                    |> Result.map (fun text -> append "thinking" text, [ { reasoning = true; text = text } ])
                | "signature_delta" ->
                    Json.text "signature" value
                    |> Result.map (fun text -> append "signature" text, [])
                | "input_json_delta" ->
                    Json.text "partial_json" value
                    |> Result.map (fun text ->
                        { block with
                            arguments = text :: block.arguments },
                        [])
                | _ -> Ok(block, [])

            return
                { state with
                    blocks = state.blocks.Add(index, next) },
                deltas
        }

    let private merge current (value: JsonElement option) =
        value
        |> Option.map (fun found -> Map.fold (fun acc key item -> Map.add key item acc) current (properties found))
        |> Option.defaultValue current

    /// Applies one stream event.
    let step (model: RequestModel) (state: State) (event: JsonElement) =
        result {
            do! Failures.check event
            let! kind = Json.text "type" event

            match kind with
            | "message" ->
                let! turn = decode model event
                return { state with complete = Some turn }, []
            | "message_start" ->
                do! Json.check state.message.IsNone "Duplicate message_start."
                let! message = Json.obj "message" event

                return
                    { state with
                        message = Some(message.Clone()) },
                    []
            | "content_block_start" ->
                do! Json.check state.message.IsSome "Messages stream has not started."
                let! index = Json.int32 "index" event
                do! Json.check (index >= 0 && not (state.blocks.ContainsKey index)) "Invalid content block index."
                let! start = Json.obj "content_block" event
                let! _ = Json.text "type" start

                return
                    { state with
                        blocks =
                            state.blocks.Add(
                                index,
                                { start = start.Clone()
                                  fragments = Map.empty
                                  arguments = []
                                  closed = false }
                            ) },
                    []
            | "content_block_delta" -> return! delta state event
            | "content_block_stop" ->
                let! index, block = openBlock "Stop" event state

                return
                    { state with
                        blocks = state.blocks.Add(index, { block with closed = true }) },
                    []
            | "message_delta" ->
                do! Json.check state.message.IsSome "Messages stream has not started."
                let! changes = Json.obj "delta" event
                let! usageChanges = Json.optObj "usage" event

                return
                    { state with
                        fields = merge state.fields (Some changes)
                        usageFields = merge state.usageFields usageChanges },
                    []
            | "message_stop" -> return { state with stopped = true }, []
            | "error" -> return! Error(Fault.malformed "Messages provider returned an error event.")
            | _ -> return state, []
        }

    /// The block as completed content. Unfinished blocks and a truncated trailing tool call become `invalid`.
    let private completedBlock atLimit isLast (block: OpenBlock) : JsonNode =
        let value = objectNode block.start
        let kind = Json.peekText "type" block.start |> Option.defaultValue ""

        for KeyValue(name, fragments) in block.fragments do
            let prior = Json.peekText name block.start |> Option.defaultValue ""
            value[name] <- text (prior + (fragments |> List.rev |> String.concat ""))

        let arguments = block.arguments |> List.rev |> String.concat ""
        let invalid = node [ "type", text "invalid" ] :> JsonNode

        if not block.closed && kind <> "text" then
            invalid
        elif arguments = "" then
            if kind = "tool_use" && isLast && atLimit then
                invalid
            else
                value
        else
            match Json.parse arguments with
            | Ok parsed ->
                value["input"] <- JsonSerializer.SerializeToNode parsed
                value
            | Error _ -> invalid

    let finish (model: RequestModel) (state: State) =
        match state.complete, state.message with
        | Some turn, _ -> Ok turn
        | None, _ when not state.stopped -> Error(Fault.malformed "Messages stream ended before message_stop.")
        | None, None -> Error(Fault.malformed "Messages stream has not started.")
        | None, Some message ->
            let root = objectNode message

            for KeyValue(name, value) in state.fields do
                root[name] <- JsonSerializer.SerializeToNode value

            let usageNode =
                match root["usage"] with
                | :? JsonObject as existing -> existing
                | _ -> JsonObject()

            for KeyValue(name, value) in state.usageFields do
                usageNode[name] <- JsonSerializer.SerializeToNode value

            root["usage"] <- usageNode

            let atLimit =
                match state.fields.TryFind "stop_reason" with
                | Some value when value.ValueKind = JsonValueKind.String ->
                    let reason = value.GetString()
                    reason = "max_tokens" || reason = "model_context_window_exceeded"
                | _ -> false

            let blocks = state.blocks |> Map.toList |> List.map snd
            let lastIndex = blocks.Length - 1

            root["content"] <-
                blocks
                |> List.mapi (fun index block -> completedBlock atLimit (index = lastIndex) block)
                |> array

            decode model (Json.element root)
