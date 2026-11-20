namespace Galatea.App

open System
open System.IO
open System.Text
open Galatea.Json

/// Permission mode and rules for the agent core. Only user and host configuration supply them.
type PermissionPolicy =
    { mode: Galatea.Agent.PermissionMode
      rules: Galatea.Agent.Rules }

module PermissionPolicy =
    let defaults =
        { mode = Galatea.Agent.PermissionMode.Default
          rules = Galatea.Agent.Permissions.empty }

type HostConfiguration =
    { model: ProviderConfiguration
      maxClients: int
      localRoot: string option
      localExcluded: string list
      mcp: McpMountOptions list
      sandbox: DockerSandboxConfig option
      permissions: PermissionPolicy
      plugins: string list }

/// Fixed host bounds. They protect memory, storage, and responsiveness and are not user configuration.
module HostLimits =
    // Bound simultaneous local clients.
    let maxClients = 32
    // Bound buffered provider responses.
    let providerResponseBytes = 4_194_304
    // Bound each MCP protocol message.
    let mcpMessageBytes = 4_194_304
    // Limit optional server activation latency.
    let mcpDiscoveryTimeout = TimeSpan.FromSeconds 30.
    // Limit one MCP invocation.
    let mcpCallTimeout = TimeSpan.FromMinutes 2.

type ModelDto =
    { kind: string
      model: string option
      base_url: string option
      key_env: string option
      auth_file: string option
      max_tokens: int64 option
      context_window: int64 option
      reasoning_effort: string option }

type LocalDto =
    { root: string option
      excluded: string list option }

type ToolsDto = { local: LocalDto option }

type McpAuthDto =
    { env: string option
      file: string option }

type McpMountDto =
    { prefix: string
      required: bool option
      auth: McpAuthDto option
      command: string option
      args: string list option
      url: string option }

type PermissionsDto =
    { mode: string option
      allow: string list option
      ask: string list option
      deny: string list option }

type ConfigDto =
    { model: ModelDto
      tools: ToolsDto option
      mcp: McpMountDto list option
      sandbox: DockerSandboxConfig option
      plugins: string list option
      permissions: PermissionsDto option }

