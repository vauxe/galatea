namespace Galatea.App

open System
open System.IO
open System.Text.Json
open System.Text.Json.Nodes

// One model provider's settings. The key is NEVER stored here — only the name of the env var to read it
// from at runtime (keyEnv), so no secret lives in any tracked file.
type ProviderConfig =
    { kind: string // Required native wire dialect. Provider entry names are only names; they never select the wire dialect.
      model: string
      baseUrl: string option // None = the provider's default endpoint
      keyEnv: string
      maxTokens: int option // owner-provisioned output cap. The runtime never GUESSES a limit: OpenAI omits the field when
      // None (the server enforces the model's own max); Anthropic REQUIRES it, so when None it is
      // DISCOVERED from the models endpoint (max_tokens), and only if discovery also fails does the
      // provider fall to the stub model (like a missing key).
      reasoningEffort: string option // OpenAI Responses AND Anthropic: owner-provisioned reasoning effort
      // ("low"/"medium"/"high"/"xhigh"/"max" — model-dependent). Set → the request enables reasoning at
      // that effort and captures the model's reasoning (replayed verbatim across a tool-use continuation,
      // which the API requires). None → reasoning is not requested (the runtime never guesses a model's
      // support). A resource knob, never a disposition; needs a model that supports the chosen effort.
      contextWindow: int option // owner-provisioned TARGET for input tokens per model call. When None it is DISCOVERED from the
      // models endpoint (Anthropic max_input_tokens, minus a margin; OpenAI reports none, so there
      // it must be set or the provider falls to the stub). The attention char budget is CALIBRATED
      // toward the target using the provider's RETURNED token usage (cc-style; no local tokenizer) —
      // the runtime fills toward it and compacts near it. The runtime never guesses, it reads or asks.
      authFile: string option } // openai-chatgpt kind ONLY: override for the codex auth.json path (default ~/.codex/auth.json,
// honoring $CODEX_HOME). That file is the owner's `codex login` (Sign in with ChatGPT) session;
// it is READ, never written by config. Ignored by every keyEnv-based kind.

// The model configuration: a set of named provider entries, with exactly one `active` at a time.
type ModelConfig =
    { active: string
      providers: Map<string, ProviderConfig> }

// One owner-provisioned external tool access entry, as plain config data. The ToolAccess value is built from this in ExternalTools
// (which is compiled after ToolAccess.fs, where ToolAccess lives). The store is never exposed through this path
// (validated where the ToolAccess is built). Default: no tools — the runtime instance reaches nothing until provisioned.
type ToolAccessConfig =
    { kind: string // "fs" | "run" | "mcp"
      reads: string list // directories the tool may read
      writes: string list // directories the tool may write
      timeoutSec: float
      command: string // mcp stdio only: the server command to spawn
      commandArgs: string list // mcp stdio only: its arguments
      url: string // MCP Streamable HTTP only: trusted endpoint to mount
      prefix: string // mcp: the namespace for its tools ("<prefix>.<tool>")
      shell: string // run only: the shell to execute the command with ("" = platform default — $SHELL/bash on Unix, COMSPEC/cmd on Windows)
      shellArgs: string list // run only: the shell's flags before the command ([] = platform default — ["-lc"] on Unix, ["/c"] on Windows)
      unconfined: bool } // run only: explicit opt-in to UNCONFINED execution (no OS sandbox yet). Default false → run is NOT registered

