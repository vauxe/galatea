module internal Galatea.Engine.Anthropic

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open Galatea.Core
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Engine.ProviderCommon

let private isObject node =
    match tryGetProperty "type" node with
    | Some t when t.ValueKind = JsonValueKind.String -> asString t = "object"
    | Some t when t.ValueKind = JsonValueKind.Array ->
        let mutable found = false

        for value in t.EnumerateArray() do
            if value.ValueKind = JsonValueKind.String && value.ValueEquals "object" then
                found <- true

        found
    | _ ->
        [ "properties"; "required"; "additionalProperties" ]
        |> List.exists (fun name -> (tryGetProperty name node).IsSome)

// Closing every object would forbid keys defined by a map or a different branch.
let rec private canProject (node: JsonElement) =
    if node.ValueKind <> JsonValueKind.Object then
        true
    else
        let supported (field: JsonProperty) =
            let value = field.Value

            match field.Name with
            | "additionalProperties" -> value.ValueKind <> JsonValueKind.Object
            | "required" ->
                match tryGetProperty "properties" node with
                | Some props when props.ValueKind = JsonValueKind.Object ->
                    value.EnumerateArray()
                    |> Seq.forall (fun key -> fst (props.TryGetProperty(asString key)))
                | _ -> false
            | "properties"
            | "$defs"
            | "definitions" -> value.EnumerateObject() |> Seq.forall (fun child -> canProject child.Value)
            | "anyOf"
            | "oneOf"
            | "allOf" when isObject node -> false
            | "items" when value.ValueKind <> JsonValueKind.Array -> canProject value
            | "items"
            | "prefixItems"
            | "anyOf"
            | "oneOf"
            | "allOf" -> value.EnumerateArray() |> Seq.forall canProject
            | _ -> true

        node.EnumerateObject() |> Seq.forall supported

// The original schema remains authoritative for local validation.
let rec private writeSchema (w: Utf8JsonWriter) (node: JsonElement) =
    if node.ValueKind <> JsonValueKind.Object then
        node.WriteTo w
    else
        w.WriteStartObject()

        for field in node.EnumerateObject() do
            match field.Name with
            | "minimum"
            | "maximum"
            | "exclusiveMinimum"
            | "exclusiveMaximum"
            | "multipleOf"
            | "minLength"
            | "maxLength"
            | "maxItems"
            | "uniqueItems"
            | "minProperties"
            | "maxProperties"
            | "not"
            | "additionalProperties" -> ()
            | "minItems" ->
                if field.Value.ValueKind = JsonValueKind.Number then
                    match field.Value.TryGetInt64() with
                    | true, (0L | 1L) -> field.WriteTo w
                    | _ -> ()
            | "properties"
            | "$defs"
            | "definitions" ->
                fields w field.Name (fun w ->
                    for entry in field.Value.EnumerateObject() do
                        w.WritePropertyName entry.Name
                        writeSchema w entry.Value)
            | "items" when field.Value.ValueKind <> JsonValueKind.Array ->
                w.WritePropertyName field.Name
                writeSchema w field.Value
            | "oneOf" when (tryGetProperty "anyOf" node).IsSome -> ()
            | "items"
            | "prefixItems"
            | "anyOf"
            | "oneOf"
            | "allOf" ->
                w.WriteStartArray(if field.Name = "oneOf" then "anyOf" else field.Name)

                for child in field.Value.EnumerateArray() do
                    writeSchema w child

                w.WriteEndArray()
            | _ -> field.WriteTo w

        if isObject node then
            flag w "additionalProperties" false

        w.WriteEndObject()

type private ServerBlock =
    | ServerUse of string
    | SearchResult of string
    | OtherBlock

