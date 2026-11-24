namespace Galatea.App

open System
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Protocol
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Tools

module internal PermissionModes =
    let private modes =
        [ Galatea.Agent.PermissionMode.Auto, SessionPermissionMode.Auto
          Galatea.Agent.PermissionMode.Ask, SessionPermissionMode.Ask
          Galatea.Agent.PermissionMode.Bypass, SessionPermissionMode.Bypass ]

    let ofCore mode =
        modes |> List.find (fst >> (=) mode) |> snd

    let toCore mode =
        modes |> List.find (snd >> (=) mode) |> fst

    let tryParse key =
        modes
        |> List.tryPick (fun (mode, wire) -> if wire.key = key then Some mode else None)

/// Permission mode and rules for the agent core. Only user and host configuration supply them.
type PermissionPolicy =
    { mode: Galatea.Agent.PermissionMode
      rules: Galatea.Agent.Rules }

module PermissionPolicy =
    let defaults =
        { mode = Galatea.Agent.PermissionMode.Auto
          rules = Galatea.Agent.Permissions.empty }

type HostConfiguration =
    { model: ProviderConfiguration option
      maxClients: int
      mcp: McpMountOptions list
      hooks: HooksConfiguration
      permissions: PermissionPolicy }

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

type HookCommandDto =
    { matcher: string option
      command: string
      timeout_ms: int64 option }

type HooksDto =
    { pre_tool_use: HookCommandDto list option
      post_tool_use: HookCommandDto list option
      stop: HookCommandDto list option }

type ConfigDto =
    { model: ModelDto option
      mcp: McpMountDto list option
      permissions: PermissionsDto option
      hooks: HooksDto option }

type ProjectConfigDto =
    { model: string option
      reasoning_effort: string option }

