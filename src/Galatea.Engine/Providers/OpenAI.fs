module internal Galatea.Engine.OpenAI

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open Galatea.Core
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Engine.ProviderCommon

let private parts req compat (w: Utf8JsonWriter) (field: string) text images =
    if compat && List.isEmpty images then
        str w "content" text
    else
        w.WriteStartArray field

        if text <> "" || List.isEmpty images then
            item w (fun w ->
                str w "type" (if compat then "text" else "input_text")
                str w "text" text)

        for media in images do
            let url = $"data:{media.mimeType};base64,{req.image media}"

            item w (fun w ->
                if compat then
                    str w "type" "image_url"
                    fields w "image_url" (fun w -> str w "url" url)
                else
                    str w "type" "input_image"
                    str w "image_url" url)

        w.WriteEndArray()

let private prompt req compat w text images =
    str w "role" "user"
    parts req compat w "content" text images

let private responseModel req (w: Utf8JsonWriter) blocks =
    // Each native message/call is followed by its neutral representation for other scopes.
    let replay (payload: string) tail =
        use doc = JsonDocument.Parse payload
        let root = doc.RootElement

        match getString "type" root, tail with
        | "message", TurnBlock.Content(ContentBlock.Text _) :: rest ->
            root.WriteTo w
            rest
        | "function_call", TurnBlock.Call c :: rest when
            getString "call_id" root = c.id
            && getString "name" root = c.name
            && getString "arguments" root = c.args
            ->
            root.WriteTo w
            rest
        | ("reasoning" | "web_search_call"), _ ->
            root.WriteTo w
            tail
        | _ -> tail

    let rec write =
        function
        | [] -> ()
        | TurnBlock.Content(ContentBlock.Opaque(scope, payload)) :: tail when matches req scope ->
            write (replay payload tail)
        | block :: tail ->
            match block with
            | TurnBlock.Content(ContentBlock.Opaque _) -> ()
            | TurnBlock.Content(ContentBlock.Text text) ->
                item w (fun w ->
                    str w "role" "assistant"
                    str w "content" text)
            | TurnBlock.Call c ->
                item w (fun w ->
                    str w "type" "function_call"
                    str w "call_id" c.id
                    str w "name" c.name
                    str w "arguments" c.args)

            write tail

    write blocks

let private chatModel w blocks =
    let text = StringBuilder()
    let calls = ResizeArray<ToolCall>()

    for block in blocks do
        match block with
        | TurnBlock.Content(ContentBlock.Text s) -> text.Append s |> ignore
        | TurnBlock.Content(ContentBlock.Opaque _) -> ()
        | TurnBlock.Call c -> calls.Add c

    if text.Length > 0 || calls.Count > 0 then
        item w (fun w ->
            str w "role" "assistant"
            str w "content" (text.ToString())

            if calls.Count > 0 then
                objects w "tool_calls" calls (fun w c ->
                    str w "id" c.id
                    str w "type" "function"

                    fields w "function" (fun w ->
                        str w "name" c.name
                        str w "arguments" c.args)))

let private body req compat =
    writeBytes (fun w ->
        str w "model" req.model.scope.model
        flag w "stream" true
        optStr w "prompt_cache_key" req.promptCacheKey

        req.model.config.reasoningEffort
        |> Option.iter (fun e ->
            let effort =
                if e = ReasoningEffort.Off then
                    "none"
                else
                    Config.effortName e

            if compat then
                str w "reasoning_effort" effort
            else
                fields w "reasoning" (fun w -> str w "effort" effort))

        if req.model.kind = ProviderKind.OpenAI then
            Option.iter (number w "max_output_tokens") req.model.config.maxOutputTokens

        if compat then
            fields w "stream_options" (fun w -> flag w "include_usage" true)
            w.WriteStartArray "messages"

            item w (fun w ->
                str w "role" "system"
                str w "content" req.context.systemPrefix)
        else
            flag w "store" false
            strings w "include" [ "reasoning.encrypted_content" ]
            str w "instructions" req.context.systemPrefix
            w.WriteStartArray "input"

        for msg in messages req.context do
            match msg with
            | Message.Prompt(_, text, images) -> item w (fun w -> prompt req compat w text images)
            | Message.Model blocks ->
                if compat then
                    chatModel w blocks
                else
                    responseModel req w blocks
            | Message.ToolResults results ->
                for r in results do
                    item w (fun w ->
                        if compat then
                            str w "role" "tool"
                            str w "tool_call_id" r.callId
                            str w "content" r.output.content
                        else
                            str w "type" "function_call_output"
                            str w "call_id" r.callId

                            if r.output.images.IsEmpty then
                                str w "output" r.output.content
                            else
                                parts req false w "output" r.output.content r.output.images)

                if compat then
                    let images = results |> List.collect _.output.images

                    if not images.IsEmpty then
                        item w (fun w -> prompt req true w "" images)

        w.WriteEndArray()
        let search = req.webSearch && not compat

        if not req.tools.IsEmpty || search then
            w.WriteStartArray "tools"

            for tool in req.tools do
                item w (fun w ->
                    str w "type" "function"

                    if compat then
                        fields w "function" (fun w -> schema w "parameters" tool)
                    else
                        schema w "parameters" tool)

            if search then
                item w (fun w -> str w "type" "web_search")

            w.WriteEndArray()

            if req.toolChoiceNone then
                str w "tool_choice" "none"

        req.jsonSchema
        |> Option.iter (fun value ->
            let format w =
                str w "name" "response"
                raw w "schema" value

            if compat then
                fields w "response_format" (fun w ->
                    str w "type" "json_schema"
                    fields w "json_schema" format)
            else
                fields w "text" (fun w ->
                    fields w "format" (fun w ->
                        str w "type" "json_schema"
                        format w))))

