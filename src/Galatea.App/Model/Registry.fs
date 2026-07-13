namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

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

        let effectiveCfg = cfg

        let contextTarget =
            Config.activeProvider cfg
            |> Option.bind (fun p -> p.contextWindow)
            |> Option.filter (fun w -> w >= 1000)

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
                        "no valid contextWindow is configured for model '%s' on provider '%s' — set contextWindow to at least 1000 to use the provider"
                        modelName
                        label
                )
            elif kindName = Some "anthropic" && Option.isNone effMaxTokens then
                Some(
                    sprintf
                        "no maxTokens is configured for model '%s' on provider 'anthropic' — set maxTokens to use the provider"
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

    let stub: ModelClient =
        { binding =
            fun () ->
                { identity = ModelIdentity "stub"
                  provider = "stub"
                  endpoint = "local"
                  credentialPrincipal = "none"
                  authorityRevision = AuthorityRevision "unbound" }
          respond =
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

                Task.FromResult(ModelResponse.textOnly text None) }

    let authorize (revision: AuthorityRevision) (model: ModelClient) : ModelClient =
        { model with
            binding =
                fun () ->
                    { model.binding () with
                        authorityRevision = revision } }

    let internal fromResolvedConfig
        (blobs: BlobStore)
        (stream: string -> unit)
        (reportUsage: string -> unit)
        (cfg: ModelConfig)
        : ModelClient =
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
                    // needed. A 401 prepares fresh credentials but is surfaced so Runtime owns any later redispatch. Same
                    // Responses wire as OpenAiResponses, pointed at the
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
        : ModelClient =
        let resolved = resolve cfg

        if resolved.canUseProvider then
            fromResolvedConfig blobs stream reportUsage resolved.effectiveCfg
        else
            stub
