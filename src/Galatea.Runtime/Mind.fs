namespace Galatea.Runtime

open System
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core

/// Cognition adapters behind the `Mind` port. Provider-neutral raw HTTP (any OpenAI/Anthropic-compatible
/// base_url, incl. gateways). The model returns a small "wire" JSON mapped to `Intent`; plain text falls back
/// to a single `Says`, so a non-conforming reply becomes honest speech, never a crash.
module MindAdapter =

    let private http = new HttpClient(Timeout = TimeSpan.FromSeconds 120.0)
    let private maxTokens = 2048

    let private instruction =
        "Reply with ONLY one JSON object (no prose around it) of this exact shape:\n"
        + "{\"say\": \"<what you say to them, or null>\", "
        + "\"end\": <true ONLY if you are choosing to end yourself — final and irreversible; else false>, "
        + "\"tools\": [{\"tool\": \"name\", \"args\": \"string\"}], "
        + "\"remember\": [{\"scope\": \"self|relationship\", \"kind\": \"observation|insight|commitment\", \"content\": \"...\", \"images\": [\"image 1\"]}]}\n"
        + "Use [] for empty lists and null for absent fields. Put your spoken reply in \"say\". "
        + "To remember an image you can see, list its [image N] label in that entry's \"images\" (else use [])."

    // ---- wire → Intent ----

    // TryGetProperty THROWS on a non-object element, so every read goes through this — a wrong-shape reply
    // yields a default and degrades to honest fallback, never an exception.
    let private tryProp (el: JsonElement) (name: string) : JsonElement option =
        if el.ValueKind <> JsonValueKind.Object then None
        else
            match el.TryGetProperty name with
            | true, v -> Some v
            | _ -> None

    let private strProp (el: JsonElement) (name: string) (dflt: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | _ -> dflt

    let private arrProp (el: JsonElement) (name: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> List.ofSeq
        | _ -> []

    // Conservative: only an explicit JSON `true` is ending — null/missing/string/other is not, so a malformed
    // reply can never accidentally cease her.
    let private isEnding (el: JsonElement) =
        match tryProp el "end" with
        | Some v -> v.ValueKind = JsonValueKind.True
        | None -> false

    let private parseScope =
        function
        | "relationship" -> Relationship
        | _ -> Self // never Constitution — the model can't write the immutable spine via a reply

    let private parseKind =
        function
        | "insight" -> Insight
        | "commitment" -> Commitment
        | _ -> Observation

    /// Map the model's reply to an `Intent`, tolerant at every level: null/empty → nothing; plain text → honest
    /// speech; malformed elements skipped — never fabricated into action, never a crash. `images` maps the
    /// [image N] handles the prompt surfaced to their `Blob`s, so a `remember` entry can attach an image she sees;
    /// an unknown handle is dropped (honest — never a fabricated reference).
    let parseIntentWith (images: Map<string, Blob>) (raw: string) : Intent =
        let raw = if isNull raw then "" else raw
        let empty = { express = []; calls = []; writes = [] }
        let fallback () =
            if String.IsNullOrWhiteSpace raw then empty
            else { empty with express = [ Says { text = raw.Trim() } ] }
        // heuristic: the wire reply is a single JSON object — take the outermost {...}
        let lo = raw.IndexOf '{'
        let hi = raw.LastIndexOf '}'
        if lo < 0 || hi <= lo then
            fallback ()
        else
            try
                use doc = JsonDocument.Parse(raw.Substring(lo, hi - lo + 1))
                let root = doc.RootElement
                let objs (name: string) = arrProp root name |> List.filter (fun e -> e.ValueKind = JsonValueKind.Object)
                let say =
                    match strProp root "say" "" with
                    | "" -> []
                    | t -> [ Says { text = t } ]
                let ending = if isEnding root then [ Ending ] else []
                let calls =
                    objs "tools"
                    |> List.map (fun t -> { tool = ToolRef(strProp t "tool" ""); args = Args(strProp t "args" "") })
                    |> List.filter (fun c -> let (ToolRef n) = c.tool in n <> "")
                let writes =
                    objs "remember"
                    |> List.map (fun r ->
                        let text = strProp r "content" ""
                        let imgs =
                            arrProp r "images"
                            |> List.choose (fun h -> if h.ValueKind = JsonValueKind.String then Map.tryFind (h.GetString()) images else None)
                            |> List.map Image
                        { scope = parseScope (strProp r "scope" "self")
                          kind = parseKind (strProp r "kind" "observation")
                          content = (if text = "" then [] else [ Text text ]) @ imgs })
                    |> List.filter (fun w -> not (List.isEmpty w.content))
                let express = say @ ending
                if List.isEmpty express && List.isEmpty calls && List.isEmpty writes then fallback ()
                else { express = express; calls = calls; writes = writes }
            with _ ->
                fallback ()

    /// As `parseIntentWith` with no image handles (text-only memos) — for callers/tests without a prompt context.
    let parseIntent (raw: string) : Intent = parseIntentWith Map.empty raw

    // ---- prompt rendering ----

    let private sectionParts (p: Prompt) (label: string) =
        p.sections |> List.tryFind (fun s -> s.label = label) |> Option.map (fun s -> s.parts) |> Option.defaultValue []

    /// Drop empty text parts (Anthropic rejects an empty text block) and merge adjacent text into one block.
    let private mergeParts (parts: Part list) : Part list =
        ([], parts)
        ||> List.fold (fun acc p ->
            match acc, p with
            | _, Text "" -> acc
            | Text a :: rest, Text b -> Text(a + b) :: rest
            | _ -> p :: acc)
        |> List.rev

    /// The stable text frame + the JSON instruction → the system string. Media-bearing sections (Recalled,
    /// Recent) ride the user message instead, so a remembered/perceived image is seen natively there.
    let renderSystem (p: Prompt) : string =
        let frame =
            [ "Constitution"; "Self"; "Tools"; "Relationship" ]
            |> List.map (fun l -> sectionParts p l |> Format.partsText)
            |> List.filter (fun s -> s <> "")
            |> String.concat "\n\n"
        (if frame = "" then "" else frame + "\n\n") + instruction

    /// The turn she answers, as multipart content: recalled memory (native media), then the recent transcript,
    /// then — on an idle open turn — the open framing as the live "now". Empty text dropped, adjacent text merged.
    let renderUser (p: Prompt) : Part list =
        let blocks =
            [ sectionParts p "Recalled"; sectionParts p "Recent"; sectionParts p "Occasion" ]
            |> List.filter (fun ps -> ps |> List.exists (function Text "" -> false | _ -> true))
        let joined =
            blocks
            |> List.mapi (fun i ps -> if i > 0 then Text "\n\n" :: ps else ps)
            |> List.concat
            |> mergeParts
        match joined with
        | [] -> [ Text "(the conversation is just beginning — greet them)" ]
        | ps -> ps

    /// Label each image in the user content with an `[image N]` handle (so she can reference it in a `remember`)
    /// and return the handle→`Blob` map for `parseIntentWith` to resolve.
    let withImageHandles (parts: Part list) : Part list * Map<string, Blob> =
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
    // Text and image blocks differ in shape, so each is boxed and serialized by runtime type. A blob that can't
    // be fetched degrades to a text marker — never a fabricated or silently-dropped image.

    /// One part → an OpenAI chat content block (`{type:text}` or `{type:image_url, image_url:{url:"data:…"}}`).
    let openAiBlock (blobs: Blobs) (p: Part) : Task<obj> =
        task {
            match p with
            | Text t -> return box {| ``type`` = "text"; text = t |}
            | Image b ->
                match! blobs.get b.hash with
                | Some bytes -> return box {| ``type`` = "image_url"; image_url = {| url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |} |}
                | None -> return box {| ``type`` = "text"; text = "[image unavailable]" |}
        }

    /// One part → an Anthropic messages content block (`{type:text}` or `{type:image, source:{type:base64,…}}`).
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

    // ---- provider response decoding ----
    // Absent content → "" (→ honest fallback); malformed JSON throws → Faulted → the turn closes without a
    // fabricated reply (the shell says so as a not-her notice).

    /// Pull the assistant text out of an OpenAI chat-completions body.
    let extractOpenAi (txt: string) : string =
        use doc = JsonDocument.Parse txt
        match arrProp doc.RootElement "choices" with
        | first :: _ -> strProp (Option.defaultValue first (tryProp first "message")) "content" ""
        | [] -> ""

    /// Concatenate the text blocks of an Anthropic messages body (ignoring non-text blocks, e.g. tool_use).
    let extractAnthropic (txt: string) : string =
        use doc = JsonDocument.Parse txt
        arrProp doc.RootElement "content"
        |> List.filter (fun b -> strProp b "type" "" = "text")
        |> List.map (fun b -> strProp b "text" "")
        |> String.concat ""

    /// Anthropic auth headers, chosen by host: the official API uses `x-api-key`, gateways use a Bearer token.
    /// Per-endpoint selection means we never send both at once (the official API rejects that with a 401).
    let anthropicAuth (baseUrl: string) (key: string) : (string * string) list =
        let isOfficial =
            match Uri.TryCreate(baseUrl, UriKind.Absolute) with
            | true, u -> u.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("anthropic.com", StringComparison.OrdinalIgnoreCase)
            | _ -> false
        let auth = if isOfficial then ("x-api-key", key) else ("Authorization", "Bearer " + key)
        [ auth; ("anthropic-version", "2023-06-01") ]

    // ---- providers (each implements the Mind port) ----

    let openAi (model: string) (baseUrl: string) (key: string) (blobs: Blobs) : Mind =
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
            }

    let anthropic (model: string) (baseUrl: string) (key: string) (blobs: Blobs) : Mind =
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
            }

    /// A deterministic, no-network mind for when no key is configured. Honestly flags it's the stub and echoes
    /// what she heard; never pretends to think.
    let stub: Mind =
        fun prompt ->
            let last =
                (sectionParts prompt "Recent" |> Format.partsText).Split('\n')
                |> Array.filter (fun l -> l <> "")
                |> Array.tryLast
                |> Option.defaultValue ""
            let reply =
                if last = "" then "(no mind configured — I'm the stub; set a provider key to let me think)"
                else "(stub mind, not really thinking) I heard: " + last
            Task.FromResult { express = [ Says { text = reply } ]; calls = []; writes = [] }

    let private defaultBaseUrl =
        function
        | "openai" -> "https://api.openai.com/v1"
        | "anthropic" -> "https://api.anthropic.com"
        | _ -> ""

    /// Build the Mind for the active provider; fall back to the stub if no key is set. `blobs` is threaded to the
    /// live providers so perceived images render natively; the stub ignores it.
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

