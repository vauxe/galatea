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
      maxTokens: int option // owner-provisioned output cap. OpenAI omits the field when None; Anthropic requires it.
      reasoningEffort: string option // OpenAI Responses AND Anthropic: owner-provisioned reasoning effort
      // ("low"/"medium"/"high"/"xhigh"/"max" — model-dependent). Set → the request enables reasoning at
      // that effort and captures the model's reasoning (replayed verbatim across a tool-use continuation,
      // which the API requires). None → reasoning is not requested (the runtime never guesses a model's
      // support). A resource knob, never a disposition; needs a model that supports the chosen effort.
      contextWindow: int option // owner-provisioned input-token limit per call. Required for an external provider: startup
      // performs no unrecorded metadata request and the runtime never guesses a model limit.
      authFile: string option } // openai-chatgpt kind ONLY: override for the codex auth.json path (default ~/.codex/auth.json,
// honoring $CODEX_HOME). That file is the owner's `codex login` (Sign in with ChatGPT) session;
// it is READ, never written by config. Ignored by every keyEnv-based kind.

// The model configuration: a set of named provider entries, with exactly one `active` at a time.
type ModelConfig =
    { active: string
      providers: Map<string, ProviderConfig> }

// Owner configuration describes adapter INTENT. Impossible states are excluded at the parse boundary: run-only fields
// cannot leak into MCP, an MCP entry has exactly one transport, and the one known unavailable kind remains explicit
// instead of being confused with an unknown spelling.
type RunToolAccess =
    { timeoutSec: float
      shell: string option // None = resolve the platform default before authority/provisioning
      shellArgs: string list // [] = resolve the platform default before authority/provisioning
      unconfined: bool } // explicit opt-in; false is a valid intent but produces no effective capability

type McpTransport =
    | McpStdio of command: string * args: string list
    | McpStreamableHttp of url: string

type McpToolAccess =
    { prefix: string option // None = the canonical "mcp" prefix
      transport: McpTransport }

type ToolAccessConfig =
    | Run of RunToolAccess
    | Mcp of McpToolAccess
    | UnavailableFs

// Only these normalized capabilities may feed authority identity or adapter provisioning. Environment-sensitive run
// defaults and the selected project's baseline directory are already resolved; disabled/unavailable intents are absent.
type ResolvedRunTool =
    { timeoutSec: float
      shellProgram: string
      shellArgs: string list
      workingDirectory: string }

type ResolvedMcpTool =
    { prefix: string
      transport: McpTransport }

type EffectiveToolCapability =
    | UnconfinedRun of ResolvedRunTool
    | McpCapability of ResolvedMcpTool

type ToolAccessResolution =
    { capabilities: EffectiveToolCapability list
      diagnostics: string list }

// The complete owner configuration after the layer stack has merged and crossed the validation boundary. Runtime
// wiring consumes this value instead of re-parsing the same JSON independently for providers, tools, and tunables.
type OwnerConfig =
    { model: ModelConfig
      tools: ToolAccessConfig list
      skillsDir: string
      mcpTimeoutSec: float }

