namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

/// Shape of `capabilities` in config.json. Field names are the JSON member names.
type CapabilitiesDto =
    { image_input: bool option
      image_detail_original: bool option
      unified_image_budget: bool option
      websockets: bool option
      adaptive_thinking: bool option
      parallel_tool_calls: bool option
      strict_schema: bool option
      reasoning_replay: string option
      reasoning_field: string option
      reasoning_summary: string option }

/// Shape of `model` in config.json.
type ModelDto =
    { kind: string
      model: string option
      base_url: string option
      key_env: string option
      auth_file: string option
      max_tokens: int64 option
      context_window: int64 option
      reasoning_effort: string option
      capabilities: CapabilitiesDto option }

/// Shape of `limits` in config.json.
type LimitsDto =
    { max_history_bytes: int64 option
      max_content_bytes: int64 option }

/// Shape of `tools.local` in config.json.
type LocalDto =
    { enabled: bool option
      root: string option
      excluded: string list option
      notes: string option }

/// Shape of `tools` in config.json.
type ToolsDto =
    { local: LocalDto option
      host_execution: bool option
      approval: string option
      authorization: Map<string, string> option }

/// Shape of `sandbox` in config.json.
type SandboxDto =
    { cli: string
      name: string
      workspace: string }

/// Shape of `mcp[].auth` in config.json.
type McpAuthDto =
    { env: string option
      file: string option }

/// Shape of one `mcp` mount in config.json.
type McpMountDto =
    { prefix: string
      required: bool option
      auth: McpAuthDto option
      command: string option
      args: string list option
      url: string option }

/// Shape of one `presets` entry in config.json.
type PresetDto =
    { model: string option
      reasoning_effort: string option
      tools: string list option
      workdir: string option }

/// Shape of config.json.
type ConfigDto =
    { model: ModelDto
      limits: LimitsDto option
      tools: ToolsDto option
      mcp: McpMountDto list option
      sandbox: SandboxDto option
      plugins: string list option
      presets: Map<string, PresetDto> option }

/// Shape of a project `.galatea/config.json`.
type ProjectConfigDto =
    { model: string option
      reasoning_effort: string option }

type DelegationPreset =
    { model: string option
      reasoningEffort: string option
      tools: string list option
      workingDirectory: string option }

type HostConfiguration =
    { context: ContextPolicy
      model: ProviderConfiguration
      presets: Map<string, DelegationPreset>
      maxClients: int
      limits: ExecutionLimits
      historyBytes: int64 option
      contentBytes: int64 option
      operationTimeout: TimeSpan
      inlineResultBytes: int64
      notesRoot: string option
      localRoot: string option
      localEnabled: bool
      localExcluded: string list
      mcp: McpMountOptions list
      sandbox: DockerSandboxConfig option
      toolAccess: Map<string, ToolAccess>
      hostExecution: bool
      approvalMode: ApprovalMode
      reviewLimits: ApprovalLimits
      plugins: string list }

/// Fixed host bounds. They protect memory, storage, and responsiveness and are not user configuration.
module HostLimits =
    // Bound simultaneous local clients.
    let maxClients = 32
    // Limit one ordinary external operation.
    let operationTimeout = TimeSpan.FromMinutes 2.
    // Keep ordinary inline tool results within context bounds.
    let inlineResultBytes = 16_384L
    // Bound buffered provider responses.
    let providerResponseBytes = 4_194_304
    // Bound retained native replay data.
    let modelEnvelopeBytes = 262_144
    // Bound each MCP protocol message.
    let mcpMessageBytes = 4_194_304
    // Limit optional server activation latency.
    let mcpDiscoveryTimeout = TimeSpan.FromSeconds 30.
    // Limit one MCP invocation.
    let mcpCallTimeout = TimeSpan.FromMinutes 2.