let private serverBlock =
    function
    | TurnBlock.Content(ContentBlock.Opaque(_, data)) ->
        parseObject (ReadOnlyMemory(Encoding.UTF8.GetBytes data)) (fun root ->
            match tryGetString "type" root with
            | Some "server_tool_use" -> ServerUse(getString "id" root)
            | Some "web_search_tool_result" -> SearchResult(getString "tool_use_id" root)
            | _ -> OtherBlock)
        |> Result.defaultValue OtherBlock
    | TurnBlock.Content(ContentBlock.Text _)
    | TurnBlock.Call _ -> OtherBlock

let private pendingIds blocks =
    let ids = HashSet<string>(StringComparer.Ordinal)

    for block in blocks do
        match serverBlock block with
        | ServerUse id -> ids.Add id |> ignore
        | SearchResult id -> ids.Remove id |> ignore
        | OtherBlock -> ()

    ids

let private inScope target =
    function
    | TurnBlock.Content(ContentBlock.Opaque(scope, _)) -> scope = target
    | TurnBlock.Content(ContentBlock.Text _)
    | TurnBlock.Call _ -> true

let hasPendingServerTool target entries =
    target
    |> Option.exists (fun scope ->
        match History.activePath entries |> List.rev |> List.skipWhile _.event.IsToolResult with
        | {
              event = Event.ModelTurn(TurnContent.ToolCalls blocks, _)
          } :: _ -> (pendingIds (List.filter (inScope scope) blocks)).Count > 0
        | _ -> false)

// Summary prompts may close a waiting server call, and a compacted window may
// start after the corresponding call. Keep only pairs that can be replayed.
let private replayContext req =
    let seen = HashSet<string>(StringComparer.Ordinal)

    let rec clean acc =
        function
        | [] -> List.rev acc
        | Message.Model blocks :: tail ->
            let scoped = List.filter (inScope req.model.scope) blocks

            let pending =
                match tail with
                | Message.Prompt _ :: _
                | Message.ToolResults _ :: Message.Prompt _ :: _ -> Some(pendingIds scoped)
                | _ -> None

            let keep block =
                match serverBlock block with
                | ServerUse id when pending |> Option.exists (fun ids -> ids.Contains id) -> false
                | ServerUse id ->
                    seen.Add id |> ignore
                    true
                | SearchResult id -> seen.Remove id
                | OtherBlock -> true

            clean (Message.Model(List.filter keep scoped) :: acc) tail
        | (Message.ToolResults _ | Message.Prompt _) as item :: tail -> clean (item :: acc) tail

    { req with
        context =
            { req.context with
                messages = clean [] req.context.messages
            }
    }

let private body req =
    writeBytes (fun w ->
        str w "model" req.model.scope.model
        str w "system" req.context.systemPrefix
        flag w "stream" true
        let config = req.model.config
        number w "max_tokens" (defaultArg config.maxOutputTokens 16384L)

        if not req.disableCache then
            fields w "cache_control" (fun w -> str w "type" "ephemeral")

        let effort =
            match config.reasoningEffort with
            | None
            | Some ReasoningEffort.Off -> None
            | Some _ when req.toolChoiceNone -> Some "low"
            | Some e ->
                fields w "thinking" (fun w -> str w "type" "adaptive")
                Some(Config.effortName e)

        let formatSchema =
            req.jsonSchema
            |> Option.map (fun value -> JsonElement.Parse value)
            |> Option.filter canProject

        if effort.IsSome || formatSchema.IsSome then
            fields w "output_config" (fun w ->
                optStr w "effort" effort

                formatSchema
                |> Option.iter (fun value ->
                    fields w "format" (fun w ->
                        str w "type" "json_schema"
                        w.WritePropertyName "schema"
                        writeSchema w value)))

        let prompt text images =
            if text <> "" then
                item w (fun w ->
                    str w "type" "text"
                    str w "text" text)

            for image in images do
                item w (fun w ->
                    str w "type" "image"

                    fields w "source" (fun w ->
                        str w "type" "base64"
                        str w "media_type" image.mimeType
                        str w "data" (req.image image)))

        let model blocks =
            for block in blocks do
                match block with
                | TurnBlock.Content(ContentBlock.Text s) -> prompt s []
                | TurnBlock.Content(ContentBlock.Opaque(scope, data)) ->
                    if matches req scope then
                        w.WriteRawValue data
                | TurnBlock.Call call ->
                    item w (fun w ->
                        str w "type" "tool_use"
                        str w "id" call.id
                        str w "name" call.name
                        raw w "input" call.args)

        let result (r: ToolResult) =
            item w (fun w ->
                str w "type" "tool_result"
                str w "tool_use_id" r.callId
                flag w "is_error" r.output.isError

                if r.output.images.IsEmpty then
                    str w "content" r.output.content
                else
                    w.WriteStartArray "content"
                    prompt r.output.content r.output.images
                    w.WriteEndArray())

        w.WriteStartArray "messages"
        grouped w "content" "assistant" (replayContext req) model result prompt
        w.WriteEndArray()

        if not req.tools.IsEmpty || req.webSearch then
            w.WriteStartArray "tools"

            for tool in req.tools do
                item w (fun w -> schema w "input_schema" tool)

            if req.webSearch then
                item w (fun w ->
                    str w "type" "web_search_20250305"
                    str w "name" "web_search")

            w.WriteEndArray()

            if req.toolChoiceNone then
                fields w "tool_choice" (fun w -> str w "type" "none"))