module Config =

    let defaults: OwnerConfig =
        { model = { active = ""; providers = Map.empty }
          tools = []
          skillsDir = ""
          mcpTimeoutSec = 600.0 }

    // The owner-edited config is JSONC: tolerate // and /* */ comments and trailing commas (the .NET / VS Code norm —
    // appsettings.json, tsconfig.json, devcontainer.json). This leniency is ONLY for the human-authored config; machine
    // data (the ledger, blobs, the MCP wire) is parsed strictly elsewhere, where a stray comment would be corruption.
    let private jsoncOptions =
        JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

    let private parseConfig (json: string) : JsonDocument = JsonDocument.Parse(json, jsoncOptions)

    let private invalid (path: string) (expected: string) =
        raise (FormatException(sprintf "Invalid configuration field '%s': expected %s." path expected))

    let private requireKnownFields (path: string) (allowed: Set<string>) (value: JsonElement) =
        for property in value.EnumerateObject() do
            if not (Set.contains property.Name allowed) then
                invalid (path + "." + property.Name) "a recognized field"

    let private optionalString (path: string) (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> None
        | true, field when field.ValueKind = JsonValueKind.String -> Some(field.GetString())
        | _ -> invalid (path + "." + name) "a string"

    let private requiredString (path: string) (name: string) (value: JsonElement) =
        match optionalString path name value with
        | Some text when not (String.IsNullOrWhiteSpace text) -> text
        | _ -> invalid (path + "." + name) "a non-empty string"

    // Absence selects the documented default. A present value must be valid: normalizing an invalid override to None
    // could turn a finite OpenAI output cap into no cap at all.
    let private optionalPositiveInt (path: string) (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> None
        | true, field when field.ValueKind = JsonValueKind.Number ->
            match field.TryGetDouble() with
            | true, number when
                Double.IsFinite number
                && number >= 1.0
                && number <= float Int32.MaxValue
                && Math.Truncate number = number
                ->
                Some(int number)
            | _ -> invalid (path + "." + name) "a positive integer"
        | _ -> invalid (path + "." + name) "a positive integer"

    let private boundedPositiveSeconds (path: string) (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Number ->
            match value.TryGetDouble() with
            | true, seconds when Double.IsFinite seconds && seconds > 0.0 && seconds <= 86400.0 -> seconds
            | _ -> invalid path "a finite number in (0, 86400]"
        | _ -> invalid path "a finite number in (0, 86400]"

    let private parseModel (root: JsonElement) : ModelConfig =
        match root.TryGetProperty "model" with
        | false, _ -> defaults.model
        | true, model when model.ValueKind = JsonValueKind.Object ->
            requireKnownFields "model" (set [ "active"; "providers" ]) model
            let active = optionalString "model" "active" model |> Option.defaultValue ""

            let providers =
                match model.TryGetProperty "providers" with
                | false, _ -> Map.empty
                | true, values when values.ValueKind = JsonValueKind.Object ->
                    values.EnumerateObject()
                    |> Seq.map (fun provider ->
                        let path = "model.providers." + provider.Name

                        if provider.Value.ValueKind <> JsonValueKind.Object then
                            invalid path "an object"

                        let value = provider.Value

                        requireKnownFields
                            path
                            (set
                                [ "kind"
                                  "model"
                                  "baseUrl"
                                  "keyEnv"
                                  "maxTokens"
                                  "reasoningEffort"
                                  "contextWindow"
                                  "authFile" ])
                            value

                        let baseUrl =
                            match value.TryGetProperty "baseUrl" with
                            | false, _ -> None
                            | true, field when field.ValueKind = JsonValueKind.Null -> None
                            | true, field when field.ValueKind = JsonValueKind.String -> Some(field.GetString())
                            | _ -> invalid (path + ".baseUrl") "a string or null"

                        provider.Name,
                        { kind = requiredString path "kind" value
                          model = requiredString path "model" value
                          baseUrl = baseUrl
                          keyEnv = optionalString path "keyEnv" value |> Option.defaultValue ""
                          maxTokens = optionalPositiveInt path "maxTokens" value
                          reasoningEffort = optionalString path "reasoningEffort" value
                          contextWindow = optionalPositiveInt path "contextWindow" value
                          authFile = optionalString path "authFile" value })
                    |> Map.ofSeq
                | _ -> invalid "model.providers" "an object"

            { active = active
              providers = providers }
        | _ -> invalid "model" "an object"

    let private parseToolsFrom (root: JsonElement) : ToolAccessConfig list =
        match root.TryGetProperty "tools" with
        | false, _ -> []
        | true, tools when tools.ValueKind = JsonValueKind.Array ->
            [ for index, tool in tools.EnumerateArray() |> Seq.indexed do
                  let path = sprintf "tools[%d]" index

                  if tool.ValueKind <> JsonValueKind.Object then
                      invalid path "an object"

                  let stringList (name: string) =
                      match tool.TryGetProperty name with
                      | false, _ -> []
                      | true, values when values.ValueKind = JsonValueKind.Array ->
                          [ for itemIndex, item in values.EnumerateArray() |> Seq.indexed do
                                if item.ValueKind <> JsonValueKind.String then
                                    invalid (sprintf "%s.%s[%d]" path name itemIndex) "a string"

                                yield item.GetString() ]
                      | _ -> invalid (path + "." + name) "an array of strings"

                  let present (name: string) = tool.TryGetProperty name |> fst
                  let kind = requiredString path "kind" tool

                  yield
                      match kind with
                      | "run" ->
                          requireKnownFields path (set [ "kind"; "timeout"; "shell"; "shellArgs"; "unconfined" ]) tool

                          let timeout =
                              match tool.TryGetProperty "timeout" with
                              | false, _ -> 30.0
                              | true, value -> boundedPositiveSeconds (path + ".timeout") value

                          let shell =
                              match optionalString path "shell" tool with
                              | None -> None
                              | Some value when not (String.IsNullOrWhiteSpace value) -> Some value
                              | Some _ -> invalid (path + ".shell") "a non-empty string when present"

                          let unconfined =
                              match tool.TryGetProperty "unconfined" with
                              | false, _ -> false
                              | true, value when value.ValueKind = JsonValueKind.True -> true
                              | true, value when value.ValueKind = JsonValueKind.False -> false
                              | _ -> invalid (path + ".unconfined") "a boolean"

                          Run
                              { timeoutSec = timeout
                                shell = shell
                                shellArgs = stringList "shellArgs"
                                unconfined = unconfined }
                      | "mcp" ->
                          requireKnownFields path (set [ "kind"; "command"; "args"; "url"; "prefix" ]) tool

                          let prefix =
                              match optionalString path "prefix" tool with
                              | None -> None
                              | Some value when not (String.IsNullOrWhiteSpace value) -> Some value
                              | Some _ -> invalid (path + ".prefix") "a non-empty string when present"

                          let transport =
                              match present "command", present "url" with
                              | true, false -> McpStdio(requiredString path "command" tool, stringList "args")
                              | false, true ->
                                  if present "args" then
                                      invalid (path + ".args") "a field used only by an MCP command transport"

                                  McpStreamableHttp(requiredString path "url" tool)
                              | true, true -> invalid path "exactly one MCP transport: command or url"
                              | false, false -> invalid path "exactly one MCP transport: command or url"

                          Mcp
                              { prefix = prefix
                                transport = transport }
                      | "fs" ->
                          requireKnownFields path (set [ "kind" ]) tool
                          UnavailableFs
                      | _ -> invalid (path + ".kind") "one of: run, mcp, fs" ]
        | _ -> invalid "tools" "an array"

    let private parseOwner (json: string) : OwnerConfig =
        use document = parseConfig json
        let root = document.RootElement

        if root.ValueKind <> JsonValueKind.Object then
            invalid "$" "an object"

        requireKnownFields "$" (set [ "model"; "tools"; "skills"; "mcpTimeoutSec" ]) root

        let skillsDir = optionalString "$" "skills" root |> Option.defaultValue ""

        let mcpTimeoutSec =
            match root.TryGetProperty "mcpTimeoutSec" with
            | false, _ -> 600.0
            | true, value -> boundedPositiveSeconds "mcpTimeoutSec" value

        { model = parseModel root
          tools = parseToolsFrom root
          skillsDir = skillsDir
          mcpTimeoutSec = mcpTimeoutSec }

    // ---- the layered config stack: merge JSONC layers (later overrides earlier) into one JSON the parser above
    // consumes. Objects deep-merge; arrays, scalars, and type mismatches take the LATER layer. Missing files contribute
    // nothing. Any present invalid layer rejects the stack: silently dropping an override could preserve authority that
    // the owner meant to revoke. The result is plain JSON (comments / trailing commas gone); the merge inspects no
    // field meaning.
    let private nodeDocOptions =
        JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

    // a detached copy (DeepClone leaves the source parented in its own layer); null (JSON null) stays null.
    let private clone (n: JsonNode) : JsonNode =
        if isNull n then null else n.DeepClone()

    // Force the whole parsed tree to materialize (System.Text.Json parses lazily, so a duplicate key surfaces only
    // when its object's dictionary is first built). Walking every object/array here makes an invalid layer fail before
    // it can be merged into the accumulator.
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
                | _ -> target[key] <- clone sv // scalar / type-mismatch: the later layer wins
            else
                target[key] <- clone sv // a key the earlier layers didn't have

    // Merge a stack of present JSONC layer texts (earliest first; later overrides earlier). An empty stack is the empty
    // config. A present layer, including a blank one, must be a valid JSON object.
    let mergeLayers (layers: string list) : string =
        let root = JsonObject()

        for index, layer in List.indexed layers do
            let parsed =
                try
                    if String.IsNullOrWhiteSpace layer then
                        raise (JsonException "The configuration layer is blank.")

                    match JsonNode.Parse(layer, documentOptions = nodeDocOptions) with
                    | :? JsonObject as obj ->
                        realize obj
                        obj
                    | _ -> raise (JsonException "The configuration layer root must be an object.")
                with ex ->
                    raise (FormatException(sprintf "Invalid configuration layer %d." (index + 1), ex))

            mergeInto root parsed

        root.ToJsonString()

    // Missing files contribute no layer. A file that exists must be readable and valid; otherwise startup fails before
    // owner authority is derived from the merged configuration.
    let private readFiles (paths: string list) =
        let readLayer path =
            try
                Some(File.ReadAllText path)
            with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> None
            | ex -> raise (FormatException(sprintf "Could not read configuration file '%s'." path, ex))

        paths |> List.choose readLayer

    let mergeFiles (paths: string list) : string = paths |> readFiles |> mergeLayers

    // The runtime entry point: missing files are represented by None. Otherwise merge first, then cross one validation
    // boundary into the complete typed owner config. This avoids a separate File.Exists observation in the caller.
    let loadFiles (paths: string list) : OwnerConfig option =
        match readFiles paths with
        | [] -> None
        | layers -> layers |> mergeLayers |> parseOwner |> Some

    // Narrow projections remain for adapter tests and callers that need one part of an already self-contained JSON
    // value. Each uses the same strict parser, so no field has a second defaulting interpretation.
    let parse (json: string) : ModelConfig = (parseOwner json).model
    let parseTools (json: string) : ToolAccessConfig list = (parseOwner json).tools
    let parseSkillsDir (json: string) : string = (parseOwner json).skillsDir
    let parseMcpTimeoutSec (json: string) : float = (parseOwner json).mcpTimeoutSec

    let load (path: string) : ModelConfig =
        loadFiles [ path ] |> Option.defaultValue defaults |> _.model

    // The active provider entry (None if `active` names no configured provider).
    let activeProvider (cfg: ModelConfig) : ProviderConfig option = Map.tryFind cfg.active cfg.providers

    // Resolve a provider's key from its env var (None if unset/blank) — the only place the secret is read.
    let resolveKey (p: ProviderConfig) : string option =
        match Environment.GetEnvironmentVariable p.keyEnv with
        | null -> None
        | "" -> None
        | k -> Some k

// The on-disk layout (docs/layout-and-config.md): a model-agnostic ROLE addressed by name under the XDG config home, and a
// per-(role, project) STORE under the XDG state home. Pure path derivation (env + cwd in, paths out) — no I/O, so the
// caller decides what exists. Uses XDG_CONFIG_HOME / XDG_STATE_HOME, else the conventional ~/.config and
// ~/.local/state. Path separators are platform-native (Path.Combine).
module Layout =

    [<Literal>]
    let private slugLimit = 48

    [<Literal>]
    let private digestWidth = 24

    let private dirSep = Path.DirectorySeparatorChar.ToString()

    let private home () =
        Environment.GetFolderPath Environment.SpecialFolder.UserProfile

    // Expand a leading "~" (the only shell-ism a config value is likely to carry — Environment doesn't do it).
    let expandHome (p: string) : string =
        if p = "~" then
            home ()
        elif
            p.StartsWith("~/", StringComparison.Ordinal)
            || p.StartsWith("~" + dirSep, StringComparison.Ordinal)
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
        s.Contains dirSep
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
            (if leaf = "" then sanitizeProject dir else leaf), dir
        else
            roleArg, Path.Combine(rolesDir (), roleArg)

    // Stable identity is the configured name for a named role and the normalized absolute spelling for a literal
    // path. Path.GetFullPath normalizes syntax but intentionally does not resolve symlinks.
    let roleIdentity (roleArg: string) : string =
        if looksLikePath roleArg then
            Path.GetFullPath(expandHome roleArg)
        else
            roleArg

    let projectIdentity (projectDir: string) : string = Path.GetFullPath projectDir

    let private digest (identity: string) =
        Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes identity)
        |> Array.map (fun b -> b.ToString "x2")
        |> String.concat ""
        |> fun value -> value.Substring(0, digestWidth)

    let private slug (fallback: string) (value: string) =
        let normalized =
            value
            |> Seq.map (fun c ->
                if Char.IsLetterOrDigit c || c = '-' || c = '_' || c = '.' then
                    c
                else
                    '-')
            |> Array.ofSeq
            |> String
            |> fun text -> text.Trim('-', '.', '_')

        let bounded =
            if normalized = "" then
                fallback
            elif normalized.Length > slugLimit then
                normalized.Substring(0, slugLimit).TrimEnd('-', '.', '_')
            else
                normalized

        if bounded = "" then fallback else bounded

    let private identityToken fallback display identity =
        sprintf "%s-%s" (slug fallback display) (digest identity)

    // The convention-derived store uses readable bounded slugs plus fixed-width digests of the complete identities.
    // SQLite still verifies the full identity at open, so directory reuse or a digest collision cannot mix histories.
    let derivedStore (roleIdentity: string) (projectDir: string) : string =
        let projectIdentity = projectIdentity projectDir

        let roleDisplay =
            Path.GetFileName(roleIdentity.TrimEnd(Path.DirectorySeparatorChar, '/'))

        let projectDisplay =
            Path.GetFileName(projectIdentity.TrimEnd(Path.DirectorySeparatorChar, '/'))

        Path.Combine(
            stateHome (),
            identityToken "role" roleDisplay roleIdentity,
            identityToken "project" projectDisplay projectIdentity
        )
