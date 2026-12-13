module internal Galatea.Engine.Gemini

open System
open System.Collections.Generic
open System.Text
open Galatea.Core
open Galatea.Engine.JsonPrimitives
open Galatea.Engine.ProviderCommon

let private body req =
    let names = Dictionary<string, string>(StringComparer.Ordinal)

    writeBytes (fun w ->
        let text s = item w (fun w -> str w "text" s)

        fields w "systemInstruction" (fun w ->
            w.WriteStartArray "parts"
            text req.context.systemPrefix
            w.WriteEndArray())

        let prompt s images =
            if s <> "" then
                text s

            for image in images do
                item w (fun w ->
                    fields w "inlineData" (fun w ->
                        str w "mimeType" image.mimeType
                        str w "data" (req.image image)))

        let model blocks =
            let mutable signature = None

            let part write =
                item w (fun w ->
                    optStr w "thoughtSignature" signature
                    write w)

                signature <- None

            for block in blocks do
                match block with
                | TurnBlock.Content(ContentBlock.Opaque(scope, value)) ->
                    if matches req scope then
                        signature <- Some value
                | TurnBlock.Content(ContentBlock.Text s) -> part (fun w -> str w "text" s)
                | TurnBlock.Call c ->
                    names[c.id] <- c.name

                    part (fun w ->
                        fields w "functionCall" (fun w ->
                            str w "id" c.id
                            str w "name" c.name
                            raw w "args" c.args))

            if signature.IsSome then
                part (fun w -> str w "text" "")

        let result (r: ToolResult) =
            match names.TryGetValue r.callId with
            | false, _ -> invalid "No preceding function call."
            | true, name ->
                item w (fun w ->
                    fields w "functionResponse" (fun w ->
                        str w "id" r.callId
                        str w "name" name

                        fields w "response" (fun w ->
                            str w (if r.output.isError then "error" else "output") r.output.content)))

                prompt "" r.output.images

        w.WriteStartArray "contents"
        grouped w "parts" "model" req model result prompt
        w.WriteEndArray()

        if not req.tools.IsEmpty || req.webSearch then
            w.WriteStartArray "tools"

            if not req.tools.IsEmpty then
                item w (fun w -> objects w "functionDeclarations" req.tools (fun w tool -> schema w "parameters" tool))

            if req.webSearch then
                item w (fun w -> fields w "google_search" ignore)

            w.WriteEndArray()

        if req.toolChoiceNone && not req.tools.IsEmpty then
            fields w "toolConfig" (fun w -> fields w "functionCallingConfig" (fun w -> str w "mode" "NONE"))

        req.jsonSchema
        |> Option.iter (fun s ->
            fields w "generationConfig" (fun w ->
                str w "responseMimeType" "application/json"
                raw w "responseSchema" s)))

let private decoder req =
    let blocks = ResizeArray<TurnBlock>()
    let buffer = StringBuilder()
    let ids = HashSet<string>(StringComparer.Ordinal)
    let missing = ResizeArray<int>()
    let mutable reason, spend = None, None

    let flush () =
        if buffer.Length > 0 then
            blocks.Add(TurnBlock.Content(ContentBlock.Text(buffer.ToString())))
            buffer.Clear() |> ignore

    let add part =
        req.markStarted ()

        let signature = tryGetString "thoughtSignature" part

        signature
        |> Option.iter (fun s ->
            flush ()
            blocks.Add(TurnBlock.Content(ContentBlock.Opaque(req.model.scope, s))))

        let thought = tryGetBool "thought" part = Some true

        if not thought then
            tryGetString "text" part
            |> Option.iter (fun s ->
                buffer.Append s |> ignore
                req.emitDelta s)

        // Keep the signature on its original part, including an empty thought part.
        let functionCall = tryGetProperty "functionCall" part

        if signature.IsSome && functionCall.IsNone then
            if buffer.Length = 0 then
                blocks.Add(TurnBlock.Content(ContentBlock.Text ""))
            else
                flush ()

        functionCall
        |> Option.iter (fun call ->
            flush ()

            let id =
                match tryGetString "id" call with
                | Some value ->
                    ids.Add value |> ignore
                    value
                | None ->
                    missing.Add blocks.Count
                    ""

            let args =
                tryGetProperty "args" call
                |> Option.map _.GetRawText()
                |> Option.defaultValue "{}"

            blocks.Add(
                TurnBlock.Call
                    {
                        id = id
                        name = getString "name" call
                        args = args
                    }
            ))

    let receive _ root =
        tryGetProperty "promptFeedback" root
        |> Option.bind (tryGetString "blockReason")
        |> Option.iter (fun r -> reason <- Some r)

        for candidate in listOrEmpty "candidates" id root do
            if count "index" candidate = 0L then
                tryGetProperty "content" candidate
                |> Option.bind (tryGetProperty "parts")
                |> Option.iter (fun parts ->
                    for part in parts.EnumerateArray() do
                        add part)

                tryGetString "finishReason" candidate |> Option.iter (fun r -> reason <- Some r)

        tryGetProperty "usageMetadata" root
        |> Option.iter (fun u ->
            spend <-
                Some
                    {
                        input = count "promptTokenCount" u
                        cachedInput = count "cachedContentTokenCount" u
                        output = count "candidatesTokenCount" u + count "thoughtsTokenCount" u
                    })

        false

    let finish () =
        flush ()
        // Reserve explicit IDs from every chunk before allocating local ones.
        let rec syntheticId () =
            let id = $"gemini_{Guid.NewGuid():N}"
            if ids.Add id then id else syntheticId ()

        for index in missing do
            match blocks[index] with
            | TurnBlock.Call c -> blocks[index] <- TurnBlock.Call { c with id = syntheticId () }
            | TurnBlock.Content _ -> invalidOp "Missing Gemini call."

        let parts = List.ofSeq blocks

        let turn =
            match required "finishReason" reason with
            | "STOP" -> completed parts
            | "MAX_TOKENS" when ids.Count = 0 -> TurnContent.Truncated(content parts)
            | "SAFETY"
            | "RECITATION"
            | "PROHIBITED_CONTENT"
            | "BLOCKLIST" as r -> TurnContent.Refused r
            | _ -> invalid "Unexpected Gemini finish reason or incomplete tool calls."

        turn, spend

    { receive = receive; finish = finish }

let prepare req =
    let model = Uri.EscapeDataString req.model.scope.model

    $"/v1beta/models/{model}:streamGenerateContent?alt=sse",
    [ "x-goog-api-key", req.model.key.Value ],
    body req,
    decoder req
