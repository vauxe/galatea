module internal Galatea.Engine.Gemini

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open Galatea.Core
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Engine.ProviderCommon

let private thinkingLevel =
    function
    | ReasoningEffort.Off -> "minimal"
    | ReasoningEffort.Low -> "low"
    | ReasoningEffort.Medium -> "medium"
    | ReasoningEffort.High -> "high"
    | ReasoningEffort.XHigh
    | ReasoningEffort.Max -> "xhigh"

let private body req =
    let names = Dictionary<string, string>(StringComparer.Ordinal)

    writeBytes (fun w ->
        str w "model" req.model.scope.model
        str w "system_instruction" req.context.systemPrefix
        flag w "store" false
        flag w "stream" true
        optStr w "continuation_token" req.continuationToken

        if req.disableCache then
            fields w "cache_control" (fun w -> str w "mode" "off")

        let parts (field: string) text (images: MediaRef list) =
            w.WriteStartArray field

            if text <> "" || images.IsEmpty then
                item w (fun w ->
                    str w "type" "text"
                    str w "text" (if text = "" then " " else text))

            for image in images do
                item w (fun w ->
                    str w "type" "image"
                    str w "mime_type" image.mimeType
                    str w "data" (req.image image))

            w.WriteEndArray()

        let replay (value: string) tail =
            use doc = JsonDocument.Parse value
            let step = doc.RootElement

            match getString "type" step, tail with
            | "function_call", TurnBlock.Call c :: rest when
                getString "id" step = c.id
                && getString "name" step = c.name
                && (property "arguments" step).GetRawText() = c.args.Trim()
                ->
                names[c.id] <- c.name
                w.WriteRawValue value
                rest
            | "function_call", _ -> tail
            | _ ->
                w.WriteRawValue value
                tail

        let rec model =
            function
            | [] -> ()
            | TurnBlock.Content(ContentBlock.Opaque(scope, value)) :: tail ->
                model (if matches req scope then replay value tail else tail)
            | TurnBlock.Content(ContentBlock.Text text) :: tail ->
                if text <> "" then
                    item w (fun w ->
                        str w "type" "model_output"
                        parts "content" text [])

                model tail
            | TurnBlock.Call c :: tail ->
                names[c.id] <- c.name

                item w (fun w ->
                    str w "type" "function_call"
                    str w "id" c.id
                    str w "name" c.name
                    raw w "arguments" c.args)

                model tail

        w.WriteStartArray "input"

        for message in messages req.context do
            match message with
            | Message.Prompt(_, text, images) ->
                item w (fun w ->
                    str w "type" "user_input"
                    parts "content" text images)
            | Message.Model blocks -> model blocks
            | Message.ToolResults results ->
                for r in results do
                    match names.TryGetValue r.callId with
                    | false, _ -> invalid "No preceding function call."
                    | true, name ->
                        item w (fun w ->
                            str w "type" "function_result"
                            str w "call_id" r.callId
                            str w "name" name
                            flag w "is_error" r.output.isError
                            parts "result" r.output.content r.output.images)

        w.WriteEndArray()

        let declared = not req.tools.IsEmpty || req.webSearch

        if declared then
            w.WriteStartArray "tools"

            for tool in req.tools do
                item w (fun w ->
                    str w "type" "function"
                    schema w "parameters" tool)

            if req.webSearch then
                item w (fun w -> str w "type" "google_search")

            w.WriteEndArray()

        req.jsonSchema
        |> Option.iter (fun s ->
            fields w "response_format" (fun w ->
                str w "type" "text"
                str w "mime_type" "application/json"
                raw w "schema" s))

        let config = req.model.config

        if
            config.maxOutputTokens.IsSome
            || config.reasoningEffort.IsSome
            || (req.toolChoiceNone && declared)
        then
            fields w "generation_config" (fun w ->
                Option.iter (number w "max_output_tokens") config.maxOutputTokens
                optStr w "thinking_level" (Option.map thinkingLevel config.reasoningEffort)

                if req.toolChoiceNone && declared then
                    str w "tool_choice" "none"))

[<NoEquality; NoComparison>]
type private Step =
    | Output of StringBuilder
    | Function of ToolCall * StringBuilder * original: JsonElement option
    | Thought of signature: StringBuilder * summary: ResizeArray<JsonElement>
    | Search of Dictionary<string, JsonElement>
    | Ignored

