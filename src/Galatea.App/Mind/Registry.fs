namespace Galatea.App

open System
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core

module MindRegistry =

    open MindCommon

    type ProviderKind =
        | OpenAiChatKind
        | OpenAiResponsesKind
        | AnthropicKind

    let private parseKind =
        function
        | "openai" -> Some OpenAiChatKind
        | "openai-responses" -> Some OpenAiResponsesKind
        | "anthropic" -> Some AnthropicKind
        | _ -> None

    let kindName =
        function
        | OpenAiChatKind -> "openai"
        | OpenAiResponsesKind -> "openai-responses"
        | AnthropicKind -> "anthropic"

    let providerKind (profileName: string) (p: ProviderConfig) : ProviderKind option =
        p.kind |> Option.defaultValue profileName |> parseKind

    let activeKind (cfg: MindConfig) : ProviderKind option =
        Config.activeProvider cfg |> Option.bind (providerKind cfg.active)

    let activeKindName (cfg: MindConfig) : string option =
        activeKind cfg |> Option.map kindName

    let isRecognized (cfg: MindConfig) : bool =
        activeKind cfg |> Option.isSome

    let defaultBaseUrl =
        function
        | "openai" | "openai-responses" -> "https://api.openai.com/v1"
        | "anthropic" -> "https://api.anthropic.com"
        | _ -> ""

    let defaultBaseUrlForKind (kind: ProviderKind) : string =
        defaultBaseUrl (kindName kind)

    let private hasRequiredProviderShape (kind: ProviderKind option) (p: ProviderConfig) =
        p.contextWindow.IsSome
        && match kind with
           | Some AnthropicKind -> p.maxTokens.IsSome
           | Some OpenAiChatKind | Some OpenAiResponsesKind -> true
           | None -> false

    let discoverModel (kindOrLegacyName: string) (baseUrl: string) (key: string) (model: string) : Task<int option * int option> =
        task {
            try
                let trimmed = baseUrl.TrimEnd('/')
                let target =
                    match parseKind kindOrLegacyName with
                    | Some AnthropicKind -> Some(trimmed + "/v1/models/" + Uri.EscapeDataString model, Anthropic.anthropicAuth baseUrl key)
                    | Some OpenAiChatKind | Some OpenAiResponsesKind -> Some(trimmed + "/models/" + Uri.EscapeDataString model, [ "Authorization", "Bearer " + key ])
                    | None -> None
                match target with
                | None -> return (None, None)
                | Some(url, headers) ->
                    use req = new HttpRequestMessage(HttpMethod.Get, url)
                    for (k, v) in headers do req.Headers.TryAddWithoutValidation(k, v) |> ignore
                    use cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                    let! resp = http.SendAsync(req, cts.Token)
                    if not resp.IsSuccessStatusCode then return (None, None)
                    else
                        let! body = resp.Content.ReadAsStringAsync()
                        use doc = JsonDocument.Parse body
                        let root = doc.RootElement
                        let intField (name: string) =
                            match root.TryGetProperty name with
                            | true, v when v.ValueKind = JsonValueKind.Number -> (match v.TryGetInt32() with true, n -> Some n | _ -> None)
                            | _ -> None
                        return (intField "max_input_tokens", intField "max_tokens")
            with _ -> return (None, None)
        }

    type MindResolution =
        { effectiveCfg: MindConfig
          contextTarget: int option
          known: bool
          keyed: bool
          activeKindName: string option
          effMaxTokens: int option
          canThink: bool }

    let resolve (cfg: MindConfig) : MindResolution =
        let activeProviderKind = activeKind cfg
        let known = Option.isSome activeProviderKind
        let keyed = Config.activeProvider cfg |> Option.bind Config.resolveKey |> Option.isSome
        let effectiveCfg, contextTarget =
            if known && keyed then
                match Config.activeProvider cfg with
                | Some p ->
                    let key = Config.resolveKey p |> Option.defaultValue ""
                    let kindName = activeProviderKind |> Option.map kindName |> Option.defaultValue cfg.active
                    let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrl kindName)
                    let discIn, discOut =
                        if hasRequiredProviderShape activeProviderKind p then (None, None)
                        else (discoverModel kindName baseUrl key p.model).Result
                    let cw =
                        p.contextWindow
                        |> Option.orElse (discIn |> Option.map (fun w -> w - w / 20))
                        |> Option.filter (fun w -> w >= 1000)
                    let mt = p.maxTokens |> Option.orElse discOut
                    ({ cfg with providers = Map.add cfg.active { p with contextWindow = cw; maxTokens = mt } cfg.providers }, cw)
                | None -> (cfg, None)
            else
                (cfg, None)
        let kindName = activeKindName effectiveCfg
        let effMaxTokens = Config.activeProvider effectiveCfg |> Option.bind (fun p -> p.maxTokens)
        let canThink = known && keyed && Option.isSome contextTarget && (kindName <> Some "anthropic" || Option.isSome effMaxTokens)
        { effectiveCfg = effectiveCfg
          contextTarget = contextTarget
          known = known
          keyed = keyed
          activeKindName = kindName
          effMaxTokens = effMaxTokens
          canThink = canThink }

    let stub: Mind =
        { think =
            fun prompt _ct ->
                let last =
                    prompt.recent
                    |> List.tryFindBack (fun t -> match t.role with User _ -> true | _ -> false)
                    |> Option.map (fun t -> textOf t.content)
                    |> Option.defaultValue ""
                let say =
                    if last = "" then "(no mind configured — I'm the stub; set a provider key to let me think)"
                    else "(stub mind, not really thinking) I heard: " + last
                Task.FromResult { say = say; calls = []; reasoning = None } }

    let internal fromResolvedConfig (blobs: Blobs) (stream: string -> unit) (reportUsage: string -> unit) (cfg: MindConfig) : Mind =
        match Config.activeProvider cfg with
        | Some p when Option.isSome (Config.resolveKey p) ->
            match providerKind cfg.active p with
            | Some kind ->
                let key () = Config.resolveKey p |> Option.defaultValue ""
                let baseUrl = p.baseUrl |> Option.defaultValue (defaultBaseUrlForKind kind)
                match kind with
                | OpenAiChatKind -> OpenAiChat.create p.model baseUrl key blobs p.maxTokens stream reportUsage
                | OpenAiResponsesKind -> OpenAiResponses.create p.model baseUrl key blobs p.maxTokens p.reasoningEffort stream reportUsage
                | AnthropicKind ->
                    match p.maxTokens with
                    | Some mt -> Anthropic.create p.model baseUrl key blobs mt p.reasoningEffort stream reportUsage
                    | None -> stub
            | None -> stub
        | _ -> stub

    let fromConfig (blobs: Blobs) (stream: string -> unit) (reportUsage: string -> unit) (cfg: MindConfig) : Mind =
        let resolved = resolve cfg
        if resolved.canThink then
            fromResolvedConfig blobs stream reportUsage resolved.effectiveCfg
        else
            stub