module Config =

    // The owner-edited config is JSONC: tolerate // and /* */ comments and trailing commas (the .NET / VS Code norm —
    // appsettings.json, tsconfig.json, devcontainer.json). This leniency is ONLY for the human-authored config; machine
    // data (the ledger, blobs, the MCP wire) is parsed strictly elsewhere, where a stray comment would be corruption.
    let private jsoncOptions =
        JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

    let private parseConfig (json: string) : JsonDocument = JsonDocument.Parse(json, jsoncOptions)

    // Parse a model config (hand-parsed so null baseUrl → None). TOLERANT, like its sibling parsers: malformed JSON, a
    // missing model/active, or a provider lacking model/keyEnv degrades to the empty (stub) config, never throws — a bad
    // config costs the model CONFIG, never the loop's startup.
    let parse (json: string) : ModelConfig =
        let empty = { active = ""; providers = Map.empty }

        try
            use doc = parseConfig json

            match doc.RootElement.TryGetProperty "model" with
            | true, model ->
                let active =
                    match model.TryGetProperty "active" with
                    | true, a when a.ValueKind = JsonValueKind.String -> a.GetString()
                    | _ -> ""

                let mutable providers = Map.empty

                match model.TryGetProperty "providers" with
                | true, ps when ps.ValueKind = JsonValueKind.Object ->
                    for p in ps.EnumerateObject() do
                        if p.Value.ValueKind = JsonValueKind.Object then // a non-object entry is skipped, not fatal (else TryGetProperty throws and loses the WHOLE config) — mirrors parseTools
                            let v = p.Value

                            let str (name: string) =
                                match v.TryGetProperty name with
                                | true, x when x.ValueKind = JsonValueKind.String -> Some(x.GetString())
                                | _ -> None

                            let baseUrl =
                                match v.TryGetProperty "baseUrl" with
                                | true, b when b.ValueKind = JsonValueKind.String -> Some(b.GetString())
                                | _ -> None
                            // tolerant of a float-written number (e.g. 8000.0) and out-of-int-range: an integer parses
                            // directly, else a finite non-negative double in int range is truncated (so a config typo like
                            // "maxTokens": 8000.0 is NOT silently dropped, which for Anthropic would demote it to the stub).
                            let num (name: string) =
                                match v.TryGetProperty name with
                                | true, n when n.ValueKind = JsonValueKind.Number ->
                                    match n.TryGetInt32() with
                                    | true, x -> Some x
                                    | _ ->
                                        match n.TryGetDouble() with
                                        | true, d when
                                            System.Double.IsFinite d && d >= 0.0 && d <= float System.Int32.MaxValue
                                            ->
                                            Some(int d)
                                        | _ -> None
                                | _ -> None

                            match str "kind", str "model" with
                            // keyEnv is OPTIONAL: the openai-chatgpt kind authenticates from ~/.codex/auth.json (Sign in with
                            // ChatGPT) and carries no keyEnv; a key-requiring kind left without a resolvable key simply falls to
                            // the stub downstream (same end state as before, now with a clearer "key unset" message). kind+model
                            // remain required — a provider missing either is skipped, never fatal.
                            | Some kind, Some model ->
                                providers <-
                                    Map.add
                                        p.Name
                                        { kind = kind
                                          model = model
                                          baseUrl = baseUrl
                                          keyEnv = (str "keyEnv" |> Option.defaultValue "")
                                          maxTokens = num "maxTokens"
                                          reasoningEffort = str "reasoningEffort"
                                          contextWindow = num "contextWindow"
                                          authFile = str "authFile" }
                                        providers
                            | _ -> ()
                | _ -> ()

                { active = active
                  providers = providers }
            | _ -> empty
        with _ ->
            empty

    // Read a config file tolerantly: an unreadable / vanished / locked file degrades to "" (→ the parsers' defaults),
    // so a read error (past Program's File.Exists guard) costs the model CONFIG, never the loop's startup.
    let private readOrEmpty (path: string) =
        try
            File.ReadAllText path
        with _ ->
            ""

    let load (path: string) : ModelConfig = parse (readOrEmpty path)

    // ---- the layered config stack: merge JSONC layers (later overrides earlier) into one JSON the parsers above
    // consume. cc's mergeWith shape (verified in cc-src): objects DEEP-MERGE, arrays CONCAT then dedup-by-value,
    // scalars (and any type mismatch) take the LATER layer. A blank or unparseable layer is SKIPPED — tolerant, like
    // every parser here, so a bad override costs that one layer, never the whole stack. The result is plain JSON
    // (comments / trailing commas gone), re-parsed strictly by the field parsers; the merge never inspects meaning.
    let private nodeDocOptions =
        JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

    // dedup key for an array element: its JSON text (so duplicate scalars AND TEXTUALLY-identical objects collapse —
    // two objects with the same keys in a DIFFERENT order are kept as distinct, which is fine for the field-ordered
    // tool access entries here). A JSON null element is its own stable key.
    let private elemKey (n: JsonNode) =
        if isNull n then "null" else n.ToJsonString()

    // a detached copy (DeepClone leaves the source parented in its own layer); null (JSON null) stays null.
    let private clone (n: JsonNode) : JsonNode =
        if isNull n then null else n.DeepClone()

    // Force the whole parsed tree to materialize (System.Text.Json parses lazily, so a duplicate key surfaces only
    // when its object's dictionary is first built). Walking every object/array here makes a malformed layer throw
    // BEFORE it is merged into the accumulator, so a dup-key layer is skipped CLEANLY (root never half-applied).
    let rec private realize (n: JsonNode) =
        match n with
        | :? JsonObject as o ->
            for kv in o do
                realize kv.Value
        | :? JsonArray as a ->
            for e in a do
                realize e
        | _ -> ()

    let rec private mergeInto (target: JsonObject) (source: JsonObject) =
        for kv in source do
            let key = kv.Key
            let sv = kv.Value
            let mutable existing: JsonNode = null

            if target.TryGetPropertyValue(key, &existing) then
                match existing, sv with
                | (:? JsonObject as tObj), (:? JsonObject as sObj) -> mergeInto tObj sObj // recurse: deep-merge objects
                | (:? JsonArray as tArr), (:? JsonArray as sArr) ->
                    // concat both, then keep the first occurrence of each distinct value (cc's uniq over the concatenation)
                    let merged = JsonArray()
                    let seen = System.Collections.Generic.HashSet<string>()

                    let addAll (arr: JsonArray) =
                        for e in arr do
                            if seen.Add(elemKey e) then
                                merged.Add(clone e)

                    addAll tArr
                    addAll sArr
                    target[key] <- merged
                | _ -> target[key] <- clone sv // scalar / type-mismatch: the later layer wins
            else
                target[key] <- clone sv // a key the earlier layers didn't have

    // Merge the stack of JSONC layer TEXTS (earliest first; later overrides earlier) into one JSON string. A
    // non-object root layer contributes no keys (skipped). Empty stack → "{}" (the parsers' defaults).
    let mergeLayers (layers: string list) : string =
        let root = JsonObject()

        for layer in layers do
            if not (String.IsNullOrWhiteSpace layer) then
                try
                    match JsonNode.Parse(layer, documentOptions = nodeDocOptions) with
                    | :? JsonObject as obj ->
                        realize obj // surface any duplicate-key error HERE — before root is touched, so the merge stays atomic per layer
                        mergeInto root obj
                    | _ -> () // a top-level array / scalar can't contribute named keys to the config object
                with _ ->
                    () // an unparseable / duplicate-key layer is skipped whole, never fatal — symmetric with every parser here

        root.ToJsonString()

    // Read each path tolerantly (a missing / unreadable file → "" → skipped) and merge them as a stack.
    let mergeFiles (paths: string list) : string =
        mergeLayers (paths |> List.map readOrEmpty)

    // Note: a top-level `embedder` JSON block is tolerated but ignored — the embedding stack was retired; recall is
    // now an exact-match (keyword / id / time) reader over the memory and the ledger, never a relevance ranking.

    // The active provider entry (None if `active` names no configured provider).
    let activeProvider (cfg: ModelConfig) : ProviderConfig option = Map.tryFind cfg.active cfg.providers

    // Resolve a provider's key from its env var (None if unset/blank) — the only place the secret is read.
    let resolveKey (p: ProviderConfig) : string option =
        match Environment.GetEnvironmentVariable p.keyEnv with
        | null -> None
        | "" -> None
        | k -> Some k

    // The compute-pacing interval (ms between model steps): slows scheduled wake model calls, never forbids them.
    // Optional; default 0 = unthrottled interactive replies. Read from a top-level `paceMs` number if present.
    let parsePaceMs (json: string) : int64 =
        try
            use doc = parseConfig json

            match doc.RootElement.TryGetProperty "paceMs" with
            | true, v when v.ValueKind = JsonValueKind.Number -> v.GetInt64()
            | _ -> 0L
        with _ ->
            0L

    let loadPaceMs (path: string) : int64 = parsePaceMs (readOrEmpty path)

    // The MCP per-call eviction deadline (seconds): how long the client waits for a mounted server's tool result before
    // evicting the call (transport hygiene — an unresponsive server must not orphan a pending entry forever). DISTINCT
    // from the model-call timeout: a mounted tool may be a sub-agent (claude / codex) that legitimately runs for
    // minutes. Optional top-level `mcpTimeoutSec`; default 600. A non-positive value falls back to the default.
    let parseMcpTimeoutSec (json: string) : float =
        try
            use doc = parseConfig json

            match doc.RootElement.TryGetProperty "mcpTimeoutSec" with
            | true, v when v.ValueKind = JsonValueKind.Number ->
                // Must be finite and clamped: TimeSpan.FromSeconds throws on Infinity/NaN and CancelAfter rejects
                // > ~24.8 days, so an out-of-range value would crash startup or silently break every mount. 24h is far
                // above any real agent task. (JSON parses an over-range literal like 1e400 to Infinity, not an error.)
                let d = v.GetDouble()

                if System.Double.IsFinite d && d > 0.0 then
                    min d 86400.0
                else
                    600.0
            | _ -> 600.0
        with _ ->
            600.0

    let loadMcpTimeoutSec (path: string) : float = parseMcpTimeoutSec (readOrEmpty path)

    // An optional top-level `skills` directory holding the procedure-documents (one file each). "" = none.
    let parseSkillsDir (json: string) : string =
        try
            use doc = parseConfig json

            match doc.RootElement.TryGetProperty "skills" with
            | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
            | _ -> ""
        with _ ->
            ""

    let loadSkillsDir (path: string) : string = parseSkillsDir (readOrEmpty path)

    // The owner-provisioned external tool access entries (top-level `tools` array). Each entry's fields are the
    // `ToolAccessConfig` record below (kind, reads?, writes?, timeout?, command?, args?, url?, prefix?, shell?,
    // shellArgs?, and the load-bearing `unconfined` that gates `run`). Absent/malformed → []; a non-object or kind-less entry
    // is dropped — never crashes the loop's startup, so a bad config line costs one tool, not the whole run.
    let parseTools (json: string) : ToolAccessConfig list =
        try
            use doc = parseConfig json

            match doc.RootElement.TryGetProperty "tools" with
            | true, arr when arr.ValueKind = JsonValueKind.Array ->
                [ for t in arr.EnumerateArray() do
                      if t.ValueKind = JsonValueKind.Object then
                          let strList (name: string) =
                              match t.TryGetProperty name with
                              | true, v when v.ValueKind = JsonValueKind.Array ->
                                  [ for e in v.EnumerateArray() do
                                        if e.ValueKind = JsonValueKind.String then
                                            yield e.GetString() ]
                              | _ -> []

                          let str (name: string) dflt =
                              match t.TryGetProperty name with
                              | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                              | _ -> dflt

                          let num (name: string) dflt =
                              match t.TryGetProperty name with
                              | true, v when v.ValueKind = JsonValueKind.Number -> v.GetDouble()
                              | _ -> dflt

                          let boolField (name: string) dflt =
                              match t.TryGetProperty name with
                              | true, v when v.ValueKind = JsonValueKind.True -> true
                              | true, v when v.ValueKind = JsonValueKind.False -> false
                              | _ -> dflt

                          yield
                              { kind = str "kind" ""
                                reads = strList "reads"
                                writes = strList "writes"
                                // a non-positive timeout would make CancellationTokenSource throw / cancel instantly; a
                                // non-finite or > ~24.8-day value would overflow TimeSpan.FromSeconds / CancelAfter. Treat
                                // anything outside (0, 24h] as invalid and fall back to the default.
                                timeoutSec =
                                  (let t = num "timeout" 30.0 in

                                   if System.Double.IsFinite t && t > 0.0 then
                                       min t 86400.0
                                   else
                                       30.0)
                                command = str "command" ""
                                commandArgs = strList "args"
                                url = str "url" ""
                                prefix = str "prefix" ""
                                shell = str "shell" ""
                                shellArgs = strList "shellArgs"
                                unconfined = boolField "unconfined" false } ]
                |> List.filter (fun g -> g.kind <> "")
            | _ -> []
        with _ ->
            []

    let loadTools (path: string) : ToolAccessConfig list = parseTools (readOrEmpty path)

