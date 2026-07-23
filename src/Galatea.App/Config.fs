namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Numerics
open System.Text.Json
open System.Text.Json.Nodes
open Galatea.Core

type ProviderKind =
    | OpenAiChatKind
    | OpenAiResponsesKind
    | AnthropicKind
    | OpenAiChatGptKind
    | OpenAiChatGptLiteKind

module ProviderKind =

    let tryParse =
        function
        | "openai" -> Some OpenAiChatKind
        | "openai-responses" -> Some OpenAiResponsesKind
        | "anthropic" -> Some AnthropicKind
        | "openai-chatgpt" -> Some OpenAiChatGptKind
        | "openai-chatgpt-lite" -> Some OpenAiChatGptLiteKind
        | _ -> None

    let name =
        function
        | OpenAiChatKind -> "openai"
        | OpenAiResponsesKind -> "openai-responses"
        | AnthropicKind -> "anthropic"
        | OpenAiChatGptKind -> "openai-chatgpt"
        | OpenAiChatGptLiteKind -> "openai-chatgpt-lite"

// Provider wiring and resource limits. keyEnv names an environment variable; configuration never contains the secret.
type ProviderConfig =
    { kind: ProviderKind
      model: string
      baseUrl: string option
      keyEnv: string option
      maxTokens: int option
      reasoningEffort: string option
      contextWindow: int option
      authFile: string option }

// The model configuration: a set of named provider entries, with exactly one `active` at a time.
type ModelConfig =
    { active: string option
      providers: Map<string, ProviderConfig> }

type LimitsConfig =
    { modelTimeoutSec: float
      mcpTimeoutSec: float
      maxResponseBytes: int
      maxIngressBytes: int
      maxCadenceSteps: int
      ingressCapacity: int }

// Owner configuration describes granted adapter reach. Impossible states are excluded at the parse boundary: run-only
// fields cannot leak into MCP, every run has explicitly accepted unconfined execution, and an MCP entry has exactly one
// transport.
type RunToolAccess =
    { timeoutSec: float
      shell: string option // None = resolve the platform default before authority/provisioning
      shellArgs: string list } // [] = resolve the platform default before authority/provisioning

type McpTransport =
    | McpStdio of command: string * args: string list
    | McpStreamableHttp of url: string

type McpToolAccess =
    { prefix: string option // None = the canonical "mcp" prefix
      transport: McpTransport }

type ToolAccessConfig =
    | Run of RunToolAccess
    | Mcp of McpToolAccess

// Only these normalized capabilities may feed authority identity or adapter provisioning. Environment-sensitive run
// defaults and the selected project's baseline directory are already resolved; invalid intents were rejected.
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

[<RequireQualifiedAccess>]
type SkillConfig =
    | RoleDirectory
    | Disabled
    | OwnerDirectory of string

// The complete owner configuration after the layer stack has merged and crossed the validation boundary. Runtime
// wiring consumes this value instead of re-parsing the same JSON independently for providers, tools, and tunables.
type OwnerConfig =
    { model: ModelConfig
      tools: ToolAccessConfig list
      skills: SkillConfig
      limits: LimitsConfig }

