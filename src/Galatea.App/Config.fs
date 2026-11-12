namespace Galatea.App

open System
open System.IO
open System.Text
open Galatea.Core
open Galatea.Runtime

/// Shape of `model` in config.json.
type ModelDto =
    { kind: string
      model: string option
      base_url: string option
      key_env: string option
      auth_file: string option
      max_tokens: int64 option
      context_window: int64 option
      reasoning_effort: string option }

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
    let maxClients = 32
    let operationTimeout = TimeSpan.FromMinutes 2.
    let inlineResultBytes = 16_384L
    let providerResponseBytes = 4_194_304
    let modelEnvelopeBytes = 262_144
    let mcpMessageBytes = 4_194_304
    let mcpDiscoveryTimeout = TimeSpan.FromSeconds 30.
    let mcpCallTimeout = TimeSpan.FromMinutes 2.

module Config =
    open ResultWorkflow

    let private fail (path: string) (requirement: string) = Error(path + " " + requirement)

    let private require path requirement condition =
        if condition then Ok() else fail path requirement

    let private isName (value: string) =
        value <> ""
        && Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_') value

    let private absolute path (value: string) =
        require path "must be absolute." (Path.IsPathFullyQualified value)

    let private optionalAbsolute path =
        Option.map (absolute path) >> Option.defaultValue (Ok())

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

    let private nonnegative path =
        function
        | Some bytes when bytes < 0L -> fail path "must be nonnegative."
        | other -> Ok other

    let private validateModel (model: ModelDto) =
        result {
            let! kind =
                ProviderKind.tryParse model.kind
                |> Result.mapError (fun _ -> "$.model.kind must be a known model dialect.")

            let subscription = ProviderKind.isSubscription kind
            let keyless = kind = ProviderKind.Stub || subscription

            let! key =
                match model.key_env with
                | Some _ when keyless -> fail "$.model.key_env" "is not used by this model."
                | Some name ->
                    require "$.model.key_env" "must name an environment variable." (isName name)
                    |> Result.map (fun () -> Some name)
                | None when keyless -> Ok None
                | None -> fail "$.model.key_env" "is required."

            let! auth =
                match model.auth_file, subscription with
                | Some _, false -> fail "$.model.auth_file" "is not used by this model."
                | None, false -> Ok None
                | file, true ->
                    let path = file |> Option.defaultWith ChatGptCredentials.defaultAuthPath
                    absolute "$.model.auth_file" path |> Result.map (fun () -> Some path)

            let baseUrl =
                model.base_url |> Option.defaultValue (ProviderKind.defaultBaseUrl kind)

            match httpUri baseUrl with
            | Some uri when uri.UserInfo = "" && uri.Query = "" && uri.Fragment = "" -> ()
            | _ ->
                return! fail "$.model.base_url" "must be an HTTP(S) endpoint without credentials, query, or fragment."

            let baseUrl = baseUrl.TrimEnd('/')

            do!
                require
                    "$.model.base_url"
                    "must be https://api.openai.com/v1 for openai-chatgpt; private Codex and custom endpoints are not supported."
                    (not subscription || baseUrl = ChatGptOAuth.resource)

            let! name =
                match kind, model.model with
                | ProviderKind.Stub, _ -> Ok "stub"
                | _, Some name when not (String.IsNullOrWhiteSpace name) -> Ok name
                | _ -> fail "$.model.model" "is required."

            let! maxTokens = positive "$.model.max_tokens" model.max_tokens 8192L
            let! contextWindow = positive "$.model.context_window" model.context_window 128_000L

            do!
                require
                    "$.model.max_tokens"
                    "must leave room for input within context_window."
                    (maxTokens < contextWindow)

            return
                { kind = kind
                  model = name
                  baseUrl = baseUrl
                  keyEnvironment = key
                  authFile = auth
                  maxOutputTokens = maxTokens
                  contextWindow = contextWindow
                  reasoningEffort = model.reasoning_effort
                  maxResponseBytes = HostLimits.providerResponseBytes
                  maxEnvelopeBytes = HostLimits.modelEnvelopeBytes }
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
                        ((name <> "shell" && name <> UserQuestions.toolName)
                         || mode = ToolAccess.Allow
                         || mode = ToolAccess.Deny)

                return name, mode
            })
        |> Result.map Map.ofList

    let private validateApproval =
        function
        | None
        | Some "model" -> Ok ApprovalMode.Model
        | Some "user" -> Ok ApprovalMode.User
        | Some _ -> fail "$.tools.approval" "must be model or user."

    let private validateLocal (local: LocalDto option) =
        result {
            let notes = local |> Option.bind _.notes
            let root = local |> Option.bind _.root
            let excluded = local |> Option.bind _.excluded |> Option.defaultValue []
            do! optionalAbsolute "$.tools.local.notes" notes
            do! optionalAbsolute "$.tools.local.root" root

            for index, path in List.indexed excluded do
                do! absolute (sprintf "$.tools.local.excluded[%d]" index) path

            return local |> Option.bind _.enabled |> Option.defaultValue true, notes, root, excluded
        }

    let private validateSandbox =
        traverseOption (fun (value: SandboxDto) ->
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

    let private validateMount (index: int) (mount: McpMountDto) =
        let path = sprintf "$.mcp[%d]" index

        result {
            do!
                require
                    (path + ".prefix")
                    "must use 1 to 32 ASCII letters, digits, or underscores."
                    (isName mount.prefix && mount.prefix.Length <= 32)

            let! transport =
                match mount.command, mount.url with
                | Some command, None ->
                    Ok(
                        McpMountTransport.Stdio(
                            HostLimits.mcpMessageBytes,
                            command,
                            mount.args |> Option.defaultValue []
                        )
                    )
                | None, Some url ->
                    result {
                        do! require (path + ".args") "is not accepted by HTTP MCP." mount.args.IsNone

                        match httpUri url with
                        | Some uri when uri.UserInfo = "" && uri.Fragment = "" -> ()
                        | _ ->
                            return! fail (path + ".url") "must be HTTP(S) without embedded credentials or a fragment."

                        return McpMountTransport.Http(HostLimits.mcpMessageBytes, url)
                    }
                | _ -> fail path "needs exactly one of command or url."

            let! auth =
                mount.auth
                |> traverseOption (fun value ->
                    let authPath = path + ".auth"

                    result {
                        do!
                            require
                                authPath
                                "is only supported for HTTP MCP."
                                (match transport with
                                 | McpMountTransport.Stdio _ -> false
                                 | McpMountTransport.Http _ -> true)

                        match value.env, value.file with
                        | Some name, None when not (String.IsNullOrWhiteSpace name) -> return McpAuth.Environment name
                        | None, Some file when Path.IsPathFullyQualified file -> return McpAuth.File file
                        | _ -> return! fail authPath "needs one environment name or absolute token-file path."
                    })

            return
                { prefix = mount.prefix
                  required = mount.required |> Option.defaultValue false
                  auth = auth
                  transport = transport
                  discoveryTimeout = HostLimits.mcpDiscoveryTimeout
                  callTimeout = HostLimits.mcpCallTimeout }
        }

    let private validateMcp (mounts: McpMountDto list option) =
        result {
            let mounts = mounts |> Option.defaultValue []
            do! require "$.mcp" "must activate at most 32 MCP mounts." (mounts.Length <= 32)
            let! validated = mounts |> List.indexed |> traverse (fun (i, m) -> validateMount i m)

            do!
                require
                    "$.mcp"
                    "must use unique prefixes."
                    ((validated |> List.map _.prefix |> Set.ofList |> Set.count) = validated.Length)

            return validated
        }

    let private validatePresets (provider: ProviderConfiguration) (presets: Map<string, PresetDto> option) =
        presets
        |> Option.defaultValue Map.empty
        |> Map.toList
        |> traverse (fun (name, preset) ->
            let path = "$.presets." + name

            result {
                do! nonBlank "$.presets" name

                do!
                    require
                        (path + ".model")
                        "must select a model on the configured provider."
                        (preset.model
                         |> Option.forall (fun model ->
                             not (String.IsNullOrWhiteSpace model)
                             && (provider.kind <> ProviderKind.Stub || model = "stub")))

                do! optionalAbsolute (path + ".workdir") preset.workdir

                return
                    name,
                    { model = preset.model
                      reasoningEffort = preset.reasoning_effort
                      tools = preset.tools
                      workingDirectory = preset.workdir }
            })
        |> Result.map Map.ofList

    let private validate (dto: ConfigDto) : Result<HostConfiguration, string> =
        result {
            let! provider = validateModel dto.model
            let! historyBytes = nonnegative "$.limits.max_history_bytes" (dto.limits |> Option.bind _.max_history_bytes)
            let! contentBytes = nonnegative "$.limits.max_content_bytes" (dto.limits |> Option.bind _.max_content_bytes)
            let! access = validateAuthorization (dto.tools |> Option.bind _.authorization)
            let! approval = validateApproval (dto.tools |> Option.bind _.approval)
            let! localEnabled, notesRoot, localRoot, excluded = validateLocal (dto.tools |> Option.bind _.local)
            let! sandbox = validateSandbox dto.sandbox
            let! mounts = validateMcp dto.mcp
            let plugins = dto.plugins |> Option.defaultValue []
            do! require "$.plugins" "must select at most 64 plugins." (plugins.Length <= 64)
            let! presets = validatePresets provider dto.presets

            return
                { context =
                    { windowTokens = provider.contextWindow
                      thresholdTokens =
                        min
                            (provider.contextWindow / 4L * 3L + provider.contextWindow % 4L * 3L / 4L)
                            (provider.contextWindow - provider.maxOutputTokens) }
                  model = provider
                  presets = presets
                  maxClients = HostLimits.maxClients
                  limits =
                    { ExecutionLimits.defaults with
                        maxOutputTokens = provider.maxOutputTokens }
                  plugins = plugins
                  sandbox = sandbox
                  toolAccess = access
                  hostExecution = dto.tools |> Option.bind _.host_execution |> Option.defaultValue false
                  reviewLimits = ApprovalLimits.defaults
                  approvalMode = approval
                  mcp = mounts
                  notesRoot = notesRoot
                  localRoot = localRoot
                  localEnabled = localEnabled
                  localExcluded = excluded
                  historyBytes = historyBytes
                  contentBytes = contentBytes
                  operationTimeout = HostLimits.operationTimeout
                  inlineResultBytes = HostLimits.inlineResultBytes }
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

    let private validateSetting name =
        function
        | Some text when String.IsNullOrWhiteSpace text || Utf8.byteCount text > 256 ->
            fail ("$." + name) "must be nonempty and at most 256 UTF-8 bytes."
        | other -> Ok other

    let projectModel (applicationDirectory: string) (workingDirectory: string) (fallback: ProviderConfiguration) =
        if not (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory) then
            Error "Project workdir must be an existing absolute directory."
        else
            let projectDirectory = Path.Combine(Path.GetFullPath workingDirectory, ".galatea")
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
                    |> Result.bind (fun dto ->
                        result {
                            let! model = validateSetting "model" dto.model
                            let! effort = validateSetting "reasoning_effort" dto.reasoning_effort

                            return
                                { fallback with
                                    model = model |> Option.defaultValue fallback.model
                                    reasoningEffort = effort |> Option.orElse fallback.reasoningEffort }
                        })
