namespace Galatea.App

open System
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime // Json (FSharp.SystemTextJson) for the provider request bodies

// Cognition behind the Mind port. Provider-neutral raw HTTP (any OpenAI/Anthropic-compatible base_url, incl.
// gateways). The model returns a small "wire" JSON mapped to Intent; plain text falls back to a single spoken
// line, so a non-conforming reply becomes honest speech, never a crash. Cessation needs an EXPLICIT end:true.
module MindAdapter =

    // A static singleton (no per-call socket churn). Its timeout deliberately mirrors the shell's env.timeout
    // (120s) — the shell also wraps the think under its own deadline, so this is the provider-side backstop.
    let private http = new HttpClient(Timeout = TimeSpan.FromSeconds 120.0)
    let private maxTokens = 2048

    let private instruction =
        "Reply with ONLY one JSON object (no prose around it) of this exact shape:\n"
        + "{\"say\": \"<what you say to them, or null>\", "
        + "\"continue\": <true to keep thinking now — e.g. to use a tool's result — else false to rest>, "
        + "\"end\": <true ONLY if you are choosing to end yourself — final and irreversible; else false>, "
        + "\"tools\": [{\"tool\": \"name\", \"args\": <a string or a JSON object, as the tool's description says>}], "
        + "\"remember\": [{\"scope\": \"self|relationship\", \"kind\": \"observation|insight|commitment\", \"content\": \"...\", \"images\": [\"image 1\"]}], "
        + "\"retire\": [\"<memory id to let go of>\"], "
        + "\"rescope\": [{\"id\": \"<memory id>\", \"scope\": \"self|relationship\"}]}\n"
        + "Use [] for empty lists, null/false for absent fields. Put your spoken reply in \"say\". Set \"continue\": true "
        + "when you call a tool and want to think again with its result. Memory ids are the [bracketed] tokens in read_self."

    // ---- wire → Intent ----

    // TryGetProperty THROWS on a non-object element, so every read goes through this — a wrong-shape reply
    // yields a default and degrades to honest fallback, never an exception.
    let private tryProp (el: JsonElement) (name: string) : JsonElement option =
        if el.ValueKind <> JsonValueKind.Object then None
        else match el.TryGetProperty name with true, v -> Some v | _ -> None

    let private strProp (el: JsonElement) (name: string) (dflt: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | _ -> dflt

    // Tool args may be a bare string ("the url") OR a structured JSON object ({path, content}) — capture the raw
    // JSON either way and hand it to the tool's handler to parse, so both forms are natural for the model.
    let private rawProp (el: JsonElement) (name: string) : string =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | Some v -> v.GetRawText()
        | None -> ""

    let private arrProp (el: JsonElement) (name: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> List.ofSeq
        | _ -> []

    // Conservative booleans: only an explicit JSON `true` counts — so a malformed reply can never accidentally
    // cease her, nor force a continue.
    let private boolProp (el: JsonElement) (name: string) =
        match tryProp el name with Some v -> v.ValueKind = JsonValueKind.True | None -> false

    let private parseScope = function "relationship" -> Relationship | _ -> Self // never Constitution — the model can't author the spine
    let private parseKind = function "insight" -> Insight | "commitment" -> Commitment | _ -> Observation

    // Map the model's reply to an Intent, tolerant at every level: null/empty → nothing; non-JSON → honest
    // speech; malformed elements skipped — never fabricated into action, never a crash. `images` resolves the
    // [image N] handles the prompt surfaced; an unknown handle is dropped (never a fabricated reference).
    let parseIntentWith (images: Map<string, BlobRef>) (raw: string) : Intent =
        let raw = if isNull raw then "" else raw
        let fallback () =
            if String.IsNullOrWhiteSpace raw then { express = []; calls = []; writes = []; after = Rest }
            else { express = [ raw.Trim() ]; calls = []; writes = []; after = Rest }
        let lo = raw.IndexOf '{'
        let hi = raw.LastIndexOf '}'
        if lo < 0 || hi <= lo then
            fallback ()
        else
            try
                use doc = JsonDocument.Parse(raw.Substring(lo, hi - lo + 1))
                let root = doc.RootElement
                let objs name = arrProp root name |> List.filter (fun e -> e.ValueKind = JsonValueKind.Object)
                let express = match strProp root "say" "" with "" -> [] | t -> [ t ]
                let after = if boolProp root "end" then Ceasing elif boolProp root "continue" then Continue else Rest
                let calls =
                    objs "tools"
                    |> List.map (fun t -> { tool = ToolRef(strProp t "tool" ""); args = Args(rawProp t "args") })
                    |> List.filter (fun c -> let (ToolRef n) = c.tool in n <> "")
                let writes =
                    objs "remember"
                    |> List.choose (fun r ->
                        let text = strProp r "content" ""
                        let imgs =
                            arrProp r "images"
                            |> List.choose (fun h -> if h.ValueKind = JsonValueKind.String then Map.tryFind (h.GetString()) images else None)
                            |> List.map Image
                        let content = (if text = "" then [] else [ Text text ]) @ imgs
                        if List.isEmpty content then None
                        else Some(Write(parseScope (strProp r "scope" "self"), parseKind (strProp r "kind" "observation"), content)))
                let retires =
                    arrProp root "retire"
                    |> List.choose (fun e -> if e.ValueKind = JsonValueKind.String && e.GetString() <> "" then Some(Retire(MemoryId(e.GetString()))) else None)
                let rescopes =
                    objs "rescope"
                    |> List.choose (fun r ->
                        match strProp r "id" "" with
                        | "" -> None
                        | id -> Some(Rescope(MemoryId id, parseScope (strProp r "scope" "self"))))
                { express = express; calls = calls; writes = writes @ retires @ rescopes; after = after }
            with _ ->
                fallback ()

    // As parseIntentWith with no image handles — for callers/tests without a prompt context.
    let parseIntent (raw: string) : Intent = parseIntentWith Map.empty raw

    // ---- prompt rendering (the new assemble's sections: Tools → system; Recalled + Recent → user) ----

    let private sectionParts (p: Prompt) (label: string) =
        p.sections |> List.tryFind (fun s -> s.label = label) |> Option.map (fun s -> s.parts) |> Option.defaultValue []

    // Drop empty text parts (Anthropic rejects an empty text block) and merge adjacent text into one block.
    let private mergeParts (parts: Part list) : Part list =
        ([], parts)
        ||> List.fold (fun acc p ->
            match acc, p with
            | _, Text "" -> acc
            | Text a :: rest, Text b -> Text(a + b) :: rest
            | _ -> p :: acc)
        |> List.rev

    // The tool catalog (if any) + the JSON wire instruction → the system string. Media-bearing content rides the
    // user message, so a remembered/perceived image is seen natively there.
    let renderSystem (p: Prompt) : string =
        let tools = sectionParts p "Tools" |> Format.partsText
        (if tools = "" then "" else "Tools available:\n" + tools + "\n\n") + instruction

    // The turn she answers, as multipart content: recalled memory (native media), then the recent transcript.
    // Empty text dropped, adjacent text merged.
    let renderUser (p: Prompt) : Part list =
        let blocks =
            [ sectionParts p "Recalled"; sectionParts p "Recent" ]
            |> List.filter (fun ps -> ps |> List.exists (function Text "" -> false | _ -> true))
        let joined =
            blocks
            |> List.mapi (fun i ps -> if i > 0 then Text "\n\n" :: ps else ps)
            |> List.concat
            |> mergeParts
        match joined with
        | [] -> [ Text "(the conversation is just beginning — or this is your own quiet time)" ]
        | ps -> ps

    // Label each image with an [image N] handle (so she can reference it in a remember) and return the
    // handle→BlobRef map for parseIntentWith to resolve.
    let withImageHandles (parts: Part list) : Part list * Map<string, BlobRef> =
        let rev, map, _ =
            (([], Map.empty, 0), parts)
            ||> List.fold (fun (acc, m, n) p ->
                match p with
                | Image b ->
                    let h = sprintf "image %d" (n + 1)
                    p :: Text(sprintf "[%s] " h) :: acc, Map.add h b m, n + 1
                | _ -> p :: acc, m, n)
        List.rev rev, map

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

    // ---- provider response decoding (absent content → "" → honest fallback; malformed → throws → Faulted) ----

    let extractOpenAi (txt: string) : string =
        use doc = JsonDocument.Parse txt
        match arrProp doc.RootElement "choices" with
        | first :: _ -> strProp (Option.defaultValue first (tryProp first "message")) "content" ""
        | [] -> ""

    let extractAnthropic (txt: string) : string =
        use doc = JsonDocument.Parse txt
        arrProp doc.RootElement "content"
        |> List.filter (fun b -> strProp b "type" "" = "text")
        |> List.map (fun b -> strProp b "text" "")
        |> String.concat ""

    // Anthropic auth, chosen by host: the official API uses x-api-key, gateways use a Bearer token — never both
    // (the official API rejects dual credentials with a 401).
    let anthropicAuth (baseUrl: string) (key: string) : (string * string) list =
        let isOfficial =
            match Uri.TryCreate(baseUrl, UriKind.Absolute) with
            | true, u -> u.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("anthropic.com", StringComparison.OrdinalIgnoreCase)
            | _ -> false
        let auth = if isOfficial then ("x-api-key", key) else ("Authorization", "Bearer " + key)
        [ auth; ("anthropic-version", "2023-06-01") ]

    // ---- providers (each implements the Mind port) ----

    let openAi (model: string) (baseUrl: string) (key: string) (blobs: Blobs) : Mind =
        { think =
            fun prompt ->
                task {
                    let system = renderSystem prompt
                    let labeled, images = withImageHandles (renderUser prompt)
                    let! userBlocks = resolveBlocks openAiBlock blobs labeled
                    let body =
                        Json.serialize
                            {| model = model
                               max_tokens = maxTokens
                               messages =
                                [| box {| role = "system"; content = system |}
                                   box {| role = "user"; content = userBlocks |} |] |}
                    let! txt = postJson (baseUrl.TrimEnd('/') + "/chat/completions") [ "Authorization", "Bearer " + key ] body
                    return parseIntentWith images (extractOpenAi txt)
                } }

    let anthropic (model: string) (baseUrl: string) (key: string) (blobs: Blobs) : Mind =
        { think =
            fun prompt ->
                task {
                    let system = renderSystem prompt
                    let labeled, images = withImageHandles (renderUser prompt)
                    let! userBlocks = resolveBlocks anthropicBlock blobs labeled
                    let body =
                        Json.serialize
                            {| model = model
                               max_tokens = maxTokens
                               system = system
                               messages = [| {| role = "user"; content = userBlocks |} |] |}
                    let! txt = postJson (baseUrl.TrimEnd('/') + "/v1/messages") (anthropicAuth baseUrl key) body
                    return parseIntentWith images (extractAnthropic txt)
                } }

    // A deterministic, no-network mind for when no key is configured. Honestly flags it's the stub and echoes
    // what she heard; never pretends to think.
    let stub: Mind =
        { think =
            fun prompt ->
                let last =
                    (sectionParts prompt "Recent" |> Format.partsText).Split('\n')
                    |> Array.filter (fun l -> l <> "")
                    |> Array.tryLast
                    |> Option.defaultValue ""
                let reply =
                    if last = "" then "(no mind configured — I'm the stub; set a provider key to let me think)"
                    else "(stub mind, not really thinking) I heard: " + last
                Task.FromResult { express = [ reply ]; calls = []; writes = []; after = Rest } }

    let private defaultBaseUrl =
        function
        | "openai" -> "https://api.openai.com/v1"
        | "anthropic" -> "https://api.anthropic.com"
        | _ -> ""

    // Build the Mind for the active provider; fall back to the stub if no key is set. blobs is threaded to the
    // live providers so perceived images render natively; the stub ignores it.
    let fromConfig (blobs: Blobs) (cfg: MindConfig) : Mind =
        match Config.activeProvider cfg with
        | None -> stub
        | Some p ->
            match Config.resolveKey p with
            | None -> stub
            | Some key ->
                let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrl cfg.active)
                match cfg.active with
                | "openai" -> openAi p.model baseUrl key blobs
                | "anthropic" -> anthropic p.model baseUrl key blobs
                | _ -> stub

// The embedder: a MULTIMODAL embeddings endpoint. The whole multipart cue is sent as ONE input so the model
// returns ONE combined vector — text and images in the same space, comparable by cosine. Best-effort: any
// failure yields None, so recall degrades to recency + importance, never crashing.
module EmbedderAdapter =

    // Tight timeout: a hung endpoint must not stall recall — it times out → None → degrade.
    let private http = new HttpClient(Timeout = TimeSpan.FromSeconds 15.0)

    // Parse an embeddings body { "data": [ { "embedding": [floats] } ] }; off-spec/empty → None.
    let parseEmbedding (txt: string) : Vector option =
        try
            use doc = JsonDocument.Parse txt
            match doc.RootElement.TryGetProperty "data" with
            | true, data when data.ValueKind = JsonValueKind.Array && data.GetArrayLength() > 0 ->
                match data.[0].TryGetProperty "embedding" with
                | true, emb when emb.ValueKind = JsonValueKind.Array ->
                    let arr = [| for x in emb.EnumerateArray() do if x.ValueKind = JsonValueKind.Number then yield x.GetDouble() |]
                    if arr.Length > 0 then Some(Vector arr) else None
                | _ -> None
            | _ -> None
        with _ ->
            None

    // One part → an embeddings content block. Empty text and an unfetchable image are DROPPED (None) — here a
    // placeholder would pollute the vector with spurious "unavailable" semantics.
    let embedBlock (blobs: Blobs) (p: Part) : Task<obj option> =
        task {
            match p with
            | Text "" -> return None
            | Text t -> return Some(box {| ``type`` = "text"; text = t |})
            | Image b ->
                match! blobs.get b.hash with
                | Some bytes -> return Some(box {| ``type`` = "image_url"; image_url = {| url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |} |})
                | None -> return None
        }

    let private resolveInput (blobs: Blobs) (parts: Part list) : Task<obj[]> =
        task {
            let! blocks = parts |> List.map (embedBlock blobs) |> List.toArray |> Task.WhenAll
            return blocks |> Array.choose id
        }

    // An embedder against baseUrl/embeddings. key is optional (Bearer when present). Empty content → None.
    let openAi (model: string) (baseUrl: string) (key: string option) (blobs: Blobs) : Embedder =
        fun parts ->
            task {
                try
                    let! input = resolveInput blobs parts
                    if input.Length = 0 then
                        return None
                    else
                        use req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/embeddings")
                        match key with
                        | Some k -> req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + k) |> ignore
                        | None -> ()
                        // Wire shape: one multimodal input (parts nested under `content`) → one combined vector.
                        // Provider-specific (the multimodal-embeddings contract is not yet standardized); tune
                        // model/baseUrl in config to match your endpoint. Off-spec → parseEmbedding None → degrade.
                        req.Content <- new StringContent(Json.serialize {| model = model; inputs = [| {| content = input |} |] |}, Encoding.UTF8, "application/json")
                        let! resp = http.SendAsync req
                        let! body = resp.Content.ReadAsStringAsync()
                        return if resp.IsSuccessStatusCode then parseEmbedding body else None
                with _ ->
                    return None // unreachable / timeout / malformed → degrade, never crash
            }

    let none: Embedder = fun _ -> Task.FromResult None

    // Build the embedder from the optional config profile. The key is optional (keyless local models work).
    let fromConfig (blobs: Blobs) (cfg: ProviderConfig option) : Embedder =
        match cfg with
        | None -> none
        | Some p -> openAi p.model (p.baseUrl |> Option.defaultValue "https://api.openai.com/v1") (Config.resolveKey p) blobs