module Config =

    [<Literal>]
    let internal maxOwnerConfigBytes = 1024 * 1024

    let defaults: OwnerConfig =
        { model = { active = None; providers = Map.empty }
          tools = []
          skills = SkillConfig.RoleDirectory
          limits =
            { modelTimeoutSec = 600.0
              mcpTimeoutSec = 600.0
              maxResponseBytes = 16 * 1024 * 1024
              maxIngressBytes = 16 * 1024 * 1024
              maxCadenceSteps = 128
              ingressCapacity = 64 } }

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

    let private normalizeAbsolutePath (path: string) (value: string) =
        if String.IsNullOrWhiteSpace value || not (Path.IsPathFullyQualified value) then
            invalid path "an absolute path"

        try
            Path.GetFullPath value
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException -> invalid path "a valid absolute path"

    // JSON numbers are decimal syntax, while provider fields and TimeSpan have discrete boundaries. Preserve the exact
    // decimal value for validation instead of first rounding it through double.
    type private ExactDecimal =
        { negative: bool
          digits: string
          powerOfTen: BigInteger }

    let private exactDecimal (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Number then
            None
        else
            let raw = value.GetRawText()
            let negative = raw.[0] = '-'
            let unsigned = if negative then raw.Substring 1 else raw
            let exponentAt = unsigned.IndexOfAny([| 'e'; 'E' |])

            let mantissa, exponent =
                if exponentAt < 0 then
                    unsigned, BigInteger.Zero
                else
                    unsigned.Substring(0, exponentAt),
                    BigInteger.Parse(
                        unsigned.Substring(exponentAt + 1),
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture
                    )

            let decimalPoint = mantissa.IndexOf '.'

            let fractionalDigits =
                if decimalPoint < 0 then
                    0
                else
                    mantissa.Length - decimalPoint - 1

            let digits = mantissa.Replace(".", "").TrimStart('0')

            Some
                { negative = negative
                  digits = digits
                  powerOfTen = exponent - bigint fractionalDigits }

    let private tryPositiveInt32 (value: JsonElement) =
        match exactDecimal value with
        | Some number when not number.negative && number.digits <> "" ->
            let digits = number.digits

            let integerDigits =
                if number.powerOfTen.Sign >= 0 then
                    let maximumZeros = 10 - digits.Length

                    if maximumZeros < 0 || number.powerOfTen > bigint maximumZeros then
                        None
                    else
                        Some(digits + String('0', int number.powerOfTen))
                else
                    let fractionalDigits = BigInteger.Negate number.powerOfTen

                    if fractionalDigits >= bigint digits.Length then
                        None
                    else
                        let fractionalCount = int fractionalDigits
                        let integerLength = digits.Length - fractionalCount
                        let fraction = digits.AsSpan(integerLength, fractionalCount)

                        if fraction.IndexOfAnyExcept('0') >= 0 then
                            None
                        else
                            Some(digits.Substring(0, integerLength))

            integerDigits
            |> Option.bind (fun digits ->
                match Int32.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture) with
                | true, parsed when parsed > 0 -> Some parsed
                | _ -> None)
        | _ -> None

    let private isAtMostOneDay (number: ExactDecimal) =
        let decimalPosition = bigint number.digits.Length + number.powerOfTen

        if decimalPosition < 5I then
            true
        elif decimalPosition > 5I then
            false
        else
            let leading =
                if number.digits.Length >= 5 then
                    number.digits.Substring(0, 5)
                else
                    number.digits.PadRight(5, '0')

            match String.CompareOrdinal(leading, "86400") with
            | comparison when comparison < 0 -> true
            | comparison when comparison > 0 -> false
            | _ -> number.digits.Length <= 5 || number.digits.AsSpan(5).IndexOfAnyExcept('0') < 0

    // Absence selects the documented default. A present value must be valid: normalizing an invalid override to None
    // could turn a finite OpenAI output cap into no cap at all.
    let private wholeNumberRange = "a whole number from 1 through 2147483647"

    let private optionalPositiveInt (path: string) (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> None
        | true, field ->
            match tryPositiveInt32 field with
            | Some number -> Some number
            | None -> invalid (path + "." + name) wholeNumberRange

    let private boundedPositiveSeconds (path: string) (value: JsonElement) =
        let expected = "a number in (0, 86400] whose effective runtime duration is non-zero"

        match exactDecimal value with
        | Some exact when not exact.negative && exact.digits <> "" && isAtMostOneDay exact ->
            match value.TryGetDouble() with
            | true, seconds when Double.IsFinite seconds && TimeSpan.FromSeconds(seconds) > TimeSpan.Zero -> seconds
            | _ -> invalid path expected
        | _ -> invalid path expected

    let private parseModel (root: JsonElement) : ModelConfig =
        match root.TryGetProperty "model" with
        | false, _ -> defaults.model
        | true, model when model.ValueKind = JsonValueKind.Object ->
            requireKnownFields "model" (set [ "active"; "providers" ]) model

            let active =
                match optionalString "model" "active" model with
                | Some value when not (String.IsNullOrWhiteSpace value) -> Some value
                | Some _ -> invalid "model.active" "a non-empty provider profile name when present"
                | None -> None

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

                        let kind =
                            requiredString path "kind" value
                            |> ProviderKind.tryParse
                            |> Option.defaultWith (fun () ->
                                invalid
                                    (path + ".kind")
                                    "one of: openai, openai-responses, anthropic, openai-chatgpt, openai-chatgpt-lite")

                        let baseUrlProperty = value.TryGetProperty "baseUrl"

                        if
                            (kind = OpenAiChatGptKind || kind = OpenAiChatGptLiteKind)
                            && fst baseUrlProperty
                        then
                            invalid (path + ".baseUrl") "absent for a ChatGPT subscription provider"

                        let baseUrl =
                            match baseUrlProperty with
                            | false, _ -> None
                            | true, field when field.ValueKind = JsonValueKind.Null -> None
                            | true, field when field.ValueKind = JsonValueKind.String -> Some(field.GetString())
                            | _ -> invalid (path + ".baseUrl") "a string or null"

                        let keyEnv = optionalString path "keyEnv" value

                        let authFile =
                            optionalString path "authFile" value
                            |> Option.map (normalizeAbsolutePath (path + ".authFile"))

                        provider.Name,
                        { kind = kind
                          model = requiredString path "model" value
                          baseUrl = baseUrl
                          keyEnv = keyEnv
                          maxTokens = optionalPositiveInt path "maxTokens" value
                          reasoningEffort = optionalString path "reasoningEffort" value
                          contextWindow = optionalPositiveInt path "contextWindow" value
                          authFile = authFile })
                    |> Map.ofSeq
                | _ -> invalid "model.providers" "an object"

            for KeyValue(name, provider) in providers do
                let path = "model.providers." + name

                if String.IsNullOrWhiteSpace name then
                    invalid "model.providers" "non-empty profile names"

                match provider.baseUrl with
                | Some value when String.IsNullOrWhiteSpace value ->
                    invalid (path + ".baseUrl") "a non-empty string or null"
                | _ -> ()

                match provider.reasoningEffort with
                | Some value when String.IsNullOrWhiteSpace value ->
                    invalid (path + ".reasoningEffort") "a non-empty string"
                | _ -> ()

                match provider.authFile with
                | Some value when String.IsNullOrWhiteSpace value -> invalid (path + ".authFile") "a non-empty string"
                | _ -> ()

                match provider.contextWindow with
                | Some value when value >= 1000 -> ()
                | _ -> invalid (path + ".contextWindow") "a whole-number token count from 1000 through 2147483647"

                match provider.kind with
                | OpenAiChatKind
                | OpenAiResponsesKind
                | AnthropicKind ->
                    match provider.keyEnv with
                    | Some value when not (String.IsNullOrWhiteSpace value) -> ()
                    | _ -> invalid (path + ".keyEnv") "a non-empty environment variable name"

                    if provider.authFile.IsSome then
                        invalid (path + ".authFile") "absent for a key-based provider"
                | OpenAiChatGptKind
                | OpenAiChatGptLiteKind ->
                    if provider.keyEnv.IsSome then
                        invalid (path + ".keyEnv") "absent for a ChatGPT subscription provider"

                    if provider.maxTokens.IsSome then
                        invalid (path + ".maxTokens") "absent for a ChatGPT subscription provider"

                match provider.kind with
                | AnthropicKind when provider.maxTokens.IsNone ->
                    invalid (path + ".maxTokens") (wholeNumberRange + " for anthropic")
                | _ -> ()

            match active, Map.isEmpty providers with
            | None, true -> ()
            | None, false -> invalid "model.active" "the name of exactly one configured provider"
            | Some selected, _ when not (Map.containsKey selected providers) ->
                invalid "model.active" "the name of a configured provider"
            | _ -> ()

            { active = active
              providers = providers }
        | _ -> invalid "model" "an object"

    let private requireUnambiguousTools tools =
        let runCount =
            tools
            |> List.sumBy (function
                | Run _ -> 1
                | Mcp _ -> 0)

        if runCount > 1 then
            invalid "tools" "at most one run entry"

        tools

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

                          match tool.TryGetProperty "unconfined" with
                          | true, value when value.ValueKind = JsonValueKind.True -> ()
                          | _ -> invalid (path + ".unconfined") "true to grant unconfined process execution"

                          Run
                              { timeoutSec = timeout
                                shell = shell
                                shellArgs = stringList "shellArgs" }
                      | "mcp" ->
                          requireKnownFields path (set [ "kind"; "command"; "args"; "url"; "prefix" ]) tool

                          // The prefix becomes part of every published "<prefix>_<tool>" name, which must satisfy
                          // the provider-wire tool-name contract; reject an unpublishable prefix at startup.
                          let prefix =
                              match optionalString path "prefix" tool with
                              | None -> None
                              | Some value when Format.isValidToolName value -> Some value
                              | Some _ ->
                                  invalid (path + ".prefix") "letters, digits, '_' or '-' (at most 64) when present"

                          let transport =
                              match present "command", present "url" with
                              | true, false -> McpStdio(requiredString path "command" tool, stringList "args")
                              | false, true ->
                                  if present "args" then
                                      invalid (path + ".args") "a field used only by an MCP command transport"

                                  let url = requiredString path "url" tool

                                  match Uri.TryCreate(url, UriKind.Absolute) with
                                  | true, uri when
                                      (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
                                      && not (String.IsNullOrWhiteSpace uri.Host)
                                      ->
                                      McpStreamableHttp url
                                  | _ -> invalid (path + ".url") "an absolute http or https URI"
                              | true, true -> invalid path "exactly one MCP transport: command or url"
                              | false, false -> invalid path "exactly one MCP transport: command or url"

                          Mcp
                              { prefix = prefix
                                transport = transport }
                      | _ -> invalid (path + ".kind") "one of: run, mcp" ]
            |> requireUnambiguousTools
        | _ -> invalid "tools" "an array"

    let private parseLimitsFrom (root: JsonElement) =
        match root.TryGetProperty "limits" with
        | false, _ -> defaults.limits
        | true, limits when limits.ValueKind = JsonValueKind.Object ->
            requireKnownFields
                "limits"
                (set
                    [ "modelTimeoutSec"
                      "mcpTimeoutSec"
                      "maxResponseBytes"
                      "maxIngressBytes"
                      "maxCadenceSteps"
                      "ingressCapacity" ])
                limits

            let seconds (name: string) fallback =
                match limits.TryGetProperty name with
                | false, _ -> fallback
                | true, value -> boundedPositiveSeconds ("limits." + name) value

            let positiveInt (name: string) fallback =
                optionalPositiveInt "limits" name limits |> Option.defaultValue fallback

            { modelTimeoutSec = seconds "modelTimeoutSec" defaults.limits.modelTimeoutSec
              mcpTimeoutSec = seconds "mcpTimeoutSec" defaults.limits.mcpTimeoutSec
              maxResponseBytes = positiveInt "maxResponseBytes" defaults.limits.maxResponseBytes
              maxIngressBytes = positiveInt "maxIngressBytes" defaults.limits.maxIngressBytes
              maxCadenceSteps = positiveInt "maxCadenceSteps" defaults.limits.maxCadenceSteps
              ingressCapacity = positiveInt "ingressCapacity" defaults.limits.ingressCapacity }
        | _ -> invalid "limits" "an object"

    let private parseOwner (json: string) : OwnerConfig =
        use document = parseConfig json
        let root = document.RootElement

        if root.ValueKind <> JsonValueKind.Object then
            invalid "$" "an object"

        requireKnownFields "$" (set [ "model"; "tools"; "skills"; "limits" ]) root

        let skills =
            match root.TryGetProperty "skills" with
            | false, _ -> SkillConfig.RoleDirectory
            | true, value when value.ValueKind = JsonValueKind.Null -> SkillConfig.Disabled
            | true, value when value.ValueKind = JsonValueKind.String ->
                value.GetString()
                |> normalizeAbsolutePath "$.skills"
                |> SkillConfig.OwnerDirectory
            | _ -> invalid "$.skills" "an absolute directory path or null"

        { model = parseModel root
          tools = parseToolsFrom root
          skills = skills
          limits = parseLimitsFrom root }

    // ---- the layered owner-config stack: later top-level domains replace earlier ones. Each domain is a complete
    // authority value, so layers cannot synthesize a provider endpoint/credential tuple that no layer granted. Missing
    // discovered files contribute nothing. Any syntactically invalid present layer rejects the stack; the effective
    // merged value then crosses the typed validation boundary once. The result is plain JSON.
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

    let private mergeInto (target: JsonObject) (source: JsonObject) =
        for kv in source do
            target[kv.Key] <- clone kv.Value

    // Merge a stack of present JSONC layer texts (earliest first; later top-level domains replace earlier ones). An empty
    // stack is the empty config. A present layer, including a blank one, must be a valid JSON object.
    let mergeLayers (layers: string list) : string =
        let root = JsonObject()

        for index, layer in List.indexed layers do
            let parsed =
                try
                    if String.IsNullOrWhiteSpace layer then
                        raise (JsonException "The configuration layer is blank.")

                    match JsonNode.Parse(layer, documentOptions = jsoncOptions) with
                    | :? JsonObject as obj ->
                        realize obj
                        obj
                    | _ -> raise (JsonException "The configuration layer root must be an object.")
                with ex ->
                    raise (FormatException(sprintf "Invalid configuration layer %d." (index + 1), ex))

            mergeInto root parsed

        root.ToJsonString()

    // Discovered user-root files are optional. If one exists it must be readable; JSON syntax is checked while merging
    // and the final merged value crosses the typed validation boundary exactly once.
    let private readFiles (paths: string list) =
        let readLayer path =
            if not (File.Exists path) then
                None
            else
                try
                    Some(BoundedIO.readUtf8File maxOwnerConfigBytes "configuration file" path)
                with
                | ex when not (File.Exists path) -> None
                | ex -> raise (FormatException(sprintf "Could not read configuration file '%s'." path, ex))

        paths |> List.choose readLayer

    let private readRequiredFile (path: string) =
        if String.IsNullOrWhiteSpace path then
            raise (FormatException "The explicit configuration path is empty.")

        try
            BoundedIO.readUtf8File maxOwnerConfigBytes "explicit configuration file" path
        with ex ->
            raise (FormatException(sprintf "Could not read explicit configuration file '%s'." path, ex))

    // User-root discovery is optional; an explicitly selected file is required. Keeping that provenance here prevents
    // `--config typo.json` from silently falling back to a lower authority grant.
    let loadOwnerFiles (optionalPaths: string list) (requiredPath: string option) : OwnerConfig option =
        let layers =
            readFiles optionalPaths
            @ (requiredPath |> Option.map readRequiredFile |> Option.toList)

        match layers with
        | [] -> None
        | present -> present |> mergeLayers |> parseOwner |> Some

    // Narrow projections remain for adapter tests and callers that need one part of an already self-contained JSON
    // value. Each uses the same strict parser, so no field has a second defaulting interpretation.
    let parse (json: string) : ModelConfig = (parseOwner json).model
    let parseTools (json: string) : ToolAccessConfig list = (parseOwner json).tools
    let parseSkills (json: string) : SkillConfig = (parseOwner json).skills
    let parseLimits (json: string) : LimitsConfig = (parseOwner json).limits

    // The active provider entry (None if `active` names no configured provider).
    let activeProvider (cfg: ModelConfig) : ProviderConfig option =
        cfg.active |> Option.bind (fun active -> Map.tryFind active cfg.providers)

    // Resolve a provider's key from its env var (None if unset/blank) — the only place the secret is read.
    let resolveKey (p: ProviderConfig) : string option =
        p.keyEnv
        |> Option.bind (fun keyEnv ->
            match Environment.GetEnvironmentVariable keyEnv with
            | value when String.IsNullOrWhiteSpace value -> None
            | key -> Some key)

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

    let private requireAbsolute label (path: string) =
        if String.IsNullOrWhiteSpace path || not (Path.IsPathFullyQualified path) then
            raise (FormatException(sprintf "%s must be an absolute path." label))

        Path.GetFullPath path

    let private home () =
        Environment.GetFolderPath Environment.SpecialFolder.UserProfile
        |> requireAbsolute "The user profile directory"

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

    // XDG base variables are absolute paths, not shell expressions. Reject an invalid value instead of resolving it
    // through the process cwd or silently replacing it with a different authority/store root.
    let private xdgBase (var: string) (fallback: string) =
        match Environment.GetEnvironmentVariable var with
        | null
        | "" -> Path.Combine(home (), fallback)
        | value -> requireAbsolute var value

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

    // Resolve a role argument to (name, dir): a path → (its leaf, the literal dir); a name → (the name,
    // <configHome>/roles/<name>). The NAME is what keys the store, so two projects under the same role share one role
    // but get distinct stores.
    let roleNameAndDir (roleArg: string) : string * string =
        if looksLikePath roleArg then
            let dir = Path.GetFullPath(expandHome roleArg)
            let leaf = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, '/'))
            // a degenerate path (e.g. "/") has no leaf — fall back to a fixed token so the role name is never empty
            (if leaf = "" then "role" else leaf), dir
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
        (Format.sha256Hex (Utf8.encode identity)).Substring(0, digestWidth)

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