[<NoEquality; NoComparison>]
type private Block =
    | Text of StringBuilder * citations: ResizeArray<JsonElement>
    | Thinking of text: StringBuilder * signature: StringBuilder
    | Tool of call: ToolCall * args: StringBuilder * server: bool
    | Native of string
    | Ignored

let private decoder req =
    let blocks = ResizeArray<TurnBlock>()
    let replay = ResizeArray<TurnBlock>()
    let mutable active: (int64 * JsonElement * Block) option = None
    let mutable reason = None
    let mutable spend: Usage option = None
    let mutable input, cached, created, output = 0L, 0L, 0L, 0L

    let updateUsage root =
        tryGetProperty "usage" root
        |> Option.iter (fun u ->
            let update key prior =
                tryGetInt64 key u |> Option.defaultValue prior

            input <- update "input_tokens" input
            cached <- update "cache_read_input_tokens" cached
            created <- update "cache_creation_input_tokens" created
            output <- update "output_tokens" output

            spend <-
                Some
                    {
                        input = input + cached + created
                        cachedInput = cached
                        cacheWrite = created
                        output = output
                    })

    let opaque payload =
        TurnBlock.Content(ContentBlock.Opaque(req.model.scope, payload))

    let native payload =
        let block = opaque payload
        blocks.Add block
        replay.Add block

    let addText (builder: StringBuilder) s =
        if s <> "" then
            builder.Append(s: string) |> ignore
            req.emitDelta s

    let start b =
        req.markStarted ()

        let initial key =
            tryGetString key b |> Option.defaultValue ""

        match getString "type" b with
        | "text" ->
            let text = StringBuilder()
            addText text (initial "text")
            Text(text, ResizeArray(listOrEmpty "citations" _.Clone() b))
        | "thinking" -> Thinking(StringBuilder(initial "thinking"), StringBuilder(initial "signature"))
        | "tool_use"
        | "server_tool_use" as kind ->
            let input =
                tryGetProperty "input" b |> Option.map _.GetRawText() |> Option.defaultValue ""

            Tool(
                {
                    id = getString "id" b
                    name = getString "name" b
                    args = input
                },
                StringBuilder(),
                (kind = "server_tool_use")
            )
        | "redacted_thinking"
        | "web_search_tool_result" -> Native(b.GetRawText())
        | _ -> Ignored

    let current root =
        match active with
        | Some(i, original, b) when count "index" root = i -> original, b
        | _ -> invalid "Unexpected Anthropic block index."

    // Keep native fields such as citations and tool caller metadata intact for pause_turn.
    let stop ((original: JsonElement), block) =
        let rebuild replaced write =
            writeBytes (fun w ->
                for field in original.EnumerateObject() do
                    if not (List.contains field.Name replaced) then
                        field.WriteTo w

                write w)
            |> Encoding.UTF8.GetString

        match block with
        | Text(text, citations) when text.Length = 0 && citations.Count = 0 -> ()
        | Text(text, citations) ->
            let value = text.ToString()
            let block = TurnBlock.Content(ContentBlock.Text value)
            blocks.Add block

            if citations.Count = 0 && original.GetPropertyCount() <= 2 then
                replay.Add block
            else
                rebuild [ "text"; "citations" ] (fun w ->
                    str w "text" value

                    if citations.Count > 0 then
                        w.WriteStartArray "citations"

                        for citation in citations do
                            citation.WriteTo w

                        w.WriteEndArray())
                |> opaque
                |> replay.Add
        | Thinking(text, signature) ->
            if signature.Length > 0 then
                rebuild [ "thinking"; "signature" ] (fun w ->
                    str w "thinking" (text.ToString())
                    str w "signature" (signature.ToString()))
                |> native
        | Tool(call, args, server) ->
            let input = if args.Length = 0 then call.args else args.ToString()

            if server then
                rebuild [ "input" ] (fun w -> raw w "input" input) |> native
            else
                blocks.Add(TurnBlock.Call { call with args = input })
        | Native data -> native data
        | Ignored -> ()

    let receive kind root =
        match kind with
        | "message_start" -> updateUsage (property "message" root)
        | "content_block_start" ->
            if active.IsSome then
                invalid "Unfinished content block."

            let original = (property "content_block" root).Clone()
            active <- Some(count "index" root, original, start original)
        | "content_block_delta" ->
            let delta = property "delta" root

            match snd (current root), getString "type" delta with
            | Text(_, citations), "citations_delta" -> citations.Add((property "citation" delta).Clone())
            | Text(b, _), "text_delta" -> addText b (getString "text" delta)
            | Tool(_, b, _), "input_json_delta" -> b.Append(getString "partial_json" delta) |> ignore
            | Thinking(b, _), "thinking_delta" -> b.Append(getString "thinking" delta) |> ignore
            | Thinking(_, b), "signature_delta" -> b.Append(getString "signature" delta) |> ignore
            | _ -> ()
        | "content_block_stop" ->
            stop (current root)
            active <- None
        | "message_delta" ->
            tryGetProperty "delta" root
            |> Option.bind (tryGetString "stop_reason")
            |> Option.iter (fun r -> reason <- Some r)

            updateUsage root
        | _ -> ()

        kind = "message_stop"

    let finish () =
        if active.IsSome then
            invalid "Unfinished content block."

        let parts = List.ofSeq blocks

        let turn =
            match required "stop_reason" reason with
            | "tool_use" -> Finished(TurnContent.ToolCalls parts)
            | "refusal" -> Finished(TurnContent.Refused "Anthropic refused the request.")
            | "max_tokens" -> Finished(TurnContent.Truncated(content parts))
            | "model_context_window_exceeded" -> ContextLimit "Anthropic model context window exceeded."
            | "pause_turn"
            | "end_turn"
            | "stop_sequence" ->
                let text = content parts

                if text.Length <> parts.Length then
                    invalid "Incomplete tool calls."

                if reason = Some "pause_turn" then
                    let current = List.ofSeq replay

                    let messages =
                        match List.rev req.context.messages with
                        | Message.Model previous :: tail -> List.rev (Message.Model(previous @ current) :: tail)
                        | _ -> req.context.messages @ [ Message.Model current ]

                    let context = { req.context with messages = messages }

                    Continue(parts, fun next -> { next with context = context })
                else
                    Finished(TurnContent.FinalText text)
            | _ -> invalid "Unexpected Anthropic stop reason."

        measured turn spend

    { receive = receive; finish = finish }

let prepare req =
    "/v1/messages", [ "x-api-key", req.model.key.Value; "anthropic-version", "2026-10-21" ], body req, decoder req