let private usage compat root =
    let input, output =
        if compat then
            "prompt_tokens", "completion_tokens"
        else
            "input_tokens", "output_tokens"

    let detail name =
        tryGetProperty (input + "_details") root
        |> Option.map (count name)
        |> Option.defaultValue 0L

    {
        input = count input root
        output = count output root
        cachedInput = detail "cached_tokens"
        cacheWrite = detail "cache_write_tokens"
    }

let private responses req =
    let text, refusal = StringBuilder(), StringBuilder()
    let output = SortedDictionary<int, JsonElement>()
    let partial = HashSet<int>()
    let arguments = Dictionary<int, string>()
    let mutable terminal = None
    let mutable spend = None

    let add index value =
        if getString "type" value = "function_call" then
            match arguments.TryGetValue index with
            | true, expected when expected <> getString "arguments" value -> invalid "Conflicting call arguments."
            | _ -> ()

            partial.Remove index |> ignore

        output[index] <- value.Clone()

    let requireCompleteCall value =
        if tryGetString "status" value = Some "incomplete" then
            invalid "Incomplete tool call."

    let reconcile (terminalOutput: JsonElement) =
        let count = terminalOutput.GetArrayLength()

        for KeyValue(i, prior) in output do
            if (i < 0 || i >= count) && getString "type" prior = "function_call" then
                invalid "Conflicting completed call."

        let mutable i = 0

        for value in terminalOutput.EnumerateArray() do
            match output.TryGetValue i with
            | true, prior when getString "type" prior = "function_call" ->
                requireCompleteCall value

                for key in [ "type"; "call_id"; "name"; "arguments" ] do
                    if getString key value <> getString key prior then
                        invalid "Conflicting completed call."
            | true, prior when (tryGetString "encrypted_content" prior).IsSome -> ()
            | _ -> add i value

            i <- i + 1

    let receive kind root =
        let index () =
            tryGetInt64 "output_index" root
            |> Option.map int
            |> Option.defaultValue output.Count

        match kind with
        | "response.output_text.delta" ->
            let delta = getString "delta" root
            text.Append delta |> ignore
            req.emitDelta delta
        | "response.refusal.delta" ->
            req.markStarted ()
            refusal.Append(getString "delta" root) |> ignore
        | "response.refusal.done" when refusal.Length = 0 ->
            req.markStarted ()
            refusal.Append(getString "refusal" root) |> ignore
        | "response.function_call_arguments.delta"
        | "response.function_call_arguments.done" ->
            req.markStarted ()
            partial.Add(index ()) |> ignore

            if kind = "response.function_call_arguments.done" then
                arguments[index ()] <- getString "arguments" root
        | "response.output_item.added" ->
            req.markStarted ()

            if getString "type" (property "item" root) = "function_call" then
                partial.Add(index ()) |> ignore
        | "response.output_item.done" ->
            req.markStarted ()
            add (index ()) (property "item" root)
        | "response.completed"
        | "response.incomplete" ->
            let response = property "response" root

            terminal <-
                Some(
                    match tryGetString "status" response with
                    | Some "incomplete" -> true
                    | None
                    | Some "completed" -> kind = "response.incomplete"
                    | Some _ -> invalid "Unsuccessful response."
                )

            spend <- tryGetProperty "usage" response |> Option.map (usage false)

            if terminal = Some true then
                let reason =
                    tryGetProperty "incomplete_details" response
                    |> Option.bind (tryGetString "reason")

                if reason = Some "content_filter" && refusal.Length = 0 then
                    refusal.Append("Content filter") |> ignore

                tryGetProperty "output" response
                |> Option.iter (fun values ->
                    let mutable i = 0

                    for value in values.EnumerateArray() do
                        if getString "type" value <> "function_call" then
                            output[i] <- value.Clone()

                        i <- i + 1)
            else
                tryGetProperty "output" response |> Option.iter reconcile
        | "response.cancelled" -> invalid "Cancelled response."
        | _ -> ()

        terminal.IsSome

    let finish () =
        let truncated = required "response.completed" terminal

        if not truncated && partial.Count > 0 then
            invalid "Incomplete tool call."

        let blocks = ResizeArray<TurnBlock>()
        let mutable hasText = false
        let addContent c = blocks.Add(TurnBlock.Content c)

        for value in output.Values do
            let native () =
                addContent (ContentBlock.Opaque(req.model.scope, value.GetRawText()))

            match getString "type" value with
            | "reasoning"
            | "web_search_call" -> native ()
            | "function_call" when truncated -> ()
            | "function_call" ->
                requireCompleteCall value
                native ()

                blocks.Add(
                    TurnBlock.Call
                        {
                            id = getString "call_id" value
                            name = getString "name" value
                            args = getString "arguments" value
                        }
                )
            | "message" ->
                let s = StringBuilder()

                for part in listOrEmpty "content" id value do
                    match getString "type" part with
                    | "output_text" -> s.Append(getString "text" part) |> ignore
                    | "refusal" when refusal.Length = 0 -> refusal.Append(getString "refusal" part) |> ignore
                    | _ -> ()

                if s.Length > 0 then
                    hasText <- true
                    native ()
                    addContent (ContentBlock.Text(s.ToString()))
            | "refusal" -> refusal.Append(getString "refusal" value) |> ignore
            | _ -> ()

        if not hasText && text.Length > 0 then
            blocks.Insert(0, TurnBlock.Content(ContentBlock.Text(text.ToString())))

        let parts = List.ofSeq blocks

        let turn =
            if refusal.Length > 0 then
                TurnContent.Refused(refusal.ToString())
            elif truncated then
                TurnContent.Truncated(content parts)
            else
                completed parts

        measured (Finished turn) spend

    { receive = receive; finish = finish }

