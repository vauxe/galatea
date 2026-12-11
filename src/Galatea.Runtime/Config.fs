namespace Galatea.App

open System
open System.Collections.Generic
open System.Threading
open System.IO
open System.Text
open System.Text.Json
open Galatea.Protocol
open Galatea.App.Common
open Galatea.App.Providers
open Galatea.App.Tools

module internal PermissionModes =
    let ofCore =
        function
        | Galatea.Agent.PermissionMode.Auto -> SessionPermissionMode.Auto
        | Galatea.Agent.PermissionMode.Ask -> SessionPermissionMode.Ask
        | Galatea.Agent.PermissionMode.Plan -> SessionPermissionMode.Plan
        | Galatea.Agent.PermissionMode.Bypass -> SessionPermissionMode.Bypass

    let toCore =
        function
        | SessionPermissionMode.Auto -> Galatea.Agent.PermissionMode.Auto
        | SessionPermissionMode.Ask -> Galatea.Agent.PermissionMode.Ask
        | SessionPermissionMode.Plan -> Galatea.Agent.PermissionMode.Plan
        | SessionPermissionMode.Bypass -> Galatea.Agent.PermissionMode.Bypass

/// Permission mode and rules for the agent core. Only user and host configuration supply them.
type PermissionPolicy =
    {
        mode: Galatea.Agent.PermissionMode
        allowUnsandboxed: bool
        rules: Galatea.Agent.Rules
        classifier: Galatea.Agent.ClassifierPolicy
    }

module PermissionPolicy =
    let defaults =
        {
            mode = Galatea.Agent.PermissionMode.Auto
            allowUnsandboxed = true
            rules = Galatea.Agent.Permissions.empty
            classifier = Galatea.Agent.ClassifierPolicy.empty
        }

type HostConfiguration =
    {
        document: ConfigDto
        providers: Map<string, ProviderDefinition>
        classifierModel: ProviderConfiguration option
        passEnvironment: Set<string>
        model: ProviderConfiguration option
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
        reasoningEffort: string option
    }

type ProviderProfile =
    {
        name: string
        definition: ProviderDto
        maxTokens: int64
        contextWindow: int64
        contextWindowAuto: bool option
        reasoningSummary: ReasoningSummary option
    }