module Config =
    open ResultWorkflow

    let internal storeDirectory directory = Path.Combine(directory, "agent")

    let private fail (path: string) (requirement: string) = Error(path + " " + requirement)

    let private require path requirement condition =
        if condition then Ok() else fail path requirement

    let private isName (value: string) =
        value <> ""
        && Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_') value

    let private absolute path (value: string) =
        require path "must be absolute." (Path.IsPathFullyQualified value)

    let private httpUri (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, NonNull uri when uri.Scheme = "http" || uri.Scheme = "https" -> Some uri
        | _ -> None

    let private positive path (value: int64 option) fallback =
        match value with
        | None -> Ok fallback
        | Some amount when amount > 0L -> Ok amount
        | Some _ -> fail path "must be a positive integer."

    let private validateModel (model: ModelDto) =
        result {
            let! kind =
                ProviderKind.tryParse model.kind
                |> Result.mapError (fun _ -> "$.model.kind must be a known model dialect.")

            let subscription = ProviderKinds.isSubscription kind

            let! auth =
                match kind, model.key_env, model.auth_file with
                | ProviderKind.ChatGpt, Some _, _ -> fail "$.model.key_env" "is not used by this model."
                | ProviderKind.ChatGpt, None, file ->
                    let path = Option.defaultWith ChatGptCredentials.defaultAuthPath file

                    absolute "$.model.auth_file" path
                    |> Result.map (fun () -> ProviderAuth.ChatGptAuthFile path)
                | _, None, _ -> fail "$.model.key_env" "is required."
                | _, Some name, _ when not (isName name) -> fail "$.model.key_env" "must name an environment variable."
                | _, Some _, Some _ -> fail "$.model.auth_file" "is not used by this model."
                | _, Some name, None -> Ok(ProviderAuth.ApiKeyEnv name)

            let baseUrl =
                model.base_url |> Option.defaultValue (ProviderKinds.defaultBaseUrl kind)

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
                    "must be https://api.openai.com/v1 for chatgpt; private Codex and custom endpoints are not supported."
                    (not subscription || baseUrl = ChatGptOAuth.resource)

            let! name =
                match model.model with
                | Some name when not (String.IsNullOrWhiteSpace name) -> Ok name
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
                  auth = auth
                  maxOutputTokens = maxTokens
                  contextWindow = contextWindow
                  reasoningEffort = model.reasoning_effort
                  maxResponseBytes = HostLimits.providerResponseBytes }
        }

    let private profileJson =
        JsonSerializerOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)

    let snapshotModel =
        Option.map (fun (model: ProviderConfiguration) ->
            let dto =
                { kind = model.kind.key
                  model = Some model.model
                  base_url = Some model.baseUrl
                  key_env = model.keyEnvironment
                  auth_file = model.authFile
                  max_tokens = Some model.maxOutputTokens
                  context_window = Some model.contextWindow
                  reasoning_effort = model.reasoningEffort }

            JsonSerializer.Serialize(dto, profileJson))

    let sessionModel (settings: Galatea.Agent.Settings) =
        settings.providerProfile
        |> Option.map (fun profile ->
            StrictJson.decode<ModelDto> profile
            |> Result.bind validateModel
            |> Result.defaultWith invalidOp)

    let secretEnvironment (config: HostConfiguration) =
        [ yield! config.model |> Option.bind _.keyEnvironment |> Option.toList
          for mount in config.mcp do
              match mount.auth with
              | Some(McpAuth.Environment name) -> name
              | _ -> () ]
        |> List.map (fun name -> name.ToUpperInvariant())
        |> Set.ofList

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
                | None -> Ok Galatea.Agent.PermissionMode.Auto
                | Some key ->
                    match PermissionModes.tryParse key with
                    | Some mode -> Ok mode
                    | None -> fail "$.permissions.mode" "must be auto, ask, or bypass."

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

    let private validateHooks dto =
        let commands name allowMatcher entries =
            entries
            |> Option.defaultValue []
            |> List.indexed
            |> traverse (fun (index, hook: HookCommandDto) ->
                result {
                    let path = $"$.hooks.%s{name}[%d{index}]"
                    let timeout = defaultArg hook.timeout_ms 15_000L

                    do!
                        require
                            (path + ".command")
                            "must be non-blank and contain no NUL characters."
                            (not (String.IsNullOrWhiteSpace hook.command)
                             && not (hook.command.Contains '\u0000'))

                    do!
                        require
                            (path + ".timeout_ms")
                            "must be between 1 and 300000."
                            (timeout >= 1L && timeout <= 300_000L)

                    match hook.matcher with
                    | Some matcher ->
                        do! require (path + ".matcher") "is only allowed on tool hooks." allowMatcher
                        do! require (path + ".matcher") "must be non-blank." (not (String.IsNullOrWhiteSpace matcher))
                    | None -> ()

                    return
                        { matcher = hook.matcher
                          command = hook.command
                          timeoutMs = int timeout }
                })

        match dto with
        | None -> Ok HooksConfiguration.empty
        | Some hooks ->
            result {
                let! pre = commands "pre_tool_use" true hooks.pre_tool_use
                let! post = commands "post_tool_use" true hooks.post_tool_use
                let! stop = commands "stop" false hooks.stop

                return
                    { preToolUse = pre
                      postToolUse = post
                      stop = stop }
            }

    let private validate (dto: ConfigDto) : Result<HostConfiguration, string> =
        result {
            let! provider = traverseOption validateModel dto.model

            let mountDtos = dto.mcp |> Option.defaultValue []
            do! require "$.mcp" "must activate at most 32 MCP mounts." (mountDtos.Length <= 32)
            let! mounts = mountDtos |> List.indexed |> traverse (fun (i, m) -> validateMount i m)

            do!
                require
                    "$.mcp"
                    "must use unique prefixes."
                    ((mounts |> List.map _.prefix |> Set.ofList |> Set.count) = mounts.Length)

            let! permissions = validatePermissions dto.permissions
            let! hooks = validateHooks dto.hooks

            return
                { model = provider
                  maxClients = HostLimits.maxClients
                  permissions = permissions
                  hooks = hooks
                  mcp = mounts }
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
        |> Result.mapError (fun detail -> $"Cannot load configuration at %s{path}: %s{detail} Fix this file and retry.")

    let private validateSetting name =
        function
        | Some text when String.IsNullOrWhiteSpace text || Utf8.byteCount text > 256 ->
            fail ("$." + name) "must be nonempty and at most 256 UTF-8 bytes."
        | other -> Ok other

    let projectModel
        (applicationDirectory: string)
        (workingDirectory: string)
        (fallback: ProviderConfiguration option)
        =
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
            elif HostFilePath.containsLink path then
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
                        fallback
                        |> Option.map (fun configured ->
                            { configured with
                                model = Option.defaultValue configured.model model
                                reasoningEffort = Option.orElse configured.reasoningEffort effort })
        }