module Config =
    open ResultWorkflow

    let private fail (path: string) (requirement: string) = Error(path + " " + requirement)

    let private require path requirement condition =
        if condition then Ok() else fail path requirement

    let private isName (value: string) =
        value <> ""
        && Seq.forall (fun character -> Char.IsAsciiLetterOrDigit character || character = '_') value

    let private absolute path (value: string) =
        require path "must be absolute." (Path.IsPathFullyQualified value)

    let private nonBlank path (value: string) =
        require path "must not be blank." (not (String.IsNullOrWhiteSpace value))

    let private httpUri (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, NonNull uri when uri.Scheme = "http" || uri.Scheme = "https" -> Some uri
        | _ -> None

    let private positive path (value: int64 option) fallback =
        match value with
        | None -> Ok fallback
        | Some amount when amount > 0L -> Ok amount
        | Some _ -> fail path "must be a positive integer."

    // Model: credentials, endpoint, and capabilities

    let private validateCredentials (kind: ProviderKind) (model: ModelDto) =
        result {
            let keyless = kind = ProviderKind.Stub || ProviderKind.isSubscription kind

            let! key =
                match model.key_env with
                | Some _ when keyless -> fail "$.model.key_env" "is not used by this model."
                | Some name ->
                    require "$.model.key_env" "must name an environment variable." (isName name)
                    |> Result.map (fun () -> Some name)
                | None when keyless -> Ok None
                | None -> fail "$.model.key_env" "is required."

            let! auth =
                match model.auth_file, ProviderKind.isSubscription kind with
                | Some _, false -> fail "$.model.auth_file" "is not used by this model."
                | None, false -> Ok None
                | file, true ->
                    let path = file |> Option.defaultWith ChatGptCredentials.defaultAuthPath
                    absolute "$.model.auth_file" path |> Result.map (fun () -> Some path)

            return key, auth
        }

    let private validateBaseUrl (kind: ProviderKind) (model: ModelDto) =
        result {
            let baseUrl =
                model.base_url |> Option.defaultValue (ProviderKind.defaultBaseUrl kind)

            match httpUri baseUrl with
            | Some uri when uri.UserInfo = "" && uri.Query = "" && uri.Fragment = "" -> ()
            | _ ->
                return! fail "$.model.base_url" "must be an HTTP(S) endpoint without credentials, query, or fragment."

            do!
                require
                    "$.model.base_url"
                    "must be https://api.openai.com/v1 for openai-chatgpt; private Codex and custom endpoints are not supported."
                    (not (ProviderKind.isSubscription kind)
                     || baseUrl.TrimEnd('/') = ChatGptOAuth.resource)

            return baseUrl.TrimEnd('/')
        }

    let private validateReplay (defaults: ProviderCapabilities) (value: string option) =
        match value with
        | None -> Ok defaults.reasoningReplay
        | Some "none" -> Ok ReasoningReplay.None
        | Some "same_model" -> Ok ReasoningReplay.SameModel
        | Some "always" -> Ok ReasoningReplay.Always
        | Some _ -> fail "$.model.capabilities.reasoning_replay" "must be none, same_model, or always."

    let private validateSummary (kind: ProviderKind) (defaults: ProviderCapabilities) (value: string option) =
        let path = "$.model.capabilities.reasoning_summary"

        match value with
        | None -> Ok defaults.reasoningSummary
        | Some "none" -> Ok ReasoningSummary.Disabled
        | Some name when
            ProviderKind.dialect kind = ProviderDialect.Chat
            && not (String.IsNullOrWhiteSpace name)
            ->
            Ok(ReasoningSummary.ChatField name)
        | Some("summary" | "summarized") when kind = ProviderKind.Anthropic -> Ok ReasoningSummary.Summarized
        | Some name when kind = ProviderKind.Responses || kind = ProviderKind.ChatGpt ->
            match name with
            | "summary"
            | "auto" -> Ok ReasoningSummary.Auto
            | "concise" -> Ok ReasoningSummary.Concise
            | "detailed" -> Ok ReasoningSummary.Detailed
            | _ -> fail path "must be auto, concise, detailed, or none for Responses providers."
        | _ -> fail path "is not supported by this provider."

    let private validateReasoningField (kind: ProviderKind) (defaults: ProviderCapabilities) (value: string option) =
        let path = "$.model.capabilities.reasoning_field"

        match value |> Option.orElse defaults.reasoningField with
        | Some name when not (List.contains name [ "reasoning"; "reasoning_content" ]) ->
            fail path "must be reasoning or reasoning_content."
        | Some _ when ProviderKind.dialect kind <> ProviderDialect.Chat ->
            fail path "is only supported by Chat providers."
        | field -> Ok field

    let private validateProviderSpecific (kind: ProviderKind) (dto: CapabilitiesDto) =
        let path name = "$.model.capabilities." + name

        result {
            do!
                require
                    (path "websockets")
                    "is only supported by Responses providers."
                    (dto.websockets.IsNone || ProviderKind.dialect kind = ProviderDialect.Responses)

            do!
                require
                    (path "adaptive_thinking")
                    "is only supported by Messages."
                    (dto.adaptive_thinking.IsNone || kind = ProviderKind.Anthropic)

            do!
                require
                    (path "image_detail_original")
                    "is only supported by Responses providers."
                    (dto.image_detail_original <> Some true
                     || ProviderKind.dialect kind = ProviderDialect.Responses)

            do!
                require
                    (path "image_detail_original")
                    "requires image_input."
                    (dto.image_detail_original <> Some true || dto.image_input <> Some false)
        }

    let private validateDeepSeek (kind: ProviderKind) (capabilities: ProviderCapabilities) =
        let path name = "$.model.capabilities." + name

        if not (ProviderKind.isDeepSeek kind) then
            Ok()
        else
            result {
                do!
                    require
                        (path "websockets")
                        "is not supported; DeepSeek providers use HTTP streaming."
                        (not capabilities.websockets)

                do!
                    require
                        (path "strict_schema")
                        "is not supported; DeepSeek beta strict schemas are not supported by these adapters."
                        (not capabilities.strictSchema)

                do!
                    require
                        (path "parallel_tool_calls")
                        "must be true; DeepSeek does not support disabling parallel tool calls."
                        capabilities.parallelTools

                do!
                    require
                        (path "reasoning_field")
                        "must be reasoning_content for deepseek-chat."
                        (kind <> ProviderKind.DeepSeekChat
                         || capabilities.reasoningField = Some "reasoning_content")
            }

    let private noCapabilities =
        { image_input = None
          image_detail_original = None
          unified_image_budget = None
          websockets = None
          adaptive_thinking = None
          parallel_tool_calls = None
          strict_schema = None
          reasoning_replay = None
          reasoning_field = None
          reasoning_summary = None }

    let private validateCapabilities (kind: ProviderKind) (value: CapabilitiesDto option) =
        result {
            let dto = value |> Option.defaultValue noCapabilities
            let defaults = ProviderKind.defaultCapabilities kind
            do! validateProviderSpecific kind dto
            let! replay = validateReplay defaults dto.reasoning_replay
            let! summary = validateSummary kind defaults dto.reasoning_summary
            let! field = validateReasoningField kind defaults dto.reasoning_field

            do!
                require
                    "$.model.capabilities.reasoning_replay"
                    "requires reasoning_field for Chat providers."
                    (ProviderKind.dialect kind <> ProviderDialect.Chat
                     || replay = ReasoningReplay.None
                     || field.IsSome)

            let capabilities: ProviderCapabilities =
                { imageInput = dto.image_input
                  imageDetailOriginal = dto.image_detail_original
                  unifiedImageBudget = dto.unified_image_budget |> Option.defaultValue defaults.unifiedImageBudget
                  websockets = dto.websockets |> Option.defaultValue defaults.websockets
                  adaptiveThinking = dto.adaptive_thinking |> Option.defaultValue defaults.adaptiveThinking
                  parallelTools = dto.parallel_tool_calls |> Option.defaultValue defaults.parallelTools
                  strictSchema = dto.strict_schema |> Option.defaultValue defaults.strictSchema
                  reasoningReplay = replay
                  reasoningField = field
                  reasoningSummary = summary }

            do! validateDeepSeek kind capabilities
            return capabilities
        }

    let private validateModelName (kind: ProviderKind) (model: ModelDto) =
        match kind, model.model with
        | ProviderKind.Stub, _ -> Ok "stub"
        | _, Some name when not (String.IsNullOrWhiteSpace name) -> Ok name
        | _ -> fail "$.model.model" "is required."

    let private validateModel (model: ModelDto) =
        result {
            let! kind =
                ProviderKind.tryParse model.kind
                |> Result.mapError (fun _ -> "$.model.kind must be a known model dialect.")

            let! key, auth = validateCredentials kind model
            let! baseUrl = validateBaseUrl kind model
            let! capabilities = validateCapabilities kind model.capabilities
            let! name = validateModelName kind model

            let! maxTokens = positive "$.model.max_tokens" model.max_tokens 8192L
            let! contextWindow = positive "$.model.context_window" model.context_window 128_000L

            do!
                require
                    "$.model.max_tokens"
                    "must leave room for input within context_window."
                    (maxTokens < contextWindow)

            return
                ({ kind = kind
                   model = name
                   baseUrl = baseUrl
                   keyEnvironment = key
                   authFile = auth
                   maxOutputTokens = maxTokens
                   contextWindow = contextWindow
                   reasoningEffort = model.reasoning_effort
                   capabilities = capabilities
                   maxResponseBytes = HostLimits.providerResponseBytes
                   maxEnvelopeBytes = HostLimits.modelEnvelopeBytes }
                : ProviderConfiguration)
        }

    // Limits, tools, sandbox, and plugins

    let private validateLimits (limits: LimitsDto option) =
        let amount path (value: int64 option) =
            match value with
            | Some bytes when bytes < 0L -> fail path "must be nonnegative."
            | other -> Ok other

        let limits =
            limits
            |> Option.defaultValue
                { max_history_bytes = None
                  max_content_bytes = None }

        result {
            let! history = amount "$.limits.max_history_bytes" limits.max_history_bytes
            let! content = amount "$.limits.max_content_bytes" limits.max_content_bytes
            return history, content
        }

    let private validateAuthorization (entries: Map<string, string> option) =
        entries
        |> Option.defaultValue Map.empty
        |> Map.toList
        |> traverse (fun (name, value) ->
            let path = "$.tools.authorization." + name

            result {
                do! nonBlank "$.tools.authorization" name

                let! mode =
                    match value with
                    | "allow" -> Ok ToolAccess.Allow
                    | "deny" -> Ok ToolAccess.Deny
                    | "call" -> Ok ToolAccess.ReviewCall
                    | "task" -> Ok ToolAccess.ReviewTask
                    | _ -> fail path "must be allow, deny, call, or task."

                do!
                    require
                        path
                        "must be allow or deny; shell and user questions use their own control contracts."
                        (not (List.contains name [ "shell"; UserQuestions.toolName ])
                         || mode = ToolAccess.Allow
                         || mode = ToolAccess.Deny)

                return name, mode
            })
        |> Result.map Map.ofList

    let private validateApproval (value: string option) =
        match value with
        | None
        | Some "model" -> Ok ApprovalMode.Model
        | Some "user" -> Ok ApprovalMode.User
        | Some _ -> fail "$.tools.approval" "must be model or user."

    let private validateLocal (local: LocalDto option) =
        let local =
            local
            |> Option.defaultValue
                { enabled = None
                  root = None
                  excluded = None
                  notes = None }

        result {
            do!
                local.notes
                |> Option.map (absolute "$.tools.local.notes")
                |> Option.defaultValue (Ok())

            do!
                local.root
                |> Option.map (absolute "$.tools.local.root")
                |> Option.defaultValue (Ok())

            let excluded = local.excluded |> Option.defaultValue []

            for index, path in List.indexed excluded do
                do! absolute (sprintf "$.tools.local.excluded[%d]" index) path

            return local, excluded
        }

    let private validateSandbox (sandbox: SandboxDto option) =
        sandbox
        |> traverseOption (fun value ->
            result {
                do! nonBlank "$.sandbox.cli" value.cli
                do! nonBlank "$.sandbox.name" value.name
                do! nonBlank "$.sandbox.workspace" value.workspace
                do! absolute "$.sandbox.cli" value.cli
                do! absolute "$.sandbox.workspace" value.workspace

                return
                    ({ cli = value.cli
                       name = value.name
                       workspace = value.workspace }
                    : DockerSandboxConfig)
            })

    let private validatePlugins (plugins: string list option) =
        let plugins = plugins |> Option.defaultValue []

        require "$.plugins" "must select at most 64 plugins." (plugins.Length <= 64)
        |> Result.map (fun () -> plugins)

    // MCP mounts

    let private validateTransport (path: string) (mount: McpMountDto) =
        let maximum = HostLimits.mcpMessageBytes

        match mount.command, mount.url with
        | Some command, None -> Ok(McpMountTransport.Stdio(maximum, command, mount.args |> Option.defaultValue []))
        | None, Some url ->
            result {
                do! require (path + ".args") "is not accepted by HTTP MCP." mount.args.IsNone

                match httpUri url with
                | Some uri when uri.UserInfo = "" && uri.Fragment = "" -> ()
                | _ -> return! fail (path + ".url") "must be HTTP(S) without embedded credentials or a fragment."

                return McpMountTransport.Http(maximum, url)
            }
        | _ -> fail path "needs exactly one of command or url."

    let private validateMcpAuth (path: string) (transport: McpMountTransport) (auth: McpAuthDto option) =
        auth
        |> traverseOption (fun value ->
            let path = path + ".auth"

            result {
                do!
                    require
                        path
                        "is only supported for HTTP MCP."
                        (match transport with
                         | McpMountTransport.Stdio _ -> false
                         | McpMountTransport.Http _ -> true)

                match value.env, value.file with
                | Some name, None when not (String.IsNullOrWhiteSpace name) -> return McpAuth.Environment name
                | None, Some file when Path.IsPathFullyQualified file -> return McpAuth.File file
                | _ -> return! fail path "needs one environment name or absolute token-file path."
            })

    let private validateMount (index: int) (mount: McpMountDto) =
        let path = sprintf "$.mcp[%d]" index

        result {
            do!
                require
                    (path + ".prefix")
                    "must use 1 to 32 ASCII letters, digits, or underscores."
                    (isName mount.prefix && mount.prefix.Length <= 32)

            let! transport = validateTransport path mount
            let! auth = validateMcpAuth path transport mount.auth

            return
                ({ prefix = mount.prefix
                   required = mount.required |> Option.defaultValue false
                   auth = auth
                   transport = transport
                   discoveryTimeout = HostLimits.mcpDiscoveryTimeout
                   callTimeout = HostLimits.mcpCallTimeout }
                : McpMountOptions)
        }

    let private validateMcp (mounts: McpMountDto list option) =
        result {
            let mounts = mounts |> Option.defaultValue []
            do! require "$.mcp" "must activate at most 32 MCP mounts." (mounts.Length <= 32)

            let! validated =
                mounts
                |> List.indexed
                |> traverse (fun (index, mount) -> validateMount index mount)

            do!
                require
                    "$.mcp"
                    "must use unique prefixes."
                    ((validated |> List.map _.prefix |> Set.ofList |> Set.count) = validated.Length)

            return validated
        }

    // Presets

    let private validatePreset (provider: ProviderConfiguration) (name: string, preset: PresetDto) =
        let path = "$.presets." + name

        result {
            do! nonBlank "$.presets" name

            do!
                require
                    (path + ".model")
                    "must select a model on the configured provider."
                    (match preset.model with
                     | None -> true
                     | Some model ->
                         not (String.IsNullOrWhiteSpace model)
                         && (provider.kind <> ProviderKind.Stub || model = "stub"))

            do!
                preset.workdir
                |> Option.map (absolute (path + ".workdir"))
                |> Option.defaultValue (Ok())

            return
                name,
                ({ model = preset.model
                   reasoningEffort = preset.reasoning_effort
                   tools = preset.tools
                   workingDirectory = preset.workdir }
                : DelegationPreset)
        }

    let private validatePresets (provider: ProviderConfiguration) (presets: Map<string, PresetDto> option) =
        presets
        |> Option.defaultValue Map.empty
        |> Map.toList
        |> traverse (validatePreset provider)
        |> Result.map Map.ofList

    // Whole configuration

    let private validate (dto: ConfigDto) : Result<HostConfiguration, string> =
        result {
            let! provider = validateModel dto.model
            let! historyBytes, contentBytes = validateLimits dto.limits

            let tools =
                dto.tools
                |> Option.defaultValue
                    { local = None
                      host_execution = None
                      approval = None
                      authorization = None }

            let! access = validateAuthorization tools.authorization
            let! approval = validateApproval tools.approval
            let! local, excluded = validateLocal tools.local
            let! sandbox = validateSandbox dto.sandbox
            let! mounts = validateMcp dto.mcp
            let! plugins = validatePlugins dto.plugins
            let! presets = validatePresets provider dto.presets

            let context: ContextPolicy =
                { windowTokens = provider.contextWindow
                  thresholdTokens =
                    min
                        (provider.contextWindow / 4L * 3L + provider.contextWindow % 4L * 3L / 4L)
                        (provider.contextWindow - provider.maxOutputTokens) }

            return
                ({ context = context
                   model = provider
                   presets = presets
                   maxClients = HostLimits.maxClients
                   limits =
                     { ExecutionLimits.defaults with
                         maxOutputTokens = provider.maxOutputTokens }
                   plugins = plugins
                   sandbox = sandbox
                   toolAccess = access
                   hostExecution = tools.host_execution |> Option.defaultValue false
                   reviewLimits = ApprovalLimits.defaults
                   approvalMode = approval
                   mcp = mounts
                   notesRoot = local.notes
                   localRoot = local.root
                   localEnabled = local.enabled |> Option.defaultValue true
                   localExcluded = excluded
                   historyBytes = historyBytes
                   contentBytes = contentBytes
                   operationTimeout = HostLimits.operationTimeout
                   inlineResultBytes = HostLimits.inlineResultBytes }
                : HostConfiguration)
        }

    let parse (raw: string) : Result<HostConfiguration, string> =
        StrictJson.decode<ConfigDto> raw |> Result.bind validate

    /// Reads a bounded file as strict UTF-8. Only file-system and decoding failures become messages.
    let private readText (read: unit -> byte[]) =
        try
            Ok(read () |> Utf8.decode)
        with
        | :? IOException
        | :? InvalidDataException
        | :? UnauthorizedAccessException
        | :? DecoderFallbackException
        | :? NotSupportedException as failure -> Error failure.Message

    let load directory =
        let path = Path.Combine(directory, "config.json")

        readText (fun () -> BoundedIO.readFile 1_048_576 "configuration" path)
        |> Result.bind parse
        |> Result.mapError (fun detail ->
            sprintf "Cannot load configuration at %s: %s Fix this file, then restart Galatea." path detail)

    // Project configuration

    let private validateSetting name (value: string option) =
        match value with
        | Some text when String.IsNullOrWhiteSpace text || Utf8.byteCount text > 256 ->
            fail ("$." + name) "must be nonempty and at most 256 UTF-8 bytes."
        | other -> Ok other

    let private applyProject (fallback: ProviderConfiguration) (dto: ProjectConfigDto) =
        result {
            let! model = validateSetting "model" dto.model
            let! effort = validateSetting "reasoning_effort" dto.reasoning_effort

            return
                { fallback with
                    model = model |> Option.defaultValue fallback.model
                    reasoningEffort = effort |> Option.orElse fallback.reasoningEffort }
        }

    let projectModel (applicationDirectory: string) (workingDirectory: string) (fallback: ProviderConfiguration) =
        if not (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory) then
            Error "Project workdir must be an existing absolute directory."
        else
            let workingDirectory = Path.GetFullPath workingDirectory
            let projectDirectory = Path.Combine(workingDirectory, ".galatea")
            let path = Path.Combine(projectDirectory, "config.json")

            if
                HostFilePath.samePath
                    (Path.TrimEndingDirectorySeparator(Path.GetFullPath applicationDirectory))
                    (Path.TrimEndingDirectorySeparator projectDirectory)
            then
                Ok fallback
            elif HostFileAuthority.containsLink path then
                Error "Project configuration must not use links."
            else
                let attributes =
                    try
                        Some(File.GetAttributes path)
                    with
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException -> None

                match attributes with
                | None -> Ok fallback
                | Some attributes when attributes.HasFlag FileAttributes.Directory ->
                    Error "Project configuration must be a regular file."
                | Some _ ->
                    readText (fun () -> BoundedIO.readDirectFile 65_536 "project configuration" path)
                    |> Result.bind StrictJson.decode<ProjectConfigDto>
                    |> Result.bind (applyProject fallback)
