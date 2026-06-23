namespace Galatea.App

open System
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime // Json (FSharp.SystemTextJson) for the provider request bodies

// Cognition behind the Mind port. Provider-neutral raw HTTP (any OpenAI/Anthropic-compatible base_url, incl. gateways).
// The boundary is the model's NATIVE interface — native multi-turn messages + native tool-calling — not a re-invented
// text wire (ARCHITECTURE § One interpreter table / § The standing frame). The core stays provider-neutral: assemble
// furnishes a structured `Prompt`, each provider adapter renders it to that provider's native request and maps the
// native response (assistant text + tool_use blocks) back into one `Intent`. The model's own capabilities —
// remembering, revising the standing self, retiring a memory, arming own-time, sustaining another thinking step — are
// native tools alongside the world tools (how the model drives this body, the one forced non-semantic seed). A tool
// result returns as an attributed observation in a later user turn, NOT a native tool_result: the body's record is
// neutral (it holds no provider tool-call id to pair), and the kernel's own loop (Think → Invoke → Invoked → re-Think)
// does the pairing.
module MindAdapter =

    // A static singleton (no per-call socket churn). Its timeout deliberately mirrors the shell's env.timeout
    // (120s) — the shell also wraps the think under its own deadline, so this is the provider-side backstop.
    let private http = new HttpClient(Timeout = TimeSpan.FromSeconds 120.0)
    let private maxTokens = 2048

    let private whoOf (Sender s) = s

    // ---- JSON readers (tolerant; used to read a native tool call's input object) ----

    // TryGetProperty THROWS on a non-object element, so every read goes through this.
    let private tryProp (el: JsonElement) (name: string) : JsonElement option =
        if el.ValueKind <> JsonValueKind.Object then None
        else match el.TryGetProperty name with true, v -> Some v | _ -> None

    let private strProp (el: JsonElement) (name: string) (dflt: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | _ -> dflt

    let private arrProp (el: JsonElement) (name: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> List.ofSeq
        | _ -> []

    // A JSON number (else None). A numeric string yields None, so a malformed input never arms a stray occasion.
    let private numProp (el: JsonElement) (name: string) : double option =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Number -> (match v.TryGetDouble() with true, n -> Some n | _ -> None)
        | _ -> None

    // Read one field out of a tool call's input JSON, disposing the document (the value is copied out). A malformed
    // input yields the default — never an exception, never a fabricated value.
    let private readStr (input: string) (field: string) : string =
        try (use doc = JsonDocument.Parse input in strProp doc.RootElement field "") with _ -> ""
    let private readNum (input: string) (field: string) : double option =
        try (use doc = JsonDocument.Parse input in numProp doc.RootElement field) with _ -> None
    let private readStrArr (input: string) (field: string) : string list =
        try
            (use doc = JsonDocument.Parse input
             arrProp doc.RootElement field |> List.choose (fun e -> if e.ValueKind = JsonValueKind.String then Some(e.GetString()) else None))
        with _ -> []

    // ---- native tool call (provider-neutral): a tool name + its raw-JSON input ----

    type NativeCall = { name: string; input: string }

    // The model's own body-capabilities, expressed as native tools (mapped back to Intent.writes / Intent.after, not
    // Intent.calls). Everything NOT in this set is a world/inward tool routed through Invoke.
    let private bodyToolNames = set [ "remember"; "revise"; "retire"; "wake"; "keep_thinking" ]

    // ---- native response → Intent ----

    // Same overflow-safe seconds→Instant as the relative own-time form needs: a non-finite or so-far-future delay arms
    // NOTHING (silently inverting it into an immediate rouse would be a fabricated occasion). `now` is when the reply is
    // processed; the pure core carries only the absolute Instant.
    let private secondsToInstant (now: Instant) (secs: double) : Instant option =
        if Double.IsFinite secs && secs >= 0.0 then
            let (Instant nowMs) = now
            let ms = secs * 1000.0
            // ms < 2^63 ⇒ (int64 ms) never saturates/wraps; THEN the headroom check is exact integer math.
            if ms < 9223372036854775808.0 then
                let msI = int64 ms
                if msI <= Int64.MaxValue - nowMs then Some(Instant(nowMs + msI)) else None
            else None
        else None

    // Map the model's native turn — assistant text + tool calls — to an Intent. `images` resolves the [image N] handles
    // the prompt surfaced (an unknown handle is dropped, never a fabricated reference). `now` resolves a relative `wake`
    // seconds-from-now into the absolute Instant the core carries. Tolerant: a malformed tool input is skipped, never
    // fabricated into action. The disposition is structural: a world/inward call (it awaits a result) or keep_thinking
    // sustains the next think; otherwise the turn rests — arming a wake if one was called.
    let toIntentFrom (images: Map<string, BlobRef>) (now: Instant) (text: string) (calls: NativeCall list) : Intent =
        let express = match (if isNull text then "" else text.Trim()) with "" -> [] | t -> [ t ]
        let worldCalls =
            calls
            |> List.filter (fun c -> c.name <> "" && not (Set.contains c.name bodyToolNames))
            |> List.map (fun c -> { tool = ToolRef c.name; args = Args c.input })
        // memory edits, in the model's call order (writes @ retires @ standing was the old fixed order; native order
        // is the model's own). memory holds only the grown self — the constitution is structurally un-authorable here.
        let writes =
            calls
            |> List.collect (fun c ->
                match c.name with
                | "remember" ->
                    let content = readStr c.input "content"
                    let imgs = readStrArr c.input "images" |> List.choose (fun h -> Map.tryFind h images) |> List.map Image
                    let parts = (if content = "" then [] else [ Text content ]) @ imgs
                    if List.isEmpty parts then [] else [ Write parts ]
                | "revise" -> (match readStr c.input "content" with "" -> [] | t -> [ Revise [ Text t ] ]) // the one reserved standing-self entry
                | "retire" -> (match readStr c.input "id" with "" -> [] | id -> [ Retire(MemoryId id) ])
                | _ -> [])
        let wake =
            calls
            |> List.tryPick (fun c -> if c.name = "wake" then readNum c.input "seconds" |> Option.bind (secondsToInstant now) else None)
        let sustain = not (List.isEmpty worldCalls) || calls |> List.exists (fun c -> c.name = "keep_thinking")
        // continue wins over a wake: sustaining already carries the loop on, so an accompanying wake is dropped, not armed.
        let after = if sustain then Continue else (match wake with Some t -> Rest(Some t) | None -> Rest None)
        { express = express; calls = worldCalls; writes = writes; after = after }

    // ---- prompt → native messages (multi-turn) ----

    // Drop empty text parts (Anthropic rejects an empty text block) and merge adjacent text into one block.
    let private mergeParts (parts: Part list) : Part list =
        ([], parts)
        ||> List.fold (fun acc p ->
            match acc, p with
            | _, Text "" -> acc
            | Text a :: rest, Text b -> Text(a + b) :: rest
            | _ -> p :: acc)
        |> List.rev

    // the neutral anchor when there is no inbound turn (empty transcript, or one that opens with the being's own speech)
    let private emptyTurn = Text "(no new input — your own time)"

    let private momentTurn (m: Moment) : string * Part list =
        match m with
        | Heard msg -> "user", (Text(whoOf msg.source + ": ") :: msg.content)              // attributed (the inbox carries people and peers alike)
        | Said s -> "assistant", [ Text s ]                                                 // the being's own words, verbatim — no "I:" prefix in native multi-turn
        | Noted (ToolRef t, outcome) ->                                                     // a tool result: an attributed observation in a user turn
            "user",
            (match outcome with
             | Returned ps -> Text("[tool " + t + "] ") :: ps
             | Refused r -> [ Text("[tool " + t + "] refused — " + r) ])
        | Compressed parts -> "user", (Text "[earlier — condensed; recall to retrieve verbatim] " :: parts)

    // recent moments → native turns: merge consecutive same-role moments, drop empty turns, and guarantee the transcript
    // opens with a user turn (providers require it). An own-time transcript that opens with the being's own speech is
    // anchored by a neutral user turn.
    let convoTurns (recent: Moment list) : (string * Part list) list =
        let merged =
            ([], recent |> List.map momentTurn)
            ||> List.fold (fun acc (role, parts) ->
                match acc with
                | (r0, p0) :: rest when r0 = role -> (r0, p0 @ (Text "\n" :: parts)) :: rest
                | _ -> (role, parts) :: acc)
            |> List.rev
        let cleaned = merged |> List.map (fun (r, p) -> r, mergeParts p) |> List.filter (fun (_, p) -> not (List.isEmpty p))
        match cleaned with
        | [] -> [ "user", [ emptyTurn ] ]
        | ("assistant", _) :: _ -> ("user", [ emptyTurn ]) :: cleaned
        | _ -> cleaned

    // Label each image with an [image N] handle (so the model can reference it in a remember) and return the new
    // running count + the handle→BlobRef additions; numbering starts at `start + 1`.
    let private labelParts (start: int) (parts: Part list) : Part list * Map<string, BlobRef> * int =
        let rev, map, n =
            (([], Map.empty, start), parts)
            ||> List.fold (fun (acc, m, n) p ->
                match p with
                | Image b -> let h = sprintf "image %d" (n + 1) in (p :: Text(sprintf "[%s] " h) :: acc, Map.add h b m, n + 1)
                | _ -> (p :: acc, m, n))
        List.rev rev, map, n

    // Single-list image handles (the building block; used directly where a turn is rendered on its own).
    let withImageHandles (parts: Part list) : Part list * Map<string, BlobRef> =
        let l, m, _ = labelParts 0 parts in l, m

    // Number images GLOBALLY across all turns (so [image 2] in a later turn stays distinct) and collect the map.
    let private labelTurns (turns: (string * Part list) list) : (string * Part list) list * Map<string, BlobRef> =
        let rec go acc map n =
            function
            | (role, parts) :: rest ->
                let lp, mp, n' = labelParts n parts
                go ((role, lp) :: acc) (Map.fold (fun s k v -> Map.add k v s) map mp) n' rest
            | [] -> List.rev acc, map
        go [] Map.empty 0 turns

    // The framed standing content, rendered verbatim into the provider's system field (assemble already did the framing).
    let renderSystem (p: Prompt) : string = Format.partsText p.system

    // ---- native tool definitions (catalog + the body capabilities) ----
    // World/inward tools carry no per-tool JSON schema in the catalog (their description states the arg shape), so they
    // get a permissive object schema and the model's input object is captured verbatim as the opaque Args the handler
    // parses. The body capabilities get explicit schemas.

    let private anyObj = box {| ``type`` = "object"; additionalProperties = true |}

    // (name, description, json-schema) for the model's own body capabilities — neutral capability descriptions, never a
    // disposition (personality is never in code; these are how the model drives the body).
    let private bodyToolSpecs : (string * string * obj) list =
        [ "remember",
          "Append a memory — your grown self, kept across time. content: the text to keep. images: handles like \"image 1\" from this turn to attach. (Your standing self is separate — use revise for that.)",
          box {| ``type`` = "object"; properties = {| content = {| ``type`` = "string" |}; images = {| ``type`` = "array"; items = {| ``type`` = "string" |} |} |}; required = [| "content" |] |}
          "revise",
          "Revise your standing self — the one reserved \"who I am now\" entry, always furnished to you by name. content: its new full text (it supersedes the previous, never appends).",
          box {| ``type`` = "object"; properties = {| content = {| ``type`` = "string" |} |}; required = [| "content" |] |}
          "retire",
          "Let go of a memory. id: the [bracketed] id shown beside it in recall.",
          box {| ``type`` = "object"; properties = {| id = {| ``type`` = "string" |} |}; required = [| "id" |] |}
          "wake",
          "Arm your own next rousing: come to rest now and be roused again later (to return to something). seconds: how many seconds from now.",
          box {| ``type`` = "object"; properties = {| seconds = {| ``type`` = "number" |} |}; required = [| "seconds" |] |}
          "keep_thinking",
          "Take another thinking step after this one instead of coming to rest (e.g. to keep working something through). Omit to rest.",
          box {| ``type`` = "object" |} ]

    let private openAiToolDef (name: string) (description: string) (parameters: obj) : obj =
        box {| ``type`` = "function"; ``function`` = {| name = name; description = description; parameters = parameters |} |}

    let private anthropicToolDef (name: string) (description: string) (inputSchema: obj) : obj =
        box {| name = name; description = description; input_schema = inputSchema |}

    // The full native tool set: the catalog's world/inward tools + the body capabilities. EMPTY catalog → no tools at
    // all (the autonomic compress: it only condenses to text, it must not act).
    let private nativeTools (toolDef: string -> string -> obj -> obj) (catalog: ToolCatalog) : obj[] =
        match catalog.tools with
        | [] -> [||]
        | ts ->
            let world = ts |> List.map (fun s -> let (ToolRef n) = s.tool in toolDef n s.description anyObj)
            let body = bodyToolSpecs |> List.map (fun (n, d, p) -> toolDef n d p)
            world @ body |> List.toArray

    let nativeOpenAiTools (catalog: ToolCatalog) : obj[] = nativeTools openAiToolDef catalog
    let nativeAnthropicTools (catalog: ToolCatalog) : obj[] = nativeTools anthropicToolDef catalog

    // ---- multimodal content blocks: resolve an image ref to the provider's native block ----
    // A blob that can't be fetched degrades to a text marker — never a fabricated or silently-dropped image.

    let openAiBlock (blobs: Blobs) (p: Part) : Task<obj> =
        task {
            match p with
            | Text t -> return box {| ``type`` = "text"; text = t |}
            | Image b ->
                match! blobs.get b.hash with
                | Some bytes -> return box {| ``type`` = "image_url"; image_url = {| url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |} |}
                | None -> return box {| ``type`` = "text"; text = "[image unavailable]" |}
        }

    let anthropicBlock (blobs: Blobs) (p: Part) : Task<obj> =
        task {
            match p with
            | Text t -> return box {| ``type`` = "text"; text = t |}
            | Image b ->
                match! blobs.get b.hash with
                | Some bytes -> return box {| ``type`` = "image"; source = {| ``type`` = "base64"; media_type = b.mediaType; data = Convert.ToBase64String bytes |} |}
                | None -> return box {| ``type`` = "text"; text = "[image unavailable]" |}
        }

    let private resolveBlocks (block: Blobs -> Part -> Task<obj>) (blobs: Blobs) (parts: Part list) : Task<obj[]> =
        parts |> List.map (block blobs) |> List.toArray |> Task.WhenAll

    // ---- HTTP ----

    let private postJson (url: string) (headers: (string * string) list) (body: string) : Task<string> =
        task {
            use req = new HttpRequestMessage(HttpMethod.Post, url)
            for (k, v) in headers do req.Headers.TryAddWithoutValidation(k, v) |> ignore
            req.Content <- new StringContent(body, Encoding.UTF8, "application/json")
            let! resp = http.SendAsync req
            let! txt = resp.Content.ReadAsStringAsync()
            if not resp.IsSuccessStatusCode then
                failwithf "provider HTTP %d: %s" (int resp.StatusCode) (if txt.Length > 300 then txt.Substring(0, 300) else txt)
            return txt
        }

    // ---- provider response decoding (assistant text + native tool calls; malformed → throws → Faulted) ----
    // Parse throws on a malformed body, which surfaces as a Faulted (the honest boundary — never a fabricated reply).

    let extractOpenAi (txt: string) : string * NativeCall list =
        use doc = JsonDocument.Parse txt
        match arrProp doc.RootElement "choices" with
        | first :: _ ->
            let msg = Option.defaultValue first (tryProp first "message")
            let text = strProp msg "content" ""
            let calls =
                arrProp msg "tool_calls"
                |> List.choose (fun tc ->
                    match tryProp tc "function" with
                    | Some fn ->
                        let name = strProp fn "name" ""
                        if name = "" then None else Some { name = name; input = strProp fn "arguments" "" } // OpenAI: arguments is a JSON string
                    | None -> None)
            text, calls
        | [] -> "", []

    let extractAnthropic (txt: string) : string * NativeCall list =
        use doc = JsonDocument.Parse txt
        let blocks = arrProp doc.RootElement "content"
        let text =
            blocks
            |> List.filter (fun b -> strProp b "type" "" = "text")
            |> List.map (fun b -> strProp b "text" "")
            |> String.concat ""
        let calls =
            blocks
            |> List.filter (fun b -> strProp b "type" "" = "tool_use")
            |> List.choose (fun b ->
                let name = strProp b "name" ""
                if name = "" then None
                else Some { name = name; input = (match tryProp b "input" with Some v -> v.GetRawText() | None -> "{}") }) // Anthropic: input is a JSON object
        text, calls

    // Anthropic auth, chosen by host: the official API uses x-api-key, gateways use a Bearer token — never both
    // (the official API rejects dual credentials with a 401).
    let anthropicAuth (baseUrl: string) (key: string) : (string * string) list =
        let isOfficial =
            match Uri.TryCreate(baseUrl, UriKind.Absolute) with
            | true, u -> u.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("anthropic.com", StringComparison.OrdinalIgnoreCase)
            | _ -> false
        let auth = if isOfficial then ("x-api-key", key) else ("Authorization", "Bearer " + key)
        [ auth; ("anthropic-version", "2023-06-01") ]

    // ---- request bodies (native: multi-turn `messages` + native `tools`; tools omitted when empty so a no-tool call
    //      isn't rejected) ----

    let openAiBody (model: string) (system: string) (convo: obj[]) (tools: obj[]) : string =
        let messages = if system = "" then convo else Array.append [| box {| role = "system"; content = system |} |] convo
        if tools.Length = 0 then
            Json.serialize {| model = model; max_tokens = maxTokens; messages = messages |}
        else
            Json.serialize {| model = model; max_tokens = maxTokens; messages = messages; tools = tools; tool_choice = "auto" |}

    let anthropicBody (model: string) (system: string) (convo: obj[]) (tools: obj[]) : string =
        if tools.Length = 0 then
            Json.serialize {| model = model; max_tokens = maxTokens; system = system; messages = convo |}
        else
            Json.serialize {| model = model; max_tokens = maxTokens; system = system; messages = convo; tools = tools |}

    // ---- providers (each implements the Mind port) ----

    let openAi (model: string) (baseUrl: string) (key: string) (blobs: Blobs) (clock: Clock) : Mind =
        { think =
            fun prompt ->
                task {
                    let system = renderSystem prompt
                    let turns, images = labelTurns (convoTurns prompt.recent)
                    // OpenAI assistant content is a plain string (no media there); user content is an array of blocks (media rides here).
                    let! convo =
                        turns
                        |> List.map (fun (role, parts) ->
                            task {
                                if role = "assistant" then return box {| role = "assistant"; content = Format.partsText parts |}
                                else
                                    let! blocks = resolveBlocks openAiBlock blobs parts
                                    return box {| role = "user"; content = blocks |}
                            })
                        |> List.toArray
                        |> Task.WhenAll
                    let body = openAiBody model system convo (nativeOpenAiTools prompt.catalog)
                    let! txt = postJson (baseUrl.TrimEnd('/') + "/chat/completions") [ "Authorization", "Bearer " + key ] body
                    let text, calls = extractOpenAi txt
                    return toIntentFrom images (clock.now ()) text calls
                } }

    let anthropic (model: string) (baseUrl: string) (key: string) (blobs: Blobs) (clock: Clock) : Mind =
        { think =
            fun prompt ->
                task {
                    let system = renderSystem prompt
                    let turns, images = labelTurns (convoTurns prompt.recent)
                    // Anthropic content is always an array of blocks, for both roles.
                    let! convo =
                        turns
                        |> List.map (fun (role, parts) ->
                            task {
                                let! blocks = resolveBlocks anthropicBlock blobs parts
                                return box {| role = role; content = blocks |}
                            })
                        |> List.toArray
                        |> Task.WhenAll
                    let body = anthropicBody model system convo (nativeAnthropicTools prompt.catalog)
                    let! txt = postJson (baseUrl.TrimEnd('/') + "/v1/messages") (anthropicAuth baseUrl key) body
                    let text, calls = extractAnthropic txt
                    return toIntentFrom images (clock.now ()) text calls
                } }

    // A deterministic, no-network mind for when no key is configured. Honestly flags it's the stub and echoes the last
    // inbound turn; never pretends to think.
    let stub: Mind =
        { think =
            fun prompt ->
                let last =
                    convoTurns prompt.recent
                    |> List.filter (fun (r, _) -> r = "user")
                    |> List.tryLast
                    |> Option.map (fun (_, parts) -> Format.partsText parts)
                    |> Option.defaultValue ""
                let reply =
                    if last = "" || last = Format.partsText [ emptyTurn ] then "(no mind configured — I'm the stub; set a provider key to let me think)"
                    else "(stub mind, not really thinking) I heard: " + last
                Task.FromResult { express = [ reply ]; calls = []; writes = []; after = Rest None } }

    let private defaultBaseUrl =
        function
        | "openai" -> "https://api.openai.com/v1"
        | "anthropic" -> "https://api.anthropic.com"
        | _ -> ""

    // Build the Mind for the active provider; fall back to the stub if no key is set. blobs is threaded to the
    // live providers so perceived images render natively; the stub ignores it.
    let fromConfig (blobs: Blobs) (clock: Clock) (cfg: MindConfig) : Mind =
        match Config.activeProvider cfg with
        | None -> stub
        | Some p ->
            match Config.resolveKey p with
            | None -> stub
            | Some key ->
                let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrl cfg.active)
                match cfg.active with
                | "openai" -> openAi p.model baseUrl key blobs clock
                | "anthropic" -> anthropic p.model baseUrl key blobs clock
                | _ -> stub
