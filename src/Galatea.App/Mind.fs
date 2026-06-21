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

    // WIRE PROTOCOL ONLY. This string describes the reply's JSON shape and nothing else. It must NEVER carry a
    // disposition, tone, role, affect, or goal ("be helpful", "you are an assistant", "be warm", …): personality
    // is never in code — it emerges. This is the single easiest place for such a leak; guard it here.
    let private instruction =
        "Reply with ONLY one JSON object (no prose around it) of this exact shape:\n"
        + "{\"say\": \"<what you say to them, or null>\", "
        + "\"continue\": <true to keep thinking now — e.g. to use a tool's result — else false to rest>, "
        + "\"end\": <true ONLY if you are choosing to end yourself — final and irreversible; else false>, "
        + "\"tools\": [{\"tool\": \"name\", \"args\": <a string or a JSON object, as the tool's description says>}], "
        + "\"remember\": [{\"content\": \"...\", \"images\": [\"image 1\"]}], "
        + "\"standing\": \"<your who-I-am-now, or null>\", "
        + "\"wake\": <seconds from now to rouse yourself again, or null>, "
        + "\"branches\": [\"<an angle to think through in parallel>\"], "
        + "\"retire\": [\"<memory id to let go of>\"]}\n"
        + "Use [] for empty lists, null/false for absent fields. Put your spoken reply in \"say\". Set \"continue\": true "
        + "when you call a tool and want to think again with its result. Memory ids are the [bracketed] tokens in read_self. "
        + "\"standing\" is your one reserved who-I-am-now entry, kept by name and always present to you: set it to revise that entry, null to leave it as is. "
        + "\"wake\" arms your own time: set it to a number of seconds to be roused again then (to return to something later), null for not. "
        + "\"branches\" thinks several angles in parallel, each blind to the others; their conclusions return to you to synthesize. Use [] for none. "
        + "read_self reads your own memory; pass optional filters {\"query\": keyword, \"id\": memory id, \"since\"/\"until\": epoch ms} to narrow it, or no args for all."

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

    // A JSON number (else None) — used for "wake" (seconds-from-now). A non-number, including a numeric string,
    // yields None, so a malformed reply never arms a stray occasion.
    let private numProp (el: JsonElement) (name: string) : double option =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Number -> (match v.TryGetDouble() with true, n -> Some n | _ -> None)
        | _ -> None

    // Map the model's reply to an Intent, tolerant at every level: null/empty → nothing; non-JSON → honest
    // speech; malformed elements skipped — never fabricated into action, never a crash. `images` resolves the
    // [image N] handles the prompt surfaced; an unknown handle is dropped (never a fabricated reference).
    // `now` is the moment the reply is processed — used only to resolve a relative "wake" (seconds-from-now) into the
    // absolute Instant the core carries. The pure core stays absolute; the relative wire form is resolved here.
    let parseIntentWith (images: Map<string, BlobRef>) (now: Instant) (raw: string) : Intent =
        let raw = if isNull raw then "" else raw
        let fallback () =
            if String.IsNullOrWhiteSpace raw then { express = []; calls = []; writes = []; branches = []; wake = None; after = Rest }
            else { express = [ raw.Trim() ]; calls = []; writes = []; branches = []; wake = None; after = Rest }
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
                        // memory holds only her grown self; her constitution is a seeded given she can't author.
                        if List.isEmpty content then None else Some(Write content))
                let retires =
                    arrProp root "retire"
                    |> List.choose (fun e -> if e.ValueKind = JsonValueKind.String && e.GetString() <> "" then Some(Retire(MemoryId(e.GetString()))) else None)
                // her standing self: a non-empty "standing" string supersedes her one reserved named entry; null/absent
                // → no standing write. Still just a memory edit she authors — her who-I-am-now, kept by name.
                let standing =
                    match strProp root "standing" "" with
                    | "" -> []
                    | text -> [ WriteStanding [ Text text ] ]
                // own-time: "wake" is seconds-from-now (non-negative) → an absolute Instant; null/absent/negative → no
                // arming. A non-finite or so-far-future-it-would-overflow delay arms NOTHING: silently inverting it
                // into an immediate (overflowed-negative) rouse would be a fabricated occasion, the opposite of honest.
                let wake =
                    match numProp root "wake" with
                    | Some secs when Double.IsFinite secs && secs >= 0.0 ->
                        let (Instant nowMs) = now
                        let ms = secs * 1000.0
                        // ms < 2^63 ⇒ (int64 ms) is in range and never saturates/wraps; THEN the headroom check is
                        // exact integer math (a float bound would round up by a ULP and re-admit the overflow).
                        if ms < 9223372036854775808.0 then
                            let msI = int64 ms
                            if msI <= Int64.MaxValue - nowMs then Some(Instant(nowMs + msI)) else None
                        else
                            None
                    | _ -> None
                // parallel cognition: each non-empty "branches" angle becomes a concurrent focused Think, joined and
                // synthesized. Empty/non-string entries are dropped (never a blank angle).
                let branches =
                    arrProp root "branches"
                    |> List.choose (fun e -> if e.ValueKind = JsonValueKind.String && not (String.IsNullOrWhiteSpace(e.GetString())) then Some(e.GetString()) else None)
                { express = express; calls = calls; writes = writes @ retires @ standing; branches = branches; wake = wake; after = after }
            with _ ->
                fallback ()

    // As parseIntentWith with no image handles and no clock — so it NEVER arms a wake (a relative "wake" can't be
    // resolved without a real now; arming against epoch 0 would fire instantly). Own-time goes only through the live
    // providers, which pass the real clock. For callers/tests that don't exercise "wake".
    let parseIntent (raw: string) : Intent =
        { parseIntentWith Map.empty (Instant 0L) raw with wake = None }

    // ---- prompt rendering (assemble's sections: Constitution + StandingSelf + Tools → system; Recent → user) ----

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

    // Her two standing givens — the constitution (the seeded given, her spine) and her standing self (grown,
    // self-authored, hers to revise) — kept as distinct blocks so the given/grown line stays visible to her, then
    // the tool catalog (if any) + the JSON wire instruction → the system string. Both givens are furnished
    // unconditionally. Media-bearing content rides the user message, so a remembered/perceived image is seen there.
    let renderSystem (p: Prompt) : string =
        let constitution = sectionParts p "Constitution" |> Format.partsText
        let standing = sectionParts p "StandingSelf" |> Format.partsText
        let tools = sectionParts p "Tools" |> Format.partsText
        (if constitution = "" then "" else "My constitution — the given I woke into, not rules imposed on me:\n" + constitution + "\n\n")
        + (if standing = "" then "" else "Who I am now — my own, and mine to revise:\n" + standing + "\n\n")
        + (if tools = "" then "" else "Tools available:\n" + tools + "\n\n")
        + instruction // the wire shape only — it carries no disposition; personality is never in code

    // The turn she answers, as multipart content: the recent transcript (native media), then — only on a branch —
    // the one angle to focus on. Empty text dropped, adjacent text merged.
    let renderUser (p: Prompt) : Part list =
        let recent =
            [ sectionParts p "Recent" ]
            |> List.filter (fun ps -> ps |> List.exists (function Text "" -> false | _ -> true))
            |> List.mapi (fun i ps -> if i > 0 then Text "\n\n" :: ps else ps)
            |> List.concat
        // a branch carries a Focus section: frame the one angle to think through, blind to her other parallel lines.
        let focus =
            match sectionParts p "Focus" |> Format.partsText with
            | "" -> []
            | angle ->
                [ Text(
                      "\n\nThink through ONE angle now, in parallel with your other lines of thought (you cannot see them, "
                      + "nor they this). Focus only on: " + angle + ". Give your conclusion in \"say\" — this is thinking, not acting." ) ]
        match mergeParts (recent @ focus) with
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

    let openAi (model: string) (baseUrl: string) (key: string) (blobs: Blobs) (clock: Clock) : Mind =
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
                    return parseIntentWith images (clock.now ()) (extractOpenAi txt)
                } }

    let anthropic (model: string) (baseUrl: string) (key: string) (blobs: Blobs) (clock: Clock) : Mind =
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
                    return parseIntentWith images (clock.now ()) (extractAnthropic txt)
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
                Task.FromResult { express = [ reply ]; calls = []; writes = []; branches = []; wake = None; after = Rest } }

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
