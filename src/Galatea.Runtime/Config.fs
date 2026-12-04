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
        [
            Galatea.Agent.PermissionMode.Auto, SessionPermissionMode.Auto
            Galatea.Agent.PermissionMode.Ask, SessionPermissionMode.Ask
            Galatea.Agent.PermissionMode.Plan, SessionPermissionMode.Plan
            Galatea.Agent.PermissionMode.Bypass, SessionPermissionMode.Bypass
        ]

    let ofCore mode =
        modes |> List.find (fst >> (=) mode) |> snd

    let toCore mode =
        modes |> List.find (snd >> (=) mode) |> fst

/// Permission mode and rules for the agent core. Only user and host configuration supply them.
type PermissionPolicy =
    {
        mode: Galatea.Agent.PermissionMode
        allowUnsandboxed: bool
        rules: Galatea.Agent.Rules
    }

module PermissionPolicy =
    let defaults =
        {
            mode = Galatea.Agent.PermissionMode.Auto
            allowUnsandboxed = true
            rules = Galatea.Agent.Permissions.empty
        }

type HostConfiguration =
    {
        document: ConfigDto
        providers: Map<string, ProviderDefinition>
        classifierModel: ProviderConfiguration option
        passEnvironment: Set<string>
        model: ProviderConfiguration option
        maxClients: int
        mcp: McpMountOptions list
        hooks: HooksConfiguration
        permissions: PermissionPolicy
    }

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
    {
        provider: string option
        model: string option
        reasoning_effort: string option
    }

type ProviderProfile =
    {
        name: string
        definition: ProviderDto
        max_tokens: int64
        context_window: int64
        context_window_auto: bool option
        reasoning_summary: string option
    }

