module internal Galatea.Engine.Anthropic

open System.Text
open Galatea.Core
open Galatea.Engine.JsonPrimitives
open Galatea.Engine.ProviderCommon

let private body req =
    writeBytes (fun w ->
        str w "model" req.model.scope.model
        str w "system" req.context.systemPrefix
        flag w "stream" true
        number w "max_tokens" 8192L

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
        grouped w "content" "assistant" req model result prompt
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
    | Text of StringBuilder
    | Thinking of text: StringBuilder * signature: StringBuilder
    | Tool of call: ToolCall * args: StringBuilder * server: bool
    | Native of string

let private decoder req =
    let blocks = ResizeArray<TurnBlock>()
    let mutable active: (int64 * Block) option = None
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
                        output = output
                    })

    let native payload =
        blocks.Add(TurnBlock.Content(ContentBlock.Opaque(req.model.scope, payload)))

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
            Text text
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
        | _ -> invalid "Unsupported Anthropic block."

    let current root =
        match active with
        | Some(i, b) when count "index" root = i -> b
        | _ -> invalid "Unexpected Anthropic block index."

    let stop block =
        match block with
        | Text text -> blocks.Add(TurnBlock.Content(ContentBlock.Text(text.ToString())))
        | Thinking(text, signature) ->
            if signature.Length > 0 then
                writeBytes (fun w ->
                    str w "type" "thinking"
                    str w "thinking" (text.ToString())
                    str w "signature" (signature.ToString()))
                |> Encoding.UTF8.GetString
                |> native
        | Tool(call, args, server) ->
            let input = if args.Length = 0 then call.args else args.ToString()

            if server then
                writeBytes (fun w ->
                    str w "type" "server_tool_use"
                    str w "id" call.id
                    str w "name" call.name
                    raw w "input" input)
                |> Encoding.UTF8.GetString
                |> native
            else
                blocks.Add(TurnBlock.Call { call with args = input })
        | Native data -> native data

    let receive kind root =
        match kind with
        | "message_start" -> updateUsage (property "message" root)
        | "content_block_start" ->
            if active.IsSome then
                invalid "Unfinished content block."

            active <- Some(count "index" root, start (property "content_block" root))
        | "content_block_delta" ->
            let delta = property "delta" root

            match current root, getString "type" delta with
            | Text b, "text_delta" -> addText b (getString "text" delta)
            | Tool(_, b, _), "input_json_delta" -> b.Append(getString "partial_json" delta) |> ignore
            | Thinking(b, _), "thinking_delta" -> b.Append(getString "thinking" delta) |> ignore
            | Thinking(_, b), "signature_delta" -> b.Append(getString "signature" delta) |> ignore
            | Text _, "citations_delta" -> ()
            | _ -> invalid "Unexpected Anthropic delta."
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
            | "tool_use" -> TurnContent.ToolCalls parts
            | "refusal" -> TurnContent.Refused "Anthropic refused the request."
            | "end_turn"
            | "stop_sequence"
            | "max_tokens" ->
                let text = content parts

                if text.Length <> parts.Length then
                    invalid "Incomplete tool calls."

                if reason = Some "max_tokens" then
                    TurnContent.Truncated text
                else
                    TurnContent.FinalText text
            | _ -> invalid "Unexpected Anthropic stop reason."

        turn, spend

    { receive = receive; finish = finish }

let prepare req =
    "/v1/messages", [ "x-api-key", req.model.key.Value; "anthropic-version", "2023-06-01" ], body req, decoder req