module Config =
    open ResultWorkflow

    let internal documentFile = ProtocolCodecs.configDto

    let private projectFile: JsonCodec.Codec<ProjectConfigDto> =
        JsonCodec.record (fun provider model effort ->
            {
                provider = provider
                model = model
                reasoningEffort = effort
            })
        |> JsonCodec.opt "provider" JsonCodec.string _.provider
        |> JsonCodec.opt "model" JsonCodec.string _.model
        |> JsonCodec.opt "reasoning_effort" JsonCodec.string _.reasoningEffort
        |> JsonCodec.objectCodec

    let private profileFile: JsonCodec.Codec<ProviderProfile> =
        let nameKey = JsonEncodedText.Encode "name"
        let definitionKey = JsonEncodedText.Encode "definition"
        let maxTokensKey = JsonEncodedText.Encode "max_tokens"
        let contextWindowKey = JsonEncodedText.Encode "context_window"
        let contextWindowAutoKey = JsonEncodedText.Encode "context_window_auto"
        let reasoningSummaryKey = JsonEncodedText.Encode "reasoning_summary"

        let write (writer: Utf8JsonWriter) (profile: ProviderProfile) =
            writer.WriteStartObject()
            JsonCodec.writeName writer "name" nameKey
            JsonCodec.encode JsonCodec.string writer profile.name
            JsonCodec.writeName writer "definition" definitionKey
            JsonCodec.encode ProtocolCodecs.providerDto writer profile.definition
            JsonCodec.writeName writer "max_tokens" maxTokensKey
            JsonCodec.encode JsonCodec.int64 writer profile.maxTokens
            JsonCodec.writeName writer "context_window" contextWindowKey
            JsonCodec.encode JsonCodec.int64 writer profile.contextWindow

            match profile.contextWindowAuto with
            | Some value ->
                JsonCodec.writeName writer "context_window_auto" contextWindowAutoKey
                JsonCodec.encode JsonCodec.bool writer value
            | None -> ()

            match profile.reasoningSummary with
            | Some value ->
                JsonCodec.writeName writer "reasoning_summary" reasoningSummaryKey
                JsonCodec.encode ProtocolCodecs.reasoningSummary writer value
            | None -> ()

            writer.WriteEndObject()

        let read path (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                JsonCodec.error path "must be an object"
            else
                let mutable nameSlot = ValueNone
                let mutable definitionSlot = ValueNone
                let mutable maxTokensSlot = ValueNone
                let mutable contextWindowSlot = ValueNone
                let mutable contextWindowAutoSlot = ValueNone
                let mutable reasoningSummarySlot = ValueNone
                let mutable firstUnknown = null
                let mutable otherUnknown = null
                let mutable failure = ValueNone
                let mutable properties = element.EnumerateObject()

                while failure.IsNone && properties.MoveNext() do
                    let property = properties.Current

                    if not (StrictJson.validPropertyName property) then
                        failure <- JsonCodec.invalidPropertyName path
                    elif property.NameEquals nameKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "name" property.Value &nameSlot
                    elif property.NameEquals definitionKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "definition" property.Value &definitionSlot
                    elif property.NameEquals maxTokensKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "max_tokens" property.Value &maxTokensSlot
                    elif property.NameEquals contextWindowKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "context_window" property.Value &contextWindowSlot
                    elif property.NameEquals contextWindowAutoKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "context_window_auto" property.Value &contextWindowAutoSlot
                    elif property.NameEquals reasoningSummaryKey.EncodedUtf8Bytes then
                        failure <- JsonCodec.storeField path "reasoning_summary" property.Value &reasoningSummarySlot
                    else
                        failure <- JsonCodec.storeUnknown path property &firstUnknown &otherUnknown

                match failure with
                | ValueSome detail -> Error detail
                | ValueNone ->
                    match firstUnknown with
                    | null ->
                        let reasoningSummary =
                            JsonCodec.readOptional
                                path
                                "reasoning_summary"
                                ProtocolCodecs.reasoningSummary
                                reasoningSummarySlot
                                &failure

                        let contextWindowAuto =
                            JsonCodec.readOptional
                                path
                                "context_window_auto"
                                JsonCodec.bool
                                contextWindowAutoSlot
                                &failure

                        let contextWindow =
                            JsonCodec.readPresent path "context_window" JsonCodec.int64 contextWindowSlot &failure

                        let maxTokens =
                            JsonCodec.readPresent path "max_tokens" JsonCodec.int64 maxTokensSlot &failure

                        let definition =
                            JsonCodec.readPresent path "definition" ProtocolCodecs.providerDto definitionSlot &failure

                        let name = JsonCodec.readPresent path "name" JsonCodec.string nameSlot &failure
                        JsonCodec.checkRequired path "name" nameSlot &failure
                        JsonCodec.checkRequired path "definition" definitionSlot &failure
                        JsonCodec.checkRequired path "max_tokens" maxTokensSlot &failure
                        JsonCodec.checkRequired path "context_window" contextWindowSlot &failure

                        match failure with
                        | ValueSome detail -> Error detail
                        | ValueNone ->
                            Ok
                                {
                                    name = name
                                    definition = definition
                                    maxTokens = maxTokens
                                    contextWindow = contextWindow
                                    contextWindowAuto = contextWindowAuto
                                    reasoningSummary = reasoningSummary
                                }
                    | name -> JsonCodec.fieldError path name "is not a known field"

        JsonCodec.codec write read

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

    let private validateProvider validateKeyPath path =
        function
        | ProviderDto.ChatGpt authFile ->
            let file = Option.defaultWith ChatGptCredentials.defaultAuthPath authFile

            absolute (path + ".auth_file") file
            |> Result.map (fun () -> ProviderDefinition.ChatGpt(ProviderKind.ChatGpt.defaultBaseUrl, file))
        | ProviderDto.ApiKey(dialect, endpoint, source) ->
            result {
                let! source =
                    match source with
                    | CredentialSource.Environment name when environmentName name -> Ok source
                    | CredentialSource.Environment _ -> fail (path + ".key_env") "must name an environment variable."
                    | CredentialSource.File file ->
                        validateKeyPath file
                        |> Result.map CredentialSource.File
                        |> Result.mapError (fun reason -> path + ".key_file " + reason)

                let! baseUrl =
                    match endpoint with
                    | None -> Ok dialect.kind.defaultBaseUrl
                    | Some endpoint ->
                        ProviderKind.normalizeEndpoint endpoint
                        |> ofOption (
                            path
                            + ".base_url must be an HTTP(S) endpoint without credentials, query, or fragment."
                        )

                return ProviderDefinition.ApiKey(dialect, baseUrl, source)
            }

    let private provider path name (providers: Map<string, ProviderDefinition>) =
        providers.TryFind name |> ofOption (path + " must name a configured provider.")

    let private validateSummary path kind =
        function
        | None -> Ok None
        | Some summary when ReasoningSummary.allowed kind |> List.contains summary -> Ok(Some summary)
        | Some _ -> fail path ("is not supported by provider kind " + kind.key + ".")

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
            do! ModelRegistry.validateBinding model.kind model.baseUrl model.model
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

    let private readProfile raw =
        result {
            let! profile = JsonCodec.decodeText profileFile raw |> Result.mapError string
            // The binding contains a path, while each credential read enforces the current filesystem authority.
            let! definition =
                validateProvider ApiKeyStore.normalizePath "$.provider" profile.definition

            let! summary =
                validateSummary "$.reasoning_summary" definition.kind profile.reasoningSummary

            return profile, definition, summary
        }

    type internal ModelBindings() =
        let gate = Lock()

        let profiles =
            Dictionary<string, Result<ProviderConfiguration, string>>(StringComparer.Ordinal)

        let order = Queue<string>()

        let remember key value =
            // Stored bindings can outlive the host. Bound the retained payloads while sharing reads of active bindings.
            if profiles.Count = 128 then
                profiles.Remove(order.Dequeue()) |> ignore

            profiles.Add(key, value)
            order.Enqueue key
            value

        member _.Snapshot(model: ProviderConfiguration option) =
            model
            |> Option.map (fun model ->
                let profile =
                    {
                        name = model.provider
                        definition = model.definition.toDto
                        maxTokens = model.maxOutputTokens
                        contextWindowAuto = if (explicitWindow model).IsNone then Some true else None
                        contextWindow = model.contextWindow
                        reasoningSummary = model.reasoningSummary
                    }

                let key = JsonCodec.encodeToString profileFile profile

                Galatea.Sync.withLock gate (fun () ->
                    if not (profiles.ContainsKey key) then
                        remember
                            key
                            (Ok
                                { model with
                                    maxResponseBytes = HostLimits.providerResponseBytes
                                })
                        |> ignore)

                key)

        member _.Read(settings: Galatea.Agent.Settings) =
            settings.providerProfile
            |> traverseOption (fun key ->
                let binding =
                    Galatea.Sync.withLock gate (fun () ->
                        match profiles.TryGetValue key with
                        | true, binding -> binding
                        | _ ->
                            readProfile key
                            |> Result.map (fun (profile, definition, summary) ->
                                let window =
                                    if profile.contextWindowAuto = Some true then
                                        ContextWindow.Automatic profile.contextWindow
                                    else
                                        ContextWindow.Explicit profile.contextWindow

                                modelConfiguration
                                    profile.name
                                    definition
                                    settings.model
                                    settings.effort
                                    summary
                                    window
                                    profile.maxTokens)
                            |> remember key)

                binding
                |> Result.map (fun model ->
                    { model with
                        model = settings.model
                        reasoningEffort = settings.effort
                    }))

    let secretEnvironment (config: HostConfiguration) =
        [
            for KeyValue(_, definition) in config.providers do
                match definition with
                | ProviderDefinition.ApiKey(_, _, CredentialSource.Environment name) -> name
                | _ -> ()
            for mount in config.mcp do
                match mount.transport with
                | McpMountTransport.Http(_, _, auth, headers) ->
                    yield! auth |> Option.bind CredentialSource.environment |> Option.toList

                    for header in headers do
                        match header.value with
                        | McpHeaderValueDto.Environment name -> name
                        | _ -> ()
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

            let! transport =
                match mount with
                | McpMountDto.Stdio(_, _, command, args, env) ->
                    result {
                        do!
                            require
                                (path + ".command")
                                "must be non-blank and contain no NUL characters."
                                (not (String.IsNullOrWhiteSpace command) && not (command.Contains '\u0000'))

                        let args = defaultArg args []

                        do!
                            require
                                (path + ".args")
                                "must not contain NUL characters."
                                (List.forall (fun (arg: string) -> not (arg.Contains '\u0000')) args)

                        let! env = environmentNames (path + ".env") env
                        return McpMountTransport.Stdio(HostLimits.mcpMessageBytes, command, args, env)
                    }
                | McpMountDto.Http(_, _, url, auth, headers) ->
                    result {
                        do!
                            require
                                (path + ".url")
                                "must be HTTP(S) without embedded credentials, a query, or a fragment."
                                (httpUri url
                                 |> Option.exists (fun uri -> uri.UserInfo = "" && uri.Query = "" && uri.Fragment = ""))

                        let headers = defaultArg headers []
                        do! McpHttpSettings.validate environmentName path auth headers
                        return McpMountTransport.Http(HostLimits.mcpMessageBytes, url, auth, headers)
                    }

            return
                {
                    prefix = mount.prefix
                    required = mount.required |> Option.defaultValue false
                    transport = transport
                    discoveryTimeout = HostLimits.mcpDiscoveryTimeout
                    callTimeout = HostLimits.mcpCallTimeout
                }
        }

    let private validatePermissions (dto: PermissionsDto) =
        let rules name (values: string list option) =
            values
            |> Option.defaultValue []
            |> List.indexed
            |> traverse (fun (index, text) ->
                Galatea.Agent.Rule.parse text
                |> Result.mapError (fun reason -> $"$.permissions.%s{name}[%d{index}] %s{reason}"))

        let guidance name =
            Option.defaultValue [] >> PermissionsDto.validateClassifierEntries name

        result {
            let mode =
                dto.mode
                |> Option.map PermissionModes.toCore
                |> Option.defaultValue Galatea.Agent.PermissionMode.Auto

            let! allow = rules "allow" dto.allow
            let! ask = rules "ask" dto.ask
            let! deny = rules "deny" dto.deny
            let! environment = guidance "classifier_environment" dto.classifier_environment
            let! classifierAllow = guidance "classifier_allow" dto.classifier_allow
            let! classifierBlock = guidance "classifier_block" dto.classifier_block

            return
                {
                    mode = mode
                    allowUnsandboxed =
                        dto.allow_unsandboxed
                        |> Option.defaultValue PermissionPolicy.defaults.allowUnsandboxed
                    rules =
                        {
                            allow = allow
                            ask = ask
                            deny = deny
                        }
                    classifier =
                        {
                            environment = environment
                            allow = classifierAllow
                            block = classifierBlock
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

                        let! validated =
                            validateProvider ApiKeyStore.validatePath ("$.providers." + name) definition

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

            let! permissions =
                validatePermissions (defaultArg dto.permissions PermissionsDto.empty)

            let! hooks = validateHooks dto.hooks

            return
                {
                    document = dto
                    providers = providers
                    model = model
                    classifierModel = classifier
                    passEnvironment = passEnv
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

    let internal readBytes =
        BoundedIO.readDirectFile ClientLimits.maxObjectUtf8Bytes "configuration"

    let version (bytes: byte[]) =
        ContentDigest.compute bytes |> ContentDigest.toText

    let read directory =
        let path = configurationPath directory

        result {
            let! bytes, raw = readText (fun () -> readBytes path)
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
            { current with
                reasoningEffort = requested
            }
            |> validateLimits "$.model"
            |> Result.map Some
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
                    let! effort = validateSetting "$.reasoning_effort" dto.reasoningEffort
                    return! modelDefaults offlineWindow config fallback dto.provider model (Option.map Some effort)
        }
