namespace Galatea.App

open System
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core

module ModelRegistry =

    open ModelCommon

    type ProviderKind =
        | OpenAiChatKind
        | OpenAiResponsesKind
        | AnthropicKind
        | OpenAiChatGptKind // OpenAI Responses over a ChatGPT subscription (Sign in with ChatGPT), not an API key

    let private parseKind =
        function
        | "openai" -> Some OpenAiChatKind
        | "openai-responses" -> Some OpenAiResponsesKind
        | "anthropic" -> Some AnthropicKind
        | "openai-chatgpt" -> Some OpenAiChatGptKind
        | _ -> None

    let kindName =
        function
        | OpenAiChatKind -> "openai"
        | OpenAiResponsesKind -> "openai-responses"
        | AnthropicKind -> "anthropic"
        | OpenAiChatGptKind -> "openai-chatgpt"

    let providerKind (p: ProviderConfig) : ProviderKind option = parseKind p.kind

    // Where a provider's ChatGPT-subscription credential lives (openai-chatgpt only). `authFile` overrides the default
    // ~/.codex/auth.json (honoring $CODEX_HOME). The owner creates this file with `codex login`; Galatea only reads it.
    let private codexAuthPath (p: ProviderConfig) : string =
        match p.authFile with
        | Some f when f <> "" -> f
        | _ -> CodexAuth.defaultAuthPath ()

    // Is the active provider's credential resolvable? The env keyEnv for keyed kinds; a readable ChatGPT session
    // (auth.json) for the subscription kind. Gates stub-vs-provider exactly like a present key.
    let private authAvailable (p: ProviderConfig) : bool =
        match parseKind p.kind with
        | Some OpenAiChatGptKind -> CodexAuth.available (codexAuthPath p)
        | _ -> Config.resolveKey p |> Option.isSome

    let activeKind (cfg: ModelConfig) : ProviderKind option =
        Config.activeProvider cfg |> Option.bind providerKind

    let activeKindName (cfg: ModelConfig) : string option = activeKind cfg |> Option.map kindName

    let isRecognized (cfg: ModelConfig) : bool = activeKind cfg |> Option.isSome

    // Human label for the active provider: "profile (kind)" when the profile name differs from its wire kind, the bare
    // kind name when they match, or the profile name when the kind is unrecognized. One definition, so the boot log,
    // the `status` label, and the stub-reason text can never phrase the same provider differently.
    let providerLabel (activeName: string) (kindName: string option) : string =
        match kindName with
        | Some kind when kind <> activeName -> sprintf "%s (%s)" activeName kind
        | Some kind -> kind
        | None -> activeName

    let defaultBaseUrl =
        function
        | "openai"
        | "openai-responses" -> "https://api.openai.com/v1"
        | "anthropic" -> "https://api.anthropic.com"
        | "openai-chatgpt" -> "https://chatgpt.com/backend-api/codex"
        | _ -> ""

    let defaultBaseUrlForKind (kind: ProviderKind) : string = defaultBaseUrl (kindName kind)

    let private hasRequiredProviderShape (kind: ProviderKind option) (p: ProviderConfig) =
        p.contextWindow.IsSome
        && match kind with
           | Some AnthropicKind -> p.maxTokens.IsSome
           | Some OpenAiChatKind
           | Some OpenAiResponsesKind
           | Some OpenAiChatGptKind -> true
           | None -> false

    let discoverModel (kind: string) (baseUrl: string) (key: string) (model: string) : Task<int option * int option> =
        task {
            try
                let trimmed = baseUrl.TrimEnd('/')

                let target =
                    match parseKind kind with
                    | Some AnthropicKind ->
                        Some(trimmed + "/v1/models/" + Uri.EscapeDataString model, Anthropic.anthropicAuth baseUrl key)
                    | Some OpenAiChatKind
                    | Some OpenAiResponsesKind ->
                        Some(trimmed + "/models/" + Uri.EscapeDataString model, [ "Authorization", "Bearer " + key ])
                    | Some OpenAiChatGptKind -> None // the ChatGPT backend serves no models endpoint — contextWindow must be configured
                    | None -> None

                match target with
                | None -> return (None, None)
                | Some(url, headers) ->
                    use req = new HttpRequestMessage(HttpMethod.Get, url)

                    for (k, v) in headers do
                        req.Headers.TryAddWithoutValidation(k, v) |> ignore

                    use cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                    let! resp = http.SendAsync(req, cts.Token)

                    if not resp.IsSuccessStatusCode then
                        return (None, None)
                    else
                        let! body = resp.Content.ReadAsStringAsync()
                        use doc = JsonDocument.Parse body
                        let root = doc.RootElement

                        let intField (name: string) =
                            match root.TryGetProperty name with
                            | true, v when v.ValueKind = JsonValueKind.Number ->
                                (match v.TryGetInt32() with
                                 | true, n -> Some n
                                 | _ -> None)
                            | _ -> None

                        return (intField "max_input_tokens", intField "max_tokens")
            with _ ->
                return (None, None)
        }

    type ModelResolution =
        { effectiveCfg: ModelConfig
          contextTarget: int option
          known: bool
          keyed: bool
          activeKindName: string option
          effMaxTokens: int option
          stubReason: string option // None iff the provider is usable; otherwise the human-facing reason the stub runs
          canUseProvider: bool }

    let resolve (cfg: ModelConfig) : ModelResolution =
        let activeProviderKind = activeKind cfg
        let known = Option.isSome activeProviderKind

        let keyed =
            Config.activeProvider cfg
            |> Option.map authAvailable
            |> Option.defaultValue false

        let effectiveCfg, contextTarget =
            if known && keyed then
                match Config.activeProvider cfg with
                | Some p ->
                    let key = Config.resolveKey p |> Option.defaultValue ""

                    let kindName =
                        activeProviderKind |> Option.map kindName |> Option.defaultValue cfg.active

                    let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrl kindName)

                    let discIn, discOut =
                        if hasRequiredProviderShape activeProviderKind p then
                            (None, None)
                        else
                            (discoverModel kindName baseUrl key p.model).Result

                    let cw =
                        p.contextWindow
                        |> Option.orElse (discIn |> Option.map (fun w -> w - w / 20))
                        |> Option.filter (fun w -> w >= 1000)

                    let mt = p.maxTokens |> Option.orElse discOut

                    ({ cfg with
                        providers =
                            Map.add
                                cfg.active
                                { p with
                                    contextWindow = cw
                                    maxTokens = mt }
                                cfg.providers },
                     cw)
                | None -> (cfg, None)
            else
                (cfg, None)

        let kindName = activeKindName effectiveCfg

        let effMaxTokens =
            Config.activeProvider effectiveCfg |> Option.bind (fun p -> p.maxTokens)

        // The ONE stub-vs-provider decision, computed together with the reason it was made, so the boot log, the
        // `status` model label, and the adapter selection can never disagree. A provider is usable iff it is
        // credentialed, recognized, and has a known context window, plus — for Anthropic, whose API requires it — an
        // output cap. `stubReason = None` is exactly that conjunction; each branch names why the stub runs instead.
        let label = providerLabel effectiveCfg.active kindName

        let modelName =
            Config.activeProvider effectiveCfg
            |> Option.map (fun p -> p.model)
            |> Option.defaultValue "?"

        let stubReason =
            if not keyed then
                // the subscription kind has no key env var — its credential is the codex login session, so point there.
                let why =
                    if kindName = Some "openai-chatgpt" then
                        "no ChatGPT session found — run `codex login` (or set authFile)"
                    else
                        "its key env var is unset"

                Some(sprintf "provider '%s' is configured but %s" label why)
            elif not known then
                Some(
                    sprintf
                        "provider '%s' is configured with a key but is not a recognized provider"
                        effectiveCfg.active
                )
            elif Option.isNone contextTarget then
                Some(
                    sprintf
                        "could not determine the context window for model '%s' on provider '%s' — its models endpoint did not report one; set contextWindow in your config to use the provider"
                        modelName
                        label
                )
            elif kindName = Some "anthropic" && Option.isNone effMaxTokens then
                Some(
                    sprintf
                        "could not determine the output cap (maxTokens) for model '%s' on provider 'anthropic' — the models endpoint did not report one; set maxTokens in your config to use the provider"
                        modelName
                )
            else
                None

        { effectiveCfg = effectiveCfg
          contextTarget = contextTarget
          known = known
          keyed = keyed
          activeKindName = kindName
          effMaxTokens = effMaxTokens
          stubReason = stubReason
          canUseProvider = Option.isNone stubReason }

    let stub: Model =
        { respond =
            fun prompt _ct ->
                let last =
                    prompt.recent
                    |> List.tryFindBack (fun t ->
                        match t.role with
                        | User _ -> true
                        | _ -> false)
                    |> Option.map (fun t -> textOf t.content)
                    |> Option.defaultValue ""

                let text =
                    if last = "" then
                        "(no model configured — stub model active; configure a provider key for real model calls)"
                    else
                        "(stub model) last input: " + last

                Task.FromResult
                    { text = text
                      toolCalls = []
                      reasoning = None } }

    let internal fromResolvedConfig
        (blobs: BlobStore)
        (stream: string -> unit)
        (reportUsage: string -> unit)
        (cfg: ModelConfig)
        : Model =
        match Config.activeProvider cfg with
        | Some p when authAvailable p ->
            match providerKind p with
            | Some kind ->
                let key () =
                    Config.resolveKey p |> Option.defaultValue ""

                let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrlForKind kind)

                match kind with
                | OpenAiChatKind -> OpenAiChat.create p.model baseUrl key blobs p.maxTokens stream reportUsage
                | OpenAiResponsesKind ->
                    OpenAiResponses.create p.model baseUrl key blobs p.maxTokens p.reasoningEffort stream reportUsage
                | AnthropicKind ->
                    match p.maxTokens with
                    | Some mt -> Anthropic.create p.model baseUrl key blobs mt p.reasoningEffort stream reportUsage
                    | None -> stub
                | OpenAiChatGptKind ->
                    // No API key: authenticate from the owner's `codex login` session (~/.codex/auth.json), refreshing as
                    // needed (src.onUnauthorized recovers a 401). Same Responses wire as OpenAiResponses, pointed at the
                    // ChatGPT Codex backend. maxTokens is forced to None (no `max_output_tokens` cap on the wire). Reasoning
                    // defaults to the HIGHEST effort ("xhigh") unless the owner set one — these are reasoning models.
                    match CodexAuth.createSource (codexAuthPath p) "galatea" with
                    | Some src ->
                        let effort = p.reasoningEffort |> Option.orElse (Some "xhigh")

                        OpenAiResponses.createWithAuth
                            "openai-chatgpt"
                            p.model
                            baseUrl
                            src.headers
                            src.bindingKey
                            src.sessionId
                            src.onUnauthorized
                            blobs
                            None
                            effort
                            stream
                            reportUsage
                    | None -> stub
            | None -> stub
        | _ -> stub

    let fromConfig
        (blobs: BlobStore)
        (stream: string -> unit)
        (reportUsage: string -> unit)
        (cfg: ModelConfig)
        : Model =
        let resolved = resolve cfg

        if resolved.canUseProvider then
            fromResolvedConfig blobs stream reportUsage resolved.effectiveCfg
        else
            stub