let private chat req =
    let text, refusal = StringBuilder(), StringBuilder()
    let calls = SortedDictionary<int64, StringBuilder * StringBuilder * StringBuilder>()
    let mutable reason, spend = None, None

    let append (target: StringBuilder) name root =
        tryGetString name root |> Option.iter (fun s -> target.Append s |> ignore)

    let receive _ root =
        tryGetProperty "usage" root
        |> Option.iter (fun u -> spend <- Some(usage true u))

        for choice in listOrEmpty "choices" id root do
            if count "index" choice = 0L then
                tryGetString "finish_reason" choice |> Option.iter (fun r -> reason <- Some r)

                match tryGetProperty "delta" choice with
                | None -> ()
                | Some delta ->
                    tryGetString "content" delta
                    |> Option.iter (fun s ->
                        if s <> "" then
                            text.Append s |> ignore
                            req.emitDelta s)

                    append refusal "refusal" delta

                    if refusal.Length > 0 then
                        req.markStarted ()

                    for call in listOrEmpty "tool_calls" id delta do
                        req.markStarted ()
                        let index = getInt64 "index" call

                        if index < 0L then
                            invalid "Invalid tool index."

                        if not (calls.ContainsKey index) then
                            calls[index] <- StringBuilder(), StringBuilder(), StringBuilder()

                        let callId, name, args = calls[index]
                        append callId "id" call

                        tryGetProperty "function" call
                        |> Option.iter (fun f ->
                            append name "name" f
                            append args "arguments" f)

        false

    let finish () =
        let parts =
            [
                if text.Length > 0 then
                    ContentBlock.Text(text.ToString())
            ]

        let turn =
            match required "finish_reason" reason with
            | "content_filter" -> TurnContent.Refused "Content filter"
            | _ when refusal.Length > 0 -> TurnContent.Refused(refusal.ToString())
            | "stop" when calls.Count = 0 -> TurnContent.FinalText parts
            | "length" when calls.Count = 0 -> TurnContent.Truncated parts
            | "tool_calls" ->
                TurnContent.ToolCalls
                    [
                        for part in parts -> TurnBlock.Content part
                        for callId, name, args in calls.Values ->
                            TurnBlock.Call
                                {
                                    id = callId.ToString()
                                    name = name.ToString()
                                    args = args.ToString()
                                }
                    ]
            | _ -> invalid "Unexpected finish reason or incomplete calls."

        measured (Finished turn) spend

    { receive = receive; finish = finish }

let prepare req =
    let headers =
        [ for key in Option.toList req.model.key -> "Authorization", "Bearer " + key ]

    if req.model.kind = ProviderKind.OpenAICompat then
        "/chat/completions", headers, body req true, chat req
    else
        "/responses", headers, body req false, responses req