// The on-disk layout (docs/layout-and-config.md): a model-agnostic ROLE addressed by name under the XDG config home, and a
// per-(role, project) STORE under the XDG state home. Pure path derivation (env + cwd in, paths out) — no I/O, so the
// caller decides what exists. Uses XDG_CONFIG_HOME / XDG_STATE_HOME, else the conventional ~/.config and
// ~/.local/state. Path separators are platform-native (Path.Combine).
module Layout =

    let private home () =
        Environment.GetFolderPath Environment.SpecialFolder.UserProfile

    // Expand a leading "~" (the only shell-ism a config value is likely to carry — Environment doesn't do it).
    let expandHome (p: string) : string =
        if p = "~" then
            home ()
        elif
            p.StartsWith("~/", StringComparison.Ordinal)
            || p.StartsWith("~" + string Path.DirectorySeparatorChar, StringComparison.Ordinal)
        then
            Path.Combine(home (), p.Substring 2)
        else
            p

    // An XDG base: the env var if set, else <home>/<fallback> (the XDG-default relative path).
    let private xdgBase (var: string) (fallback: string) =
        match Environment.GetEnvironmentVariable var with
        | null
        | "" -> Path.Combine(home (), fallback)
        | v -> v

    let configHome () =
        Path.Combine(xdgBase "XDG_CONFIG_HOME" ".config", "galatea")

    let stateHome () =
        Path.Combine(xdgBase "XDG_STATE_HOME" (Path.Combine(".local", "state")), "galatea")

    let configFile () =
        Path.Combine(configHome (), "config.json")

    let configLocalFile () =
        Path.Combine(configHome (), "config.local.json")

    let rolesDir () = Path.Combine(configHome (), "roles")

    // A role argument is a bare NAME (a role under <configHome>/roles/) unless it looks like a PATH — it contains a
    // separator, or starts with "~" / "." (a literal directory, used verbatim). A name keeps the layout flat and
    // addressable; a path is the escape hatch (a role kept anywhere). Forward-slash counts as a separator on every
    // platform (the config is hand-written and a user may type "/" on Windows).
    let looksLikePath (s: string) =
        s.Contains(string Path.DirectorySeparatorChar)
        || s.Contains "/"
        || s.StartsWith("~", StringComparison.Ordinal)
        || s.StartsWith(".", StringComparison.Ordinal)

    // An absolute project path → one safe directory token: separators and the Windows drive colon become '-' (cc's
    // scheme, e.g. /Users/x/proj → -Users-x-proj). Lossy like cc's: two paths differing ONLY in separator-vs-dash
    // (/a/b-c vs /a/b/c) collide on one token. That is astronomically unlikely for real project paths, and matches
    // the reference implementation, so it is accepted rather than hashed.
    let sanitizeProject (projectDir: string) : string =
        Path.GetFullPath projectDir
        |> String.map (fun c -> if c = '/' || c = '\\' || c = ':' then '-' else c)

    // Resolve a role argument to (name, dir): a path → (its leaf, the literal dir); a name → (the name,
    // <configHome>/roles/<name>). The NAME is what keys the store, so two projects under the same role share one role
    // but get distinct stores.
    let roleNameAndDir (roleArg: string) : string * string =
        if looksLikePath roleArg then
            let dir = Path.GetFullPath(expandHome roleArg)
            let leaf = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, '/'))
            // a degenerate path (e.g. "/") has no leaf — fall back to a sanitized token of the whole dir so the role
            // name (which keys the store) is never empty
            ((if leaf = "" then sanitizeProject dir else leaf), dir)
        else
            (roleArg, Path.Combine(rolesDir (), roleArg))

    // The convention-derived store for a (roleName, projectDir): <stateHome>/<roleName>/<sanitized-project>. Re-running
    // the same role in the same project lands on the same store (continuity); another project is another instance; the same
    // store opened twice is refused by the single-writer lock.
    let derivedStore (roleName: string) (projectDir: string) : string =
        Path.Combine(stateHome (), roleName, sanitizeProject projectDir)
