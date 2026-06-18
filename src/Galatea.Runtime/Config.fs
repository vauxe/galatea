namespace Galatea.Runtime

open System
open System.IO
open System.Text.Json

/// One cognition provider's settings. The key is NEVER stored here — only the *name* of the environment
/// variable to read it from at runtime (`keyEnv`), so no secret lives in any tracked or watched file.
type ProviderConfig =
    { model: string
      baseUrl: string option // None = the provider's default endpoint
      keyEnv: string }

/// The mind configuration: a set of named provider profiles, with exactly one `active` at a time.
type MindConfig =
    { active: string
      providers: Map<string, ProviderConfig> }

module Config =

    /// Parse a mind config from JSON text (hand-parsed so null baseUrl → None cleanly).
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

    /// The active provider profile (None if `active` names no configured provider).
    let activeProvider (cfg: MindConfig) : ProviderConfig option = Map.tryFind cfg.active cfg.providers

    /// Resolve a provider's key from its environment variable (None if unset/blank) — the only place the
    /// secret is read, and only at runtime.
    let resolveKey (p: ProviderConfig) : string option =
        match Environment.GetEnvironmentVariable p.keyEnv with
        | null -> None
        | "" -> None
        | k -> Some k
