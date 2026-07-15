namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module ModelRegistry =

    open ModelCommon

    // Where a provider's ChatGPT-subscription credential lives (openai-chatgpt only). `authFile` overrides the default
    // ~/.codex/auth.json (honoring $CODEX_HOME). The owner creates this file with `codex login`; Galatea only reads it.
    let private codexAuthPath (p: ProviderConfig) : string =
        match p.authFile with
        | Some path -> path
        | None -> CodexAuth.defaultAuthPath ()

    // Is the active provider's credential resolvable? The env keyEnv for keyed kinds; a readable ChatGPT session
    // (auth.json) for the subscription kind. An explicit selection without it rejects startup.
    let private authAvailable (p: ProviderConfig) : bool =
        match p.kind with
        | OpenAiChatGptKind -> CodexAuth.available (codexAuthPath p)
        | _ -> Config.resolveKey p |> Option.isSome

    let activeKind (cfg: ModelConfig) : ProviderKind option =
        Config.activeProvider cfg |> Option.map _.kind

    let activeKindName (cfg: ModelConfig) : string option =
        activeKind cfg |> Option.map ProviderKind.name

    // Human label for the active provider: "profile (kind)" when the profile name differs from its wire kind, or the
    // bare kind when they match. One definition keeps the boot log and status label consistent.
    let providerLabel (activeName: string option) (kindName: string option) : string =
        match activeName, kindName with
        | Some active, Some kind when kind <> active -> sprintf "%s (%s)" active kind
        | _, Some kind -> kind
        | Some active, None -> active
        | None, None -> "stub"

    let defaultBaseUrl: ProviderKind -> string =
        function
        | OpenAiChatKind
        | OpenAiResponsesKind -> "https://api.openai.com/v1"
        | AnthropicKind -> "https://api.anthropic.com"
        | OpenAiChatGptKind -> "https://chatgpt.com/backend-api/codex"

    type ModelReadiness =
        | NoProviderSelected
        | ProviderReady
        | ProviderUnavailable of string

    type ModelResolution =
        { contextTarget: int option
          activeKindName: string option
          readiness: ModelReadiness }

        member this.readinessError =
            match this.readiness with
            | ProviderUnavailable error -> Some error
            | NoProviderSelected
            | ProviderReady -> None

        member this.canUseProvider = this.readiness = ProviderReady

    let resolve (cfg: ModelConfig) : ModelResolution =
        let provider = Config.activeProvider cfg

        let contextTarget =
            provider |> Option.bind _.contextWindow |> Option.filter (fun w -> w >= 1000)

        let kindName = activeKindName cfg
        let label = providerLabel cfg.active kindName

        let modelName = provider |> Option.map _.model |> Option.defaultValue "?"

        let readinessError =
            match cfg.active with
            | None -> None
            | Some activeName when provider.IsNone ->
                Some(sprintf "active provider profile '%s' is not configured" activeName)
            | Some _ when Option.isNone contextTarget ->
                Some(
                    sprintf
                        "no valid contextWindow is configured for model '%s' on provider '%s' — set contextWindow to at least 1000 to use the provider"
                        modelName
                        label
                )
            | Some _ when
                (provider |> Option.exists (fun configured -> configured.kind = AnthropicKind))
                && (provider |> Option.bind _.maxTokens |> Option.isNone)
                ->
                Some(
                    sprintf
                        "no maxTokens is configured for model '%s' on provider 'anthropic' — set maxTokens to use the provider"
                        modelName
                )
            | Some _ when provider |> Option.exists (authAvailable >> not) ->
                let why =
                    if
                        provider
                        |> Option.exists (fun configured -> configured.kind = OpenAiChatGptKind)
                    then
                        "no ChatGPT session found — run `codex login` (or set authFile)"
                    else
                        "its key environment variable is unset"

                Some(sprintf "provider '%s' is configured but %s" label why)
            | Some _ -> None

        let readiness =
            match cfg.active, readinessError with
            | None, None -> NoProviderSelected
            | Some _, None -> ProviderReady
            | _, Some error -> ProviderUnavailable error

        { contextTarget = contextTarget
          activeKindName = kindName
          readiness = readiness }

    let stub: ModelClient =
        { binding =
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
                        "(no model configured — stub model active; select a ready provider for real model calls)"
                    else
                        "(stub model) last input: " + last

                Task.FromResult(ModelResponse.textOnly text None) }

    let authorize (revision: AuthorityRevision) (model: ModelClient) : ModelClient =
        { model with
            binding =
                { model.binding with
                    authorityRevision = revision } }

    let fromResolvedConfig
        (maxResponseBytes: int)
        (blobs: BlobStore)
        (reportUsage: string -> unit)
        (cfg: ModelConfig)
        : ModelClient =
        match Config.activeProvider cfg with
        | Some p ->
            let kind = p.kind
            let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrl kind)

            let requireKey () =
                Config.resolveKey p
                |> Option.defaultWith (fun () -> invalidOp "active provider credential became unavailable")

            match kind with
            | OpenAiChatKind ->
                OpenAiChat.create p.model baseUrl (requireKey ()) maxResponseBytes blobs p.maxTokens reportUsage
            | OpenAiResponsesKind ->
                OpenAiResponses.create
                    p.model
                    baseUrl
                    (requireKey ())
                    maxResponseBytes
                    blobs
                    p.maxTokens
                    p.reasoningEffort
                    reportUsage
            | AnthropicKind ->
                match p.maxTokens with
                | Some mt ->
                    Anthropic.create
                        p.model
                        baseUrl
                        (requireKey ())
                        maxResponseBytes
                        blobs
                        mt
                        p.reasoningEffort
                        reportUsage
                | None -> invalidOp "active anthropic provider has no maxTokens"
            | OpenAiChatGptKind ->
                // No API key: authenticate from the owner's `codex login` session (~/.codex/auth.json), refreshing as
                // needed. A 401 prepares fresh credentials but is surfaced so Runtime owns any later redispatch. Same
                // Responses wire as OpenAiResponses, pointed at the
                // ChatGPT Codex backend. maxTokens is forced to None (no `max_output_tokens` cap on the wire). Reasoning
                // defaults to the HIGHEST effort ("xhigh") unless the owner set one — these are reasoning models.
                match CodexAuth.createSource maxResponseBytes (codexAuthPath p) "galatea" with
                | Some src ->
                    let effort = p.reasoningEffort |> Option.orElse (Some "xhigh")

                    OpenAiResponses.createWithAuth
                        "openai-chatgpt"
                        p.model
                        baseUrl
                        maxResponseBytes
                        src.headers
                        src.bindingKey
                        src.sessionId
                        src.onUnauthorized
                        blobs
                        None
                        effort
                        reportUsage
                | None -> invalidOp "active openai-chatgpt credential became unavailable during startup"
        | None -> invalidOp "active provider profile is missing"