type ProjectConfigDto =
    { model: string option
      reasoning_effort: string option }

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

    let private validateMap entries check =
        entries
        |> Option.defaultValue Map.empty
        |> Map.toList
        |> traverse check
        |> Result.map Map.ofList

    let private validateModel (model: ModelDto) =
        result {
            let! kind =
                ProviderKind.tryParse model.kind
                |> Result.mapError (fun _ -> "$.model.kind must be a known model dialect.")

            let subscription = ProviderKind.isSubscription kind
            let keyless = kind = ProviderKind.Stub || subscription

            let! key =
                match keyless, model.key_env with
                | true, Some _ -> fail "$.model.key_env" "is not used by this model."
                | true, None -> Ok None
                | false, Some name when isName name -> Ok(Some name)
                | false, Some _ -> fail "$.model.key_env" "must name an environment variable."
                | false, None -> fail "$.model.key_env" "is required."

            let! auth =
                match subscription, model.auth_file with
                | false, Some _ -> fail "$.model.auth_file" "is not used by this model."
                | false, None -> Ok None
                | true, file ->
                    let path = Option.defaultWith ChatGptCredentials.defaultAuthPath file
                    absolute "$.model.auth_file" path |> Result.map (fun () -> Some path)

            let baseUrl =
                model.base_url |> Option.defaultValue (ProviderKind.defaultBaseUrl kind)

            do!
                require
                    "$.model.base_url"
                    "must be an HTTP(S) endpoint without credentials, query, or fragment."
                    (httpUri baseUrl
                     |> Option.exists (fun uri -> uri.UserInfo = "" && uri.Query = "" && uri.Fragment = ""))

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
                  maxResponseBytes = HostLimits.providerResponseBytes }
        }

    let private validateMount (index: int) (mount: McpMountDto) =
        let path = $"$.mcp[%d{index}]"

        result {
            do!
                require
                    (path + ".prefix")
                    "must use 1 to 32 ASCII letters, digits, or underscores."
                    (isName mount.prefix && mount.prefix.Length <= 32)

            let! transport, auth =
                match mount.command, mount.url with
                | Some command, None ->
                    require (path + ".auth") "is only supported for HTTP MCP." mount.auth.IsNone
                    |> Result.map (fun () ->
                        McpMountTransport.Stdio(HostLimits.mcpMessageBytes, command, Option.defaultValue [] mount.args),
                        None)
                | None, Some url ->
                    result {
                        do! require (path + ".args") "is not accepted by HTTP MCP." mount.args.IsNone

                        do!
                            require
                                (path + ".url")
                                "must be HTTP(S) without embedded credentials or a fragment."
                                (httpUri url |> Option.exists (fun uri -> uri.UserInfo = "" && uri.Fragment = ""))

                        let! auth =
                            mount.auth
                            |> traverseOption (fun value ->
                                match value.env, value.file with
                                | Some name, None when not (String.IsNullOrWhiteSpace name) ->
                                    Ok(McpAuth.Environment name)
                                | None, Some file when Path.IsPathFullyQualified file -> Ok(McpAuth.File file)
                                | _ -> fail (path + ".auth") "needs one environment name or absolute token-file path.")

                        return McpMountTransport.Http(HostLimits.mcpMessageBytes, url), auth
                    }
                | _ -> fail path "needs exactly one of command or url."

            return
                { prefix = mount.prefix
                  required = mount.required |> Option.defaultValue false
                  auth = auth
                  transport = transport
                  discoveryTimeout = HostLimits.mcpDiscoveryTimeout
                  callTimeout = HostLimits.mcpCallTimeout }
        }

    let private validatePermissions (dto: PermissionsDto option) =
        let rules name (values: string list option) =
            values
            |> Option.defaultValue []
            |> List.indexed
            |> traverse (fun (index, text) ->
                Galatea.Agent.Rule.parse text
                |> Result.mapError (fun reason -> $"$.permissions.%s{name}[%d{index}] %s{reason}"))

        result {
            let! mode =
                match dto |> Option.bind _.mode with
                | None
                | Some "default" -> Ok Galatea.Agent.PermissionMode.Default
                | Some "acceptEdits" -> Ok Galatea.Agent.PermissionMode.AcceptEdits
                | Some "plan" -> Ok Galatea.Agent.PermissionMode.Plan
                | Some "auto" -> Ok Galatea.Agent.PermissionMode.Auto
                | Some "bypass" -> Ok Galatea.Agent.PermissionMode.Bypass
                | Some _ -> fail "$.permissions.mode" "must be default, acceptEdits, plan, auto, or bypass."

            let! allow = rules "allow" (dto |> Option.bind _.allow)
            let! ask = rules "ask" (dto |> Option.bind _.ask)
            let! deny = rules "deny" (dto |> Option.bind _.deny)

            return
                { mode = mode
                  rules =
                    { allow = allow
                      ask = ask
                      deny = deny } }
        }

    let private validate (dto: ConfigDto) : Result<HostConfiguration, string> =
        result {
            let! provider = validateModel dto.model
            let local = dto.tools |> Option.bind _.local
            let localRoot = local |> Option.bind _.root
            let excluded = local |> Option.bind _.excluded |> Option.defaultValue []
            do! optionalAbsolute "$.tools.local.root" localRoot

            for index, path in List.indexed excluded do
                do! absolute $"$.tools.local.excluded[%d{index}]" path

            let! sandbox =
                dto.sandbox
                |> traverseOption (fun value ->
                    result {
                        do! nonBlank "$.sandbox.cli" value.cli
                        do! nonBlank "$.sandbox.name" value.name
                        do! nonBlank "$.sandbox.workspace" value.workspace
                        do! absolute "$.sandbox.cli" value.cli
                        do! absolute "$.sandbox.workspace" value.workspace
                        return value
                    })

            let mountDtos = dto.mcp |> Option.defaultValue []
            do! require "$.mcp" "must activate at most 32 MCP mounts." (mountDtos.Length <= 32)
            let! mounts = mountDtos |> List.indexed |> traverse (fun (i, m) -> validateMount i m)

            do!
                require
                    "$.mcp"
                    "must use unique prefixes."
                    ((mounts |> List.map _.prefix |> Set.ofList |> Set.count) = mounts.Length)

            let plugins = dto.plugins |> Option.defaultValue []
            do! require "$.plugins" "must select at most 64 plugins." (plugins.Length <= 64)
            let! permissions = validatePermissions dto.permissions

            return
                { model = provider
                  maxClients = HostLimits.maxClients
                  plugins = plugins
                  sandbox = sandbox
                  permissions = permissions
                  mcp = mounts
                  localRoot = localRoot
                  localExcluded = excluded }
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
            $"Cannot load configuration at %s{path}: %s{detail} Fix this file, then restart Galatea.")

    let private validateSetting name =
        function
        | Some text when String.IsNullOrWhiteSpace text || Utf8.byteCount text > 256 ->
            fail ("$." + name) "must be nonempty and at most 256 UTF-8 bytes."
        | other -> Ok other

    let projectModel (applicationDirectory: string) (workingDirectory: string) (fallback: ProviderConfiguration) =
        result {
            do!
                require
                    "Project workdir"
                    "must be an existing absolute directory."
                    (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory)

            let projectDirectory = Path.Combine(Path.GetFullPath workingDirectory, ".galatea")
            let path = Path.Combine(projectDirectory, "config.json")

            if
                HostFilePath.samePath
                    (Path.TrimEndingDirectorySeparator(Path.GetFullPath applicationDirectory))
                    (Path.TrimEndingDirectorySeparator projectDirectory)
            then
                return fallback
            elif HostFileAuthority.containsLink path then
                return! Error "Project configuration must not use links."
            else
                let attributes =
                    try
                        Some(File.GetAttributes path)
                    with
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException -> None

                match attributes with
                | None -> return fallback
                | Some attributes when attributes.HasFlag FileAttributes.Directory ->
                    return! Error "Project configuration must be a regular file."
                | Some _ ->
                    let! raw = readText (fun () -> BoundedIO.readDirectFile 65_536 "project configuration" path)
                    let! dto = StrictJson.decode<ProjectConfigDto> raw
                    let! model = validateSetting "model" dto.model
                    let! effort = validateSetting "reasoning_effort" dto.reasoning_effort

                    return
                        { fallback with
                            model = Option.defaultValue fallback.model model
                            reasoningEffort = Option.orElse fallback.reasoningEffort effort }
        }