module Config =
    open ResultWorkflow

    let private providerFile: JsonCodec.Codec<ProviderDto> =
        JsonCodec.record (fun kind base_url key_env key_file auth_file ->
            {
                kind = kind
                base_url = base_url
                key_env = key_env
                key_file = key_file
                auth_file = auth_file
            })
        |> JsonCodec.req "kind" JsonCodec.string (fun (value: ProviderDto) -> value.kind)
        |> JsonCodec.opt "base_url" JsonCodec.string _.base_url
        |> JsonCodec.opt "key_env" JsonCodec.string _.key_env
        |> JsonCodec.opt "key_file" JsonCodec.string _.key_file
        |> JsonCodec.opt "auth_file" JsonCodec.string _.auth_file
        |> JsonCodec.objectCodec

    let private modelFile: JsonCodec.Codec<ModelDto> =
        JsonCodec.record (fun provider model max_tokens context_window reasoning_effort reasoning_summary ->
            {
                provider = provider
                model = model
                max_tokens = max_tokens
                context_window = context_window
                reasoning_effort = reasoning_effort
                reasoning_summary = reasoning_summary
            })
        |> JsonCodec.req "provider" JsonCodec.string (fun (value: ModelDto) -> value.provider)
        |> JsonCodec.req "model" JsonCodec.string _.model
        |> JsonCodec.opt "max_tokens" JsonCodec.int64 _.max_tokens
        |> JsonCodec.opt "context_window" JsonCodec.int64 _.context_window
        |> JsonCodec.opt "reasoning_effort" JsonCodec.string _.reasoning_effort
        |> JsonCodec.opt "reasoning_summary" JsonCodec.string _.reasoning_summary
        |> JsonCodec.objectCodec

    let private authFile: JsonCodec.Codec<McpAuthDto> =
        JsonCodec.record (fun env file -> { env = env; file = file })
        |> JsonCodec.opt "env" JsonCodec.string (fun (value: McpAuthDto) -> value.env)
        |> JsonCodec.opt "file" JsonCodec.string _.file
        |> JsonCodec.objectCodec

    let private mountFile: JsonCodec.Codec<McpMountDto> =
        JsonCodec.record (fun prefix required auth command args env url ->
            {
                prefix = prefix
                required = required
                auth = auth
                command = command
                args = args
                env = env
                url = url
            })
        |> JsonCodec.req "prefix" JsonCodec.string (fun (value: McpMountDto) -> value.prefix)
        |> JsonCodec.opt "required" JsonCodec.bool _.required
        |> JsonCodec.opt "auth" authFile _.auth
        |> JsonCodec.opt "command" JsonCodec.string _.command
        |> JsonCodec.opt "args" (JsonCodec.list JsonCodec.string) _.args
        |> JsonCodec.opt "env" (JsonCodec.list JsonCodec.string) _.env
        |> JsonCodec.opt "url" JsonCodec.string _.url
        |> JsonCodec.objectCodec

    let private permissionFile: JsonCodec.Codec<PermissionsDto> =
        JsonCodec.record (fun mode allow_unsandboxed allow ask deny ->
            {
                mode = mode
                allow_unsandboxed = allow_unsandboxed
                allow = allow
                ask = ask
                deny = deny
            })
        |> JsonCodec.opt "mode" JsonCodec.string (fun (value: PermissionsDto) -> value.mode)
        |> JsonCodec.opt "allow_unsandboxed" JsonCodec.bool _.allow_unsandboxed
        |> JsonCodec.opt "allow" (JsonCodec.list JsonCodec.string) _.allow
        |> JsonCodec.opt "ask" (JsonCodec.list JsonCodec.string) _.ask
        |> JsonCodec.opt "deny" (JsonCodec.list JsonCodec.string) _.deny
        |> JsonCodec.objectCodec

    let private hookFile: JsonCodec.Codec<HookCommandDto> =
        JsonCodec.record (fun matcher command timeout_ms ->
            {
                matcher = matcher
                command = command
                timeout_ms = timeout_ms
            })
        |> JsonCodec.opt "matcher" JsonCodec.string (fun (value: HookCommandDto) -> value.matcher)
        |> JsonCodec.req "command" JsonCodec.string _.command
        |> JsonCodec.opt "timeout_ms" JsonCodec.int64 _.timeout_ms
        |> JsonCodec.objectCodec

    let private hooksFile: JsonCodec.Codec<HooksDto> =
        JsonCodec.record (fun pre_tool_use post_tool_use stop ->
            {
                pre_tool_use = pre_tool_use
                post_tool_use = post_tool_use
                stop = stop
            })
        |> JsonCodec.opt "pre_tool_use" (JsonCodec.list hookFile) (fun (value: HooksDto) -> value.pre_tool_use)
        |> JsonCodec.opt "post_tool_use" (JsonCodec.list hookFile) _.post_tool_use
        |> JsonCodec.opt "stop" (JsonCodec.list hookFile) _.stop
        |> JsonCodec.objectCodec

    let private shellFile: JsonCodec.Codec<ShellDto> =
        JsonCodec.record (fun pass_env -> { pass_env = pass_env })
        |> JsonCodec.opt "pass_env" (JsonCodec.list JsonCodec.string) (fun (value: ShellDto) -> value.pass_env)
        |> JsonCodec.objectCodec

    let internal documentFile: JsonCodec.Codec<ConfigDto> =
        JsonCodec.record (fun providers model classifier_model shell mcp permissions hooks ->
            {
                providers = providers
                model = model
                classifier_model = classifier_model
                shell = shell
                mcp = mcp
                permissions = permissions
                hooks = hooks
            })
        |> JsonCodec.opt "providers" (JsonCodec.map providerFile) (fun (value: ConfigDto) -> value.providers)
        |> JsonCodec.opt "model" modelFile _.model
        |> JsonCodec.opt "classifier_model" modelFile _.classifier_model
        |> JsonCodec.opt "shell" shellFile _.shell
        |> JsonCodec.opt "mcp" (JsonCodec.list mountFile) _.mcp
        |> JsonCodec.opt "permissions" permissionFile _.permissions
        |> JsonCodec.opt "hooks" hooksFile _.hooks
        |> JsonCodec.objectCodec

    let private projectFile: JsonCodec.Codec<ProjectConfigDto> =
        JsonCodec.record (fun provider model effort ->
            {
                provider = provider
                model = model
                reasoning_effort = effort
            })
        |> JsonCodec.opt "provider" JsonCodec.string _.provider
        |> JsonCodec.opt "model" JsonCodec.string _.model
        |> JsonCodec.opt "reasoning_effort" JsonCodec.string _.reasoning_effort
        |> JsonCodec.objectCodec

    let private profileFile: JsonCodec.Codec<ProviderProfile> =
        JsonCodec.record (fun name definition max_tokens context_window context_window_auto reasoning_summary ->
            {
                name = name
                definition = definition
                max_tokens = max_tokens
                context_window = context_window
                context_window_auto = context_window_auto
                reasoning_summary = reasoning_summary
            })
        |> JsonCodec.req "name" JsonCodec.string (fun (value: ProviderProfile) -> value.name)
        |> JsonCodec.req "definition" providerFile _.definition
        |> JsonCodec.req "max_tokens" JsonCodec.int64 _.max_tokens
        |> JsonCodec.req "context_window" JsonCodec.int64 _.context_window
        |> JsonCodec.opt "context_window_auto" JsonCodec.bool _.context_window_auto
        |> JsonCodec.opt "reasoning_summary" JsonCodec.string _.reasoning_summary
        |> JsonCodec.objectCodec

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
                {
                    kind = kind
                    baseUrl = baseUrl
                    auth = auth
                }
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
        {
            provider = name
            definition = definition
            model = model
            maxOutputTokens = maxTokens
            window = contextWindow
            reasoningEffort = effort
            reasoningSummary = summary
            maxResponseBytes = HostLimits.providerResponseBytes
        }

    let offlineWindow _ _ : int64 option = None

    let private resolvedWindow lookup (definition: ProviderDefinition) slug explicit =
        match explicit with
        | Some n -> ContextWindow.Explicit n
        | None ->
            lookup definition slug
            |> Option.defaultWith (fun () -> ModelWindows.officialDefault definition.kind definition.baseUrl slug)
            |> ContextWindow.Automatic

    let private validateLimits path (model: ProviderConfiguration) =
        result {
            do! require (path + ".context_window") "must be a positive integer." (model.contextWindow > 0L)
            do! require (path + ".max_tokens") "must be a positive integer." (model.maxOutputTokens > 0L)

            do!
                require
                    (path + ".max_tokens")
                    "must leave room for input within context_window."
                    (model.maxOutputTokens < model.contextWindow)

            return model
        }

    let private explicitWindow (model: ProviderConfiguration) =
        match model.window with
        | ContextWindow.Explicit n -> Some n
        | ContextWindow.Automatic _ -> None

    let previewWindow lookup (model: ProviderConfiguration) =
        (resolvedWindow lookup model.definition model.model (explicitWindow model)).value

    let refreshWindow lookup model =
        { model with
            window = resolvedWindow lookup model.definition model.model (explicitWindow model)
        }
        |> validateLimits "$.model"

    let private validateModel providers path (model: ModelDto) =
        result {
            let! definition = provider (path + ".provider") model.provider providers
            let! _ = validateSetting (path + ".model") (Some model.model)
            let! effort = validateSetting (path + ".reasoning_effort") model.reasoning_effort

            let! summary =
                validateSummary (path + ".reasoning_summary") definition.kind model.reasoning_summary

            let maxTokens = defaultArg model.max_tokens ModelWindows.defaultOutput

            let window =
                resolvedWindow offlineWindow definition model.model model.context_window

            return!
                modelConfiguration model.provider definition model.model effort summary window maxTokens
                |> validateLimits path
        }

    let snapshotModel =
        Option.map (fun (model: ProviderConfiguration) ->
            let profile =
                {
                    name = model.provider
                    definition =
                        {
                            kind = model.kind.key
                            base_url = Some model.baseUrl
                            key_env = model.keyEnvironment
                            key_file = model.keyFile
                            auth_file = model.authFile
                        }
                    max_tokens = model.maxOutputTokens
                    context_window_auto = if (explicitWindow model).IsNone then Some true else None
                    context_window = model.contextWindow
                    reasoning_summary = model.reasoningSummary |> Option.map _.key
                }

            JsonCodec.encodeToString profileFile profile)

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
                            let! profile = JsonCodec.decodeText profileFile raw |> Result.mapError string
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
                    (if profile.context_window_auto = Some true then
                         ContextWindow.Automatic profile.context_window
                     else
                         ContextWindow.Explicit profile.context_window)
                    profile.max_tokens))

    let secretEnvironment (config: HostConfiguration) =
        [
            for KeyValue(_, definition) in config.providers do
                match definition.auth with
                | ProviderAuth.ApiKeyEnv name -> name
                | _ -> ()
            for mount in config.mcp do
                match mount.auth with
                | Some(McpAuth.Environment name) -> name
                | _ -> ()
        ]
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
                {
                    prefix = mount.prefix
                    required = mount.required |> Option.defaultValue false
                    auth = auth
                    transport = transport
                    discoveryTimeout = HostLimits.mcpDiscoveryTimeout
                    callTimeout = HostLimits.mcpCallTimeout
                }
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
                {
                    mode = mode
                    allowUnsandboxed =
                        dto
                        |> Option.bind _.allow_unsandboxed
                        |> Option.defaultValue PermissionPolicy.defaults.allowUnsandboxed
                    rules =
                        {
                            allow = allow
                            ask = ask
                            deny = deny
                        }
                }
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
                        {
                            matcher = hook.matcher
                            command = hook.command
                            timeoutMs = int timeout
                        }
                })

        match dto with
        | None -> Ok HooksConfiguration.empty
        | Some hooks ->
            result {
                let! pre = commands "pre_tool_use" true hooks.pre_tool_use
                let! post = commands "post_tool_use" true hooks.post_tool_use
                let! stop = commands "stop" false hooks.stop

                return
                    {
                        preToolUse = pre
                        postToolUse = post
                        stop = stop
                    }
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

            let! classifier =
                traverseOption (validateModel providers "$.classifier_model") dto.classifier_model

            let! passEnv =
                environmentNames "$.shell.pass_env" (dto.shell |> Option.bind _.pass_env)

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
                {
                    document = dto
                    providers = providers
                    model = model
                    classifierModel = classifier
                    passEnvironment = passEnv
                    maxClients = HostLimits.maxClients
                    permissions = permissions
                    hooks = hooks
                    mcp = mounts
                }
        }

    let parse (raw: string) : Result<HostConfiguration, string> =
        JsonCodec.decodeText documentFile raw
        |> Result.mapError string
        |> Result.bind validate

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

    let private inheritedWindow fallback (config: HostConfiguration) name definition =
        fallback
        |> Option.bind explicitWindow
        |> Option.orElseWith (fun () ->
            config.model
            |> Option.filter (fun saved -> saved.provider = name && saved.definition = definition)
            |> Option.bind explicitWindow)

    let private providerDefaults
        lookup
        (config: HostConfiguration)
        (fallback: ProviderConfiguration option)
        name
        model
        effort
        =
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

            let output =
                defaults
                |> Option.map _.maxOutputTokens
                |> Option.defaultValue ModelWindows.defaultOutput

            let window =
                resolvedWindow lookup definition model (inheritedWindow defaults config name definition)

            let summary =
                [ fallback; config.model ]
                |> List.choose id
                |> List.tryFind (fun model -> model.provider = name && model.kind = definition.kind)
                |> Option.bind _.reasoningSummary

            return modelConfiguration name definition model effort summary window output
        }

    let private modelDefaults lookup config (fallback: ProviderConfiguration option) selection model effort =
        match selection with
        | None ->
            fallback
            |> Option.map (fun configured ->
                let explicit =
                    inheritedWindow fallback config configured.provider configured.definition

                let slug = defaultArg model configured.model

                { configured with
                    window = resolvedWindow lookup configured.definition slug explicit
                    model = slug
                    reasoningEffort = defaultArg effort configured.reasoningEffort
                })
            |> Ok
        | Some name -> providerDefaults lookup config fallback name model effort |> Result.map Some

    let selectProvider lookup config fallback name model effort =
        providerDefaults lookup config fallback name model effort
        |> Result.bind (validateLimits "$.model")

    let selectModel lookup config fallback selection model effort =
        modelDefaults lookup config fallback selection model effort
        |> Result.bind (traverseOption (validateLimits "$.model"))

    let rebindModel lookup (config: HostConfiguration) (frozen: ProviderConfiguration option) provider model effort =
        match frozen, effort with
        | Some current, Some requested when
            model |> Option.forall ((=) current.model)
            && provider
               |> Option.forall (fun name ->
                   name = current.provider
                   && config.providers.TryFind name = Some current.definition)
            ->
            Ok(
                Some
                    { current with
                        reasoningEffort = requested
                    }
            )
        | _ -> selectModel lookup config frozen provider model effort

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
                    let! _, raw =
                        readText (fun () -> BoundedIO.readDirectFile 65_536 "project configuration" path)

                    let! dto = JsonCodec.decodeText projectFile raw |> Result.mapError string
                    let! model = validateSetting "$.model" dto.model
                    let! effort = validateSetting "$.reasoning_effort" dto.reasoning_effort
                    return! modelDefaults offlineWindow config fallback dto.provider model (Option.map Some effort)
        }
