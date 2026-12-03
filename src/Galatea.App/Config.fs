namespace Galatea.App

open System
open System.IO
open System.Runtime.CompilerServices
open System.Text
open Galatea.Protocol
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Tools

module internal PermissionModes =
    let private modes =
        [ Galatea.Agent.PermissionMode.Auto, SessionPermissionMode.Auto
          Galatea.Agent.PermissionMode.Ask, SessionPermissionMode.Ask
          Galatea.Agent.PermissionMode.Plan, SessionPermissionMode.Plan
          Galatea.Agent.PermissionMode.Bypass, SessionPermissionMode.Bypass ]

    let ofCore mode =
        modes |> List.find (fst >> (=) mode) |> snd

    let toCore mode =
        modes |> List.find (snd >> (=) mode) |> fst

/// Permission mode and rules for the agent core. Only user and host configuration supply them.
type PermissionPolicy =
    { mode: Galatea.Agent.PermissionMode
      allowUnsandboxed: bool
      rules: Galatea.Agent.Rules }

module PermissionPolicy =
    let defaults =
        { mode = Galatea.Agent.PermissionMode.Auto
          allowUnsandboxed = true
          rules = Galatea.Agent.Permissions.empty }

type HostConfiguration =
    { document: ConfigDto
      providers: Map<string, ProviderDefinition>
      classifierModel: ProviderConfiguration option
      passEnvironment: Set<string>
      model: ProviderConfiguration option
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

type ProjectConfigDto =
    { provider: string option
      model: string option
      reasoning_effort: string option }

type ProviderProfile =
    { name: string
      definition: ProviderDto
      max_tokens: int64
      context_window: int64
      reasoning_summary: string option }

module Config =
    open ResultWorkflow

    let internal storeDirectory directory = Path.Combine(directory, "agent")

    let private fail (path: string) (requirement: string) = Error(path + " " + requirement)

    let private require path requirement condition =
        if condition then Ok() else fail path requirement

    let private isName (value: string) =
        value <> ""
        && Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_') value

    let private environmentName (value: string) =
        isName value && (Char.IsAsciiLetter value[0] || value[0] = '_')

    let private absolute path (value: string) =
        require
            path
            "must be absolute and contain no NUL characters."
            (Path.IsPathFullyQualified value && not (value.Contains '\u0000'))

    let private httpUri (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, NonNull uri when uri.Scheme = "http" || uri.Scheme = "https" -> Some uri
        | _ -> None

    let private positive path (value: int64 option) fallback =
        match value with
        | None -> Ok fallback
        | Some amount when amount > 0L -> Ok amount
        | Some _ -> fail path "must be a positive integer."

    let private validateSetting path =
        function
        | Some text when String.IsNullOrWhiteSpace text || Utf8.byteCount text > 256 ->
            fail path "must be nonempty and at most 256 UTF-8 bytes."
        | other -> Ok other

    let private validateProvider path (provider: ProviderDto) =
        result {
            let! kind =
                ProviderKind.tryParse provider.kind
                |> Result.mapError (fun _ -> path + ".kind must be a known model dialect.")

            let! auth =
                match kind, provider.key_env, provider.key_file, provider.auth_file with
                | ProviderKind.ChatGpt, Some _, _, _ -> fail (path + ".key_env") "is not used by this provider."
                | ProviderKind.ChatGpt, _, Some _, _ -> fail (path + ".key_file") "is not used by this provider."
                | ProviderKind.ChatGpt, None, None, file ->
                    let file = Option.defaultWith ChatGptCredentials.defaultAuthPath file

                    absolute (path + ".auth_file") file
                    |> Result.map (fun () -> ProviderAuth.ChatGptAuthFile file)
                | _, _, _, Some _ -> fail (path + ".auth_file") "is not used by this provider."
                | _, Some name, None, None when environmentName name -> Ok(ProviderAuth.ApiKeyEnv name)
                | _, Some _, None, None -> fail (path + ".key_env") "must name an environment variable."
                | _, None, Some file, None ->
                    ApiKeyStore.validatePath file
                    |> Result.map ProviderAuth.ApiKeyFile
                    |> Result.mapError (fun reason -> path + ".key_file " + reason)
                | _ -> fail path "requires exactly one of key_env or key_file."

            let! baseUrl =
                match provider.base_url with
                | None -> Ok(ProviderKinds.defaultBaseUrl kind)
                | Some endpoint ->
                    ProviderKinds.normalizeEndpoint endpoint
                    |> ofOption (
                        path
                        + ".base_url must be an HTTP(S) endpoint without credentials, query, or fragment."
                    )

            do!
                require
                    (path + ".base_url")
                    "must be https://api.openai.com/v1 for chatgpt."
                    (not (ProviderKinds.isSubscription kind)
                     || ProviderKinds.isDefaultEndpoint kind baseUrl)

            return
                { kind = kind
                  baseUrl = baseUrl
                  auth = auth }
        }

    let private provider path name (providers: Map<string, ProviderDefinition>) =
        providers.TryFind name |> ofOption (path + " must name a configured provider.")

    let private validateSummary path kind =
        function
        | None -> Ok None
        | Some key ->
            ReasoningSummary.allowed kind
            |> List.tryFind (fun value -> value.key = key)
            |> Option.map Some
            |> ofOption (path + " is not supported by provider kind " + kind.key + ".")

    let private modelConfiguration name (definition: ProviderDefinition) model effort summary contextWindow maxTokens =
        { provider = name
          definition = definition
          model = model
          maxOutputTokens = maxTokens
          contextWindow = contextWindow
          reasoningEffort = effort
          reasoningSummary = summary
          maxResponseBytes = HostLimits.providerResponseBytes }

    let private validateModel providers path (model: ModelDto) =
        result {
            let! definition = provider (path + ".provider") model.provider providers
            let! _ = validateSetting (path + ".model") (Some model.model)
            let! effort = validateSetting (path + ".reasoning_effort") model.reasoning_effort
            let! summary = validateSummary (path + ".reasoning_summary") definition.kind model.reasoning_summary
            let! maxTokens = positive (path + ".max_tokens") model.max_tokens 8192L
            let! contextWindow = positive (path + ".context_window") model.context_window 128_000L

            do!
                require
                    (path + ".max_tokens")
                    "must leave room for input within context_window."
                    (maxTokens < contextWindow)

            return modelConfiguration model.provider definition model.model effort summary contextWindow maxTokens
        }

    let snapshotModel =
        Option.map (fun (model: ProviderConfiguration) ->
            let profile =
                { name = model.provider
                  definition =
                    { kind = model.kind.key
                      base_url = Some model.baseUrl
                      key_env = model.keyEnvironment
                      key_file = model.keyFile
                      auth_file = model.authFile }
                  max_tokens = model.maxOutputTokens
                  context_window = model.contextWindow
                  reasoning_summary = model.reasoningSummary |> Option.map _.key }

            HostJson.serialize profile)

    let private profiles =
        ConditionalWeakTable<
            string,
            Lazy<Result<ProviderProfile * ProviderDefinition * ReasoningSummary option, string>>
         >()

    let private readProfile raw =
        profiles
            .GetValue(
                raw,
                fun raw ->
                    lazy
                        (result {
                            let! profile = StrictJson.decode<ProviderProfile> raw
                            let! definition = validateProvider "$.provider" profile.definition

                            let! summary =
                                validateSummary "$.reasoning_summary" definition.kind profile.reasoning_summary

                            return profile, definition, summary
                        })
            )
            .Value

    let sessionModel (settings: Galatea.Agent.Settings) =
        settings.providerProfile
        |> traverseOption (fun raw ->
            readProfile raw
            |> Result.map (fun (profile, definition, summary) ->
                modelConfiguration
                    profile.name
                    definition
                    settings.model
                    settings.effort
                    summary
                    profile.context_window
                    profile.max_tokens))

    let secretEnvironment (config: HostConfiguration) =
        [ for KeyValue(_, definition) in config.providers do
              match definition.auth with
              | ProviderAuth.ApiKeyEnv name -> name
              | _ -> ()
          for mount in config.mcp do
              match mount.auth with
              | Some(McpAuth.Environment name) -> name
              | _ -> () ]
        |> List.map (fun name -> name.ToUpperInvariant())
        |> Set.ofList

    let private environmentNames path names =
        let names = defaultArg names []

        require
            path
            "must contain unique environment variable names."
            (List.forall environmentName names && (Set.ofList names).Count = names.Length)
        |> Result.map (fun () -> Set.ofList names)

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
                    result {
                        do! require (path + ".auth") "is only supported for HTTP MCP." mount.auth.IsNone

                        do!
                            require
                                (path + ".command")
                                "must be non-blank and contain no NUL characters."
                                (not (String.IsNullOrWhiteSpace command) && not (command.Contains '\u0000'))

                        let args = defaultArg mount.args []

                        do!
                            require
                                (path + ".args")
                                "must not contain NUL characters."
                                (List.forall (fun (arg: string) -> not (arg.Contains '\u0000')) args)

                        let! env = environmentNames (path + ".env") mount.env
                        return McpMountTransport.Stdio(HostLimits.mcpMessageBytes, command, args, env), None
                    }
                | None, Some url ->
                    result {
                        do! require (path + ".args") "is not accepted by HTTP MCP." mount.args.IsNone
                        do! require (path + ".env") "is not accepted by HTTP MCP." mount.env.IsNone

                        do!
                            require
                                (path + ".url")
                                "must be HTTP(S) without embedded credentials, a query, or a fragment."
                                (httpUri url
                                 |> Option.exists (fun uri -> uri.UserInfo = "" && uri.Query = "" && uri.Fragment = ""))

                        let! auth =
                            mount.auth
                            |> traverseOption (fun value ->
                                match value.env, value.file with
                                | Some name, None when environmentName name -> Ok(McpAuth.Environment name)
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
                    match SessionPermissionMode.tryOfKey key |> Option.map PermissionModes.toCore with
                    | Some mode -> Ok mode
                    | None -> fail "$.permissions.mode" "must be auto, ask, plan, or bypass."

            let! allow = rules "allow" (dto |> Option.bind _.allow)
            let! ask = rules "ask" (dto |> Option.bind _.ask)
            let! deny = rules "deny" (dto |> Option.bind _.deny)

            return
                { mode = mode
                  allowUnsandboxed =
                    dto
                    |> Option.bind _.allow_unsandboxed
                    |> Option.defaultValue PermissionPolicy.defaults.allowUnsandboxed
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

    let validate (dto: ConfigDto) : Result<HostConfiguration, string> =
        result {
            let! definitions =
                defaultArg dto.providers Map.empty
                |> Map.toList
                |> traverse (fun (name, definition) ->
                    result {
                        do!
                            require
                                "$.providers"
                                "names must use 1 to 64 ASCII letters, digits, underscores, or hyphens."
                                (AgentDirectory.validProviderName name)

                        let! validated = validateProvider ("$.providers." + name) definition
                        return name, validated
                    })

            let providers = Map.ofList definitions
            let! model = traverseOption (validateModel providers "$.model") dto.model
            let! classifier = traverseOption (validateModel providers "$.classifier_model") dto.classifier_model
            let! passEnv = environmentNames "$.shell.pass_env" (dto.shell |> Option.bind _.pass_env)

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
                { document = dto
                  providers = providers
                  model = model
                  classifierModel = classifier
                  passEnvironment = passEnv
                  maxClients = HostLimits.maxClients
                  permissions = permissions
                  hooks = hooks
                  mcp = mounts }
        }

    let parse (raw: string) : Result<HostConfiguration, string> =
        StrictJson.decode<ConfigDto> raw |> Result.bind validate

    /// Reads a bounded file as strict UTF-8. Only file-system and decoding failures become messages.
    let private readText read =
        BoundedIO.tryFile (fun () ->
            let bytes = read ()
            bytes, Utf8.decode bytes)
        |> Result.mapError _.Message

    let configurationPath directory = Path.Combine(directory, "config.json")

    let version (bytes: byte[]) =
        ContentDigest.compute bytes |> ContentDigest.toText

    let read directory =
        let path = configurationPath directory

        result {
            let! bytes, raw =
                readText (fun () -> BoundedIO.readDirectFile ClientLimits.maxObjectUtf8Bytes "configuration" path)

            let! configuration = parse raw
            return configuration, version bytes
        }
        |> Result.mapError (fun detail -> $"Cannot load configuration at %s{path}: %s{detail} Fix this file and retry.")

    let load directory = read directory |> Result.map fst

    let selectProvider (config: HostConfiguration) (fallback: ProviderConfiguration option) name model effort =
        result {
            let! definition = provider "$.provider" name config.providers

            let defaults =
                [ fallback; config.model ]
                |> List.choose id
                |> List.tryFind (fun model -> model.provider = name)

            let! model =
                model
                |> Option.orElseWith (fun () -> defaults |> Option.map _.model)
                |> Option.orElseWith (fun () -> fallback |> Option.map _.model)
                |> ofOption "Specify a model for the selected provider."

            let effort = defaultArg effort (defaults |> Option.bind _.reasoningEffort)
            let window = defaults |> Option.map _.contextWindow |> Option.defaultValue 128_000L
            let output = defaults |> Option.map _.maxOutputTokens |> Option.defaultValue 8192L

            let summary =
                [ fallback; config.model ]
                |> List.choose id
                |> List.tryFind (fun model -> model.provider = name && model.kind = definition.kind)
                |> Option.bind _.reasoningSummary

            return modelConfiguration name definition model effort summary window output
        }

    let selectModel config (fallback: ProviderConfiguration option) selection model effort =
        match selection with
        | None ->
            fallback
            |> Option.map (fun configured ->
                { configured with
                    model = defaultArg model configured.model
                    reasoningEffort = defaultArg effort configured.reasoningEffort })
            |> Ok
        | Some name -> selectProvider config fallback name model effort |> Result.map Some

    let projectModel (applicationDirectory: string) (workingDirectory: string) (config: HostConfiguration) =
        let fallback = config.model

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
                    let! _, raw = readText (fun () -> BoundedIO.readDirectFile 65_536 "project configuration" path)
                    let! dto = StrictJson.decode<ProjectConfigDto> raw
                    let! model = validateSetting "$.model" dto.model
                    let! effort = validateSetting "$.reasoning_effort" dto.reasoning_effort
                    return! selectModel config fallback dto.provider model (Option.map Some effort)
        }
