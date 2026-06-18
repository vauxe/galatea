namespace Galatea.Runtime

open System
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core

/// Cognition adapters behind the `Mind` port (`Prompt -> Task<Reflection>`). Raw HTTP (provider-neutral,
/// works with any base_url incl. OpenAI/Anthropic-compatible gateways). The model produces a small,
/// model-friendly JSON ("wire") object which is mapped to the internal `Reflection`; plain text falls back
/// to a single `Says`, so a non-conforming reply still becomes honest speech, never a crash.
module MindAdapter =

    let private http = new HttpClient(Timeout = TimeSpan.FromSeconds 120.0)
    let private recallK = 8
    let private maxTokens = 2048

    let private instruction =
        "Reply with ONLY one JSON object (no prose around it) of this exact shape:\n"
        + "{\"say\": \"<what you say to them, or null>\", "
        + "\"stance\": \"present|boundaried|withdrawn|ending, or null\", "
        + "\"tools\": [{\"tool\": \"name\", \"args\": \"string\"}], "
        + "\"remember\": [{\"scope\": \"self|relationship\", \"kind\": \"observation|insight|commitment\", \"content\": \"...\"}], "
        + "\"seek\": [\"a memory cue\"]}\n"
        + "Use [] for empty lists and null for absent fields. Put your spoken reply in \"say\"."

    // ---- wire → Reflection ----

    // Tolerant property access: `TryGetProperty` THROWS on a non-object element, so every read goes through
    // this — a well-formed-but-wrong-shape reply (e.g. an off-spec gateway sending `{"choices":["oops"]}`)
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

    let private parseStance =
        function
        | "present" -> Some Present
        | "boundaried" -> Some Boundaried
        | "withdrawn" -> Some Withdrawn
        | "ending" -> Some Ending
        | _ -> None

    let private parseScope =
        function
        | "relationship" -> Relationship
        | _ -> Self // never Constitution — the model can't write the immutable spine via a reply (D9)

    let private parseKind =
        function
        | "insight" -> Insight
        | "commitment" -> Commitment
        | _ -> Observation

    /// Map the model's reply to a Reflection. Tolerant at every level: null/empty → nothing to express;
    /// a non-wire (plain-text) reply → honest speech; malformed elements are skipped, never fatal — so a
    /// non-conforming reply is never fabricated into action and never crashes the being.
    let parseReflection (raw: string) : Reflection =
        let raw = if isNull raw then "" else raw
        let empty = { express = []; calls = []; writes = []; seeks = [] }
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
                let stance =
                    match parseStance (strProp root "stance" "") with
                    | Some s -> [ Stance s ]
                    | None -> []
                let calls =
                    objs "tools"
                    |> List.map (fun t -> { tool = ToolRef(strProp t "tool" ""); args = Args(strProp t "args" "") })
                    |> List.filter (fun c -> let (ToolRef n) = c.tool in n <> "")
                let writes =
                    objs "remember"
                    |> List.map (fun r ->
                        { scope = parseScope (strProp r "scope" "self")
                          kind = parseKind (strProp r "kind" "observation")
                          content = strProp r "content" "" })
                    |> List.filter (fun w -> w.content <> "")
                let seeks =
                    arrProp root "seek"
                    |> List.choose (fun x ->
                        if x.ValueKind = JsonValueKind.String then
                            match x.GetString() with
                            | "" -> None
                            | s -> Some { cue = s; k = recallK }
                        else
                            None)
                let express = say @ stance
                if List.isEmpty express && List.isEmpty calls && List.isEmpty writes && List.isEmpty seeks then fallback ()
                else { express = express; calls = calls; writes = writes; seeks = seeks }
            with _ ->
                fallback ()

    // ---- prompt rendering ----

    let private section (p: Prompt) (label: string) =
        p.sections |> List.tryFind (fun s -> s.label = label) |> Option.map (fun s -> s.content) |> Option.defaultValue ""

    /// (system, user): the stable frame + the JSON instruction as system; the recent transcript as the turn.
    let renderPrompt (p: Prompt) : string * string =
        let frame =
            [ section p "Constitution"; section p "Self"; section p "Relationship"; section p "Directives"; section p "Recalled"; section p "Tools" ]
            |> List.filter (fun s -> s <> "")
            |> String.concat "\n\n"
        let system = (if frame = "" then "" else frame + "\n\n") + instruction
        let user =
            match section p "Recent" with
            | "" -> "(the conversation is just beginning — greet them)"
            | r -> r
        system, user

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

    // ---- provider response decoding (pure, so the "missing content → honest fallback" path is testable) ----
    // Well-formed-but-absent content → "" (→ parseReflection's empty/fallback); malformed JSON throws here and
    // surfaces to the loop as Faulted → honest inability — never a fabricated reply, never a hang.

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

    /// Anthropic auth headers, chosen by host: the official API authenticates with `x-api-key`; gateways that
    /// re-serve the messages API (e.g. Volcano Ark) authenticate with a Bearer token. Selecting per-endpoint
    /// means we never send two credentials at once, which the official API rejects (a 401).
    let anthropicAuth (baseUrl: string) (key: string) : (string * string) list =
        let isOfficial =
            match Uri.TryCreate(baseUrl, UriKind.Absolute) with
            | true, u -> u.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("anthropic.com", StringComparison.OrdinalIgnoreCase)
            | _ -> false
        let auth = if isOfficial then ("x-api-key", key) else ("Authorization", "Bearer " + key)
        [ auth; ("anthropic-version", "2023-06-01") ]

    // ---- providers (each implements the Mind port) ----

    let openAi (model: string) (baseUrl: string) (key: string) : Mind =
        fun prompt ->
            task {
                let system, user = renderPrompt prompt
                let body =
                    Json.serialize
                        {| model = model
                           max_tokens = maxTokens
                           messages = [| {| role = "system"; content = system |}; {| role = "user"; content = user |} |] |}
                let! txt = postJson (baseUrl.TrimEnd('/') + "/chat/completions") [ "Authorization", "Bearer " + key ] body
                return parseReflection (extractOpenAi txt)
            }

    let anthropic (model: string) (baseUrl: string) (key: string) : Mind =
        fun prompt ->
            task {
                let system, user = renderPrompt prompt
                let body =
                    Json.serialize
                        {| model = model
                           max_tokens = maxTokens
                           system = system
                           messages = [| {| role = "user"; content = user |} |] |}
                let! txt = postJson (baseUrl.TrimEnd('/') + "/v1/messages") (anthropicAuth baseUrl key) body
                return parseReflection (extractAnthropic txt)
            }

    /// A deterministic, no-network mind for when no key is configured — so `dotnet run` still wakes her.
    /// She honestly flags she's the stub and echoes what she heard; never pretends to think.
    let stub: Mind =
        fun prompt ->
            let last =
                (section prompt "Recent").Split('\n')
                |> Array.filter (fun l -> l <> "")
                |> Array.tryLast
                |> Option.defaultValue ""
            let reply =
                if last = "" then "(no mind configured — I'm the stub; set a provider key to let me think)"
                else "(stub mind, not really thinking) I heard: " + last
            Task.FromResult { express = [ Says { text = reply } ]; calls = []; writes = []; seeks = [] }

    let private defaultBaseUrl =
        function
        | "openai" -> "https://api.openai.com/v1"
        | "anthropic" -> "https://api.anthropic.com"
        | _ -> ""

    /// Build the Mind for the active provider; fall back to the stub if no key is set in the environment.
    let fromConfig (cfg: MindConfig) : Mind =
        match Config.activeProvider cfg with
        | None -> stub
        | Some p ->
            match Config.resolveKey p with
            | None -> stub
            | Some key ->
                let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrl cfg.active)
                match cfg.active with
                | "openai" -> openAi p.model baseUrl key
                | "anthropic" -> anthropic p.model baseUrl key
                | _ -> stub