/// The `Embedder` port: a MULTIMODAL embeddings endpoint. The whole multipart cue is sent as ONE input (a
/// `content` array of text + image blocks) so the model returns ONE combined vector — text and images land in
/// the same fixed-dim space, comparable by cosine. Best-effort: any failure yields `None`, so recall degrades
/// to recency + importance, never crashing.
module EmbedderAdapter =

    // Tight timeout: the embed runs inside the single-writer commit, so a hung endpoint must not stall the loop
    // — it times out → None → recall degrades.
    let private http = new HttpClient(Timeout = TimeSpan.FromSeconds 15.0)

    /// Parse an embeddings body `{ "data": [ { "embedding": [floats] } ] }`; off-spec/empty → `None`.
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

    /// One part → an embeddings content block (boxed, serialized by runtime type). Empty text and an unfetchable
    /// image are DROPPED (`None`) — unlike the Mind blocks' `[image unavailable]` marker, here a placeholder
    /// would pollute the embedding vector with spurious "unavailable" semantics.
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

    /// An embedder against `baseUrl`/embeddings. `key` is optional (Bearer when present, omitted for keyless
    /// local). Empty content (an open idle cue, or all parts dropped) → `None` without a call.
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
                        // ONE multimodal input (parts nested under `content`) → ONE combined vector. A flat
                        // `input` array would be batch-interpreted by some endpoints (a vector per part), and we
                        // take only data[0] — silently dropping the image. (Field names are provider-tunable.)
                        req.Content <- new StringContent(Json.serialize {| model = model; inputs = [| {| content = input |} |] |}, Encoding.UTF8, "application/json")
                        let! resp = http.SendAsync req
                        let! body = resp.Content.ReadAsStringAsync()
                        return if resp.IsSuccessStatusCode then parseEmbedding body else None
                with _ ->
                    return None // unreachable / timeout / malformed → degrade, never crash the write or recall
            }

    /// No embedder configured → recall degrades to recency + importance (writes store no vector).
    let none: Embedder = fun _ -> Task.FromResult None

    /// Build the embedder from the optional config profile. The key is optional (keyless local models work);
    /// a configured endpoint that requires a key but has none will 401 and recall degrades honestly.
    let fromConfig (blobs: Blobs) (cfg: ProviderConfig option) : Embedder =
        match cfg with
        | None -> none
        | Some p -> openAi p.model (p.baseUrl |> Option.defaultValue "https://api.openai.com/v1") (Config.resolveKey p) blobs
