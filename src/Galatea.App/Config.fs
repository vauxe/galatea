namespace Galatea.App

open System
open System.IO
open System.Text.Json

// One cognition provider's settings. The key is NEVER stored here — only the name of the env var to read it
// from at runtime (keyEnv), so no secret lives in any tracked file.
type ProviderConfig =
    { model: string
      baseUrl: string option // None = the provider's default endpoint
      keyEnv: string }

// The mind configuration: a set of named provider profiles, with exactly one `active` at a time.
type MindConfig =
    { active: string
      providers: Map<string, ProviderConfig> }

module Config =

    // Parse a mind config from JSON text (hand-parsed so null baseUrl → None cleanly).
    let parse (json: string) : MindConfig =
        use doc = JsonDocument.Parse json
        let mind = doc.RootElement.GetProperty "mind"
        let active = mind.GetProperty("active").GetString()
        let mutable providers = Map.empty
        for p in mind.GetProperty("providers").EnumerateObject() do
            let v = p.Value
            let baseUrl =
                match v.TryGetProperty "baseUrl" with
                | true, b when b.ValueKind <> JsonValueKind.Null -> Some(b.GetString())
                | _ -> None
            providers <-
                Map.add
                    p.Name
                    { model = v.GetProperty("model").GetString()
                      baseUrl = baseUrl
                      keyEnv = v.GetProperty("keyEnv").GetString() }
                    providers
        { active = active; providers = providers }

    let load (path: string) : MindConfig = parse (File.ReadAllText path)

    // The optional embedder profile — same shape as a mind provider. None when no `embedder` block is present
    // (recall then degrades to recency + importance). The key may be absent for a keyless local model.
    let parseEmbedder (json: string) : ProviderConfig option =
        use doc = JsonDocument.Parse json
        match doc.RootElement.TryGetProperty "embedder" with
        | true, e when e.ValueKind = JsonValueKind.Object ->
            let baseUrl =
                match e.TryGetProperty "baseUrl" with
                | true, b when b.ValueKind <> JsonValueKind.Null -> Some(b.GetString())
                | _ -> None
            Some
                { model = e.GetProperty("model").GetString()
                  baseUrl = baseUrl
                  keyEnv = e.GetProperty("keyEnv").GetString() }
        | _ -> None

    let loadEmbedder (path: string) : ProviderConfig option = parseEmbedder (File.ReadAllText path)

    // The active provider profile (None if `active` names no configured provider).
    let activeProvider (cfg: MindConfig) : ProviderConfig option = Map.tryFind cfg.active cfg.providers

    // Resolve a provider's key from its env var (None if unset/blank) — the only place the secret is read.
    let resolveKey (p: ProviderConfig) : string option =
        match Environment.GetEnvironmentVariable p.keyEnv with
        | null -> None
        | "" -> None
        | k -> Some k

    // The compute-pacing interval (ms between Think dispatches): slows her own-time cognition, never forbids it.
    // Optional; default 0 = unthrottled interactive replies. Read from a top-level `paceMs` number if present.
    let parsePaceMs (json: string) : int64 =
        try
            use doc = JsonDocument.Parse json
            match doc.RootElement.TryGetProperty "paceMs" with
            | true, v when v.ValueKind = JsonValueKind.Number -> v.GetInt64()
            | _ -> 0L
        with _ -> 0L

    let loadPaceMs (path: string) : int64 = parsePaceMs (File.ReadAllText path)