let private decoder req =
    let active = Dictionary<int64, Step>()
    let blocks = SortedDictionary<int64, TurnBlock list>()
    let mutable initialInput = None
    let mutable hostedToolUse = false
    let mutable terminal = false
    let mutable status, continuation, spend = None, None, None

    let text (builder: StringBuilder) value =
        builder.Append(value: string) |> ignore
        req.emitDelta value

    let merge (fields: Dictionary<string, JsonElement>) (value: JsonElement) =
        for field in value.EnumerateObject() do
            fields[field.Name] <- field.Value.Clone()

    let start step =
        req.markStarted ()

        match getString "type" step with
        | "model_output" ->
            let b = StringBuilder()

            for part in listOrEmpty "content" id step do
                if getString "type" part = "text" then
                    text b (getString "text" part)

            Output b
        | "function_call" ->
            let call =
                {
                    id = getString "id" step
                    name = getString "name" step
                    args =
                        tryGetProperty "arguments" step
                        |> Option.map _.GetRawText()
                        |> Option.defaultValue ""
                }

            let mutable extra = false

            for field in step.EnumerateObject() do
                match field.Name with
                | "type"
                | "id"
                | "name"
                | "arguments" -> ()
                | _ -> extra <- true

            Function(call, StringBuilder(), if extra then Some(step.Clone()) else None)
        | "thought" ->
            let summary = listOrEmpty "summary" _.Clone() step
            Thought(StringBuilder(defaultArg (tryGetString "signature" step) ""), ResizeArray summary)
        | ("google_search_call" | "google_search_result") as kind ->
            hostedToolUse <- hostedToolUse || kind = "google_search_call"
            let fields = Dictionary<string, JsonElement>(StringComparer.Ordinal)
            merge fields step
            Search fields
        | _ -> Ignored

    let update step delta =
        match step, getString "type" delta with
        | Output b, "text" -> text b (getString "text" delta)
        | Function(_, b, _), "arguments_delta" -> b.Append(getString "arguments" delta) |> ignore
        | Thought(b, _), "thought_signature" -> b.Append(getString "signature" delta) |> ignore
        | Thought(_, summary), "thought_summary" -> summary.Add((property "content" delta).Clone())
        | Search fields, kind when asString fields["type"] = kind -> merge fields delta
        | _ -> ()

    let stop step =
        let native write =
            let value = writeBytes write |> Encoding.UTF8.GetString
            TurnBlock.Content(ContentBlock.Opaque(req.model.scope, value))

        match step with
        | Output b -> [ TurnBlock.Content(ContentBlock.Text(b.ToString())) ]
        | Function(call, b, original) ->
            let call =
                if b.Length = 0 then
                    call
                else
                    { call with args = b.ToString() }

            [
                match original with
                | Some step ->
                    native (fun w ->
                        for field in step.EnumerateObject() do
                            if field.Name <> "arguments" then
                                field.WriteTo w

                        raw w "arguments" call.args)
                | None -> ()
                TurnBlock.Call call
            ]
        | Thought(signature, summary) ->
            native (fun w ->
                str w "type" "thought"

                if signature.Length > 0 then
                    str w "signature" (signature.ToString())

                if summary.Count > 0 then
                    w.WriteStartArray "summary"

                    for part in summary do
                        part.WriteTo w

                    w.WriteEndArray())
            |> List.singleton
        | Search fields ->
            native (fun w ->
                for KeyValue(name, value) in fields do
                    w.WritePropertyName name
                    value.WriteTo w)
            |> List.singleton
        | Ignored -> []

    let receive kind root =
        let index () = getInt64 "index" root

        let current i =
            match active.TryGetValue i with
            | true, step -> step
            | false, _ -> invalid "Unexpected Gemini step index."

        match kind with
        | "interaction.created" -> status <- property "interaction" root |> tryGetString "status"
        | "interaction.status_update" -> status <- tryGetString "status" root
        | "step.start" ->
            let i = index ()

            if
                i < 0L
                || blocks.ContainsKey i
                || not (active.TryAdd(i, start (property "step" root)))
            then
                invalid "Invalid Gemini step index."
        | "step.delta" -> update (current (index ())) (property "delta" root)
        | "step.stop" ->
            let i = index ()
            blocks.Add(i, stop (current i))
            active.Remove i |> ignore
        | "interaction.completed" ->
            terminal <- true
            let result = property "interaction" root
            status <- tryGetString "status" result |> Option.orElse status
            continuation <- tryGetString "continuation_token" result

            spend <-
                tryGetProperty "usage" result
                |> Option.map (fun u ->
                    initialInput <- tryGetInt64 "initial_input_tokens" u
                    hostedToolUse <- hostedToolUse || count "total_tool_use_tokens" u > 0L

                    {
                        input = count "total_input_tokens" u
                        cachedInput = count "total_cached_tokens" u
                        cacheWrite = 0L
                        output = count "total_output_tokens" u + count "total_thought_tokens" u
                    })
        | _ -> ()

        terminal

    let finish () =
        if not terminal || active.Count <> 0 then
            invalid "Unfinished Gemini stream."

        let parts =
            [
                for group in blocks.Values do
                    yield! group
            ]

        let output = content parts

        let step =
            match required "status" status with
            | "completed" when output.Length = parts.Length -> Finished(TurnContent.FinalText output)
            | "requires_action" -> Finished(TurnContent.ToolCalls parts)
            | "incomplete" -> Finished(TurnContent.Truncated output)
            | "requires_continuation" when output.Length = parts.Length ->
                let token = required "continuation_token" continuation

                if String.IsNullOrWhiteSpace token then
                    invalid "Empty continuation token."

                Continue(
                    parts,
                    fun next ->
                        { next with
                            continuationToken = Some token
                        }
                )
            | "failed" -> Failed "Gemini interaction failed."
            | "cancelled" -> Failed "Gemini interaction cancelled."
            | _ -> invalid "Unexpected Gemini status or incomplete tool calls."

        step, spend, GeminiInput(initialInput, hostedToolUse)

    { receive = receive; finish = finish }

let prepare req =
    "/v1beta/interactions", [ "x-goog-api-key", req.model.key.Value ], body req, decoder req
