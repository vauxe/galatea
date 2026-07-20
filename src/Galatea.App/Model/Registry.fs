namespace Galatea.App

open System
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module ModelRegistry =

    open ModelCommon

    // Where a ChatGPT-subscription provider's credential lives. `authFile` overrides the default
    // ~/.codex/auth.json (honoring $CODEX_HOME). The owner creates this file with `codex login`; Galatea reads it and
    // atomically persists token rotations returned by the credential authority.
    let private codexAuthPath (p: ProviderConfig) : string =
        match p.authFile with
        | Some path -> path
        | None -> CodexAuth.defaultAuthPath ()

    // Is the active provider's credential resolvable? The env keyEnv for keyed kinds; a readable ChatGPT session
    // (auth.json) for the subscription kind. An explicit selection without it rejects startup.
    let private authAvailable (p: ProviderConfig) : bool =
        match p.kind with
        | OpenAiChatGptKind
        | OpenAiChatGptLiteKind -> CodexAuth.available (codexAuthPath p)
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
        | OpenAiChatGptKind
        | OpenAiChatGptLiteKind -> OpenAiResponses.chatGptBaseUrl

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

    // App-owned transport lifetime. Runtime continues to consume the smaller ModelClient contract.
    type ModelSession(model: ModelClient, close: unit -> unit) =
        let mutable disposed = 0

        member _.Model = model

        interface IDisposable with
            member _.Dispose() =
                if Threading.Interlocked.Exchange(&disposed, 1) = 0 then
                    close ()

    // Config validated the effective owner configuration once at the parse boundary (profile membership,
    // contextWindow, per-kind fields). Resolution adds only what parsing cannot see: whether the selected
    // credential is resolvable in this environment right now.
    let resolve (cfg: ModelConfig) : ModelResolution =
        let provider = Config.activeProvider cfg
        let kindName = activeKindName cfg

        let readiness =
            match provider with
            | None -> NoProviderSelected
            | Some configured when authAvailable configured -> ProviderReady
            | Some configured ->
                let why =
                    if configured.kind = OpenAiChatGptKind || configured.kind = OpenAiChatGptLiteKind then
                        "no ChatGPT session found — run `codex login` (or set authFile)"
                    else
                        "its key environment variable is unset"

                ProviderUnavailable(
                    sprintf "provider '%s' is configured but %s" (providerLabel cfg.active kindName) why
                )

        { contextTarget = provider |> Option.bind _.contextWindow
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

    let authorizeSession (revision: AuthorityRevision) (session: ModelSession) =
        new ModelSession(authorize revision session.Model, fun () -> (session :> IDisposable).Dispose())

    // Capture provider authority once, then create transport-local clients. Spawned instances must not share a
    // ChatGPT response-id/turn-state chain, while all sessions remain bound to the same authenticated principal.
    let sessionFactoryFromResolvedConfig
        (maxResponseBytes: int)
        (maxCallDuration: TimeSpan)
        (blobs: BlobStore)
        (reportUsage: string -> unit)
        (cfg: ModelConfig)
        : unit -> ModelSession =
        match Config.activeProvider cfg with
        | Some p ->
            let kind = p.kind

            let configuredBaseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrl kind)

            let requireKey () =
                Config.resolveKey p
                |> Option.defaultWith (fun () -> invalidOp "active provider credential became unavailable")

            let statelessSessionFactory model () = new ModelSession(model, ignore)

            match kind with
            | OpenAiChatKind ->
                let key = requireKey ()

                OpenAiChat.create
                    p.model
                    configuredBaseUrl
                    key
                    maxResponseBytes
                    blobs
                    p.maxTokens
                    p.reasoningEffort
                    reportUsage
                |> statelessSessionFactory
            | OpenAiResponsesKind ->
                let key = requireKey ()

                OpenAiResponses.create
                    p.model
                    configuredBaseUrl
                    key
                    maxResponseBytes
                    blobs
                    p.maxTokens
                    p.reasoningEffort
                    reportUsage
                |> statelessSessionFactory
            | AnthropicKind ->
                match p.maxTokens with
                | Some mt ->
                    let key = requireKey ()

                    Anthropic.create
                        p.model
                        configuredBaseUrl
                        key
                        maxResponseBytes
                        blobs
                        mt
                        p.reasoningEffort
                        reportUsage
                    |> statelessSessionFactory
                | None -> invalidOp "active anthropic provider has no maxTokens"
            | OpenAiChatGptKind
            | OpenAiChatGptLiteKind ->
                // No API key: authenticate from the owner's `codex login` session (~/.codex/auth.json). A 401 may
                // refresh the rejected request's captured bearer, but always surfaces without model redispatch. The
                // ChatGPT target shares Responses request semantics but owns its lean Codex stream decoder and fields.
                // maxTokens is forced to None; absent reasoningEffort leaves the selected model's provider default.
                match CodexAuth.createSource maxResponseBytes (codexAuthPath p) "galatea" with
                | Some src ->
                    fun () ->
                        let session = src.newSession ()

                        let model, close =
                            if kind = OpenAiChatGptLiteKind then
                                OpenAiResponses.createChatGptLiteSession
                                    p.model
                                    maxResponseBytes
                                    maxCallDuration
                                    session
                                    blobs
                                    p.reasoningEffort
                                    reportUsage
                            else
                                OpenAiResponses.createChatGptSession
                                    p.model
                                    maxResponseBytes
                                    maxCallDuration
                                    session
                                    blobs
                                    p.reasoningEffort
                                    reportUsage

                        new ModelSession(model, close)
                | None -> invalidOp "active ChatGPT subscription credential became unavailable during startup"
        | None -> invalidOp "active provider profile is missing"
