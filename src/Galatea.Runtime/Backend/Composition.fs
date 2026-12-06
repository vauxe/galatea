namespace Galatea.App.Backend

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common
open Galatea.App
open Galatea.App.Media
open Galatea.App.Providers
open Galatea.App.Tools
open Galatea.Protocol

[<RequireQualifiedAccess>]
type internal ModelThinking =
    | Configured
    | Suppressed

/// The model and tools a backend runs with, and the owner of their live resources.
[<NoEquality; NoComparison>]
type internal Services =
    {
        model: ModelThinking -> Settings -> ModelAdapter
        availableModels: ProviderDefinition -> CancellationToken -> Task<Result<AvailableModel list, string>>
        toolSnapshot: ToolSnapshot
        liveTools: ToolSet option
        stop: Session -> string -> CancellationToken -> Task<Result<unit, string>>
        fileTracker: FileTracker
        /// Optional components that did not start, reported when clients attach.
        notices: string list
        close: unit -> Task
    }

/// Builds services from configuration. The backend receives this as a function, so tests inject fakes.
type internal ServiceFactory = string -> ClientSettings.State -> CancellationToken -> Task<Result<Services, string>>

/// The composition root: configuration in, provider adapter and tool set out.
module internal Composition =
    /// Reads a file stored under a Session directory, for attachments and images in model requests.
    let private sessionFiles directory (SessionId session) (FileRef file) =
        File.OpenRead(Path.Combine(Config.storeDirectory directory, "sessions", session, file)) :> Stream

    let private imageExtension mediaType =
        match mediaType with
        | "image/jpeg" -> ".jpg"
        | "image/gif" -> ".gif"
        | "image/webp" -> ".webp"
        | _ -> ".png"

    let private describeImage path (image: PreparedImage) =
        let size =
            if image.width = image.sourceWidth && image.height = image.sourceHeight then
                $"%d{image.width}x%d{image.height}"
            else
                $"%d{image.width}x%d{image.height}, resized from %d{image.sourceWidth}x%d{image.sourceHeight}"

        $"Image %s{path} (%s{image.mediaType}, %s{size})."

    let private readImage (context: ToolContext) (path: string) bytes =
        bytes
        |> ImagePreparation.tryPrepareHigh
        |> Result.map (fun image ->
            let name = Path.GetFileNameWithoutExtension path + imageExtension image.mediaType

            let saved = context.save name image.bytes
            [ Part.Text(describeImage path image); Part.Image(saved, image.mediaType) ])

    let readFile tracker =
        FileTools.read tracker BackendContent.maximumImageBytes ContentMedia.detect readImage

    let private unconfigured _ : ModelAdapter =
        {
            stream =
                fun _ _ _ ->
                    Task.FromResult(
                        Error
                            {
                                kind = ProviderErrorKind.Authentication
                                message =
                                    "No model is configured. Open /config or edit config.json to choose a provider and model, then open a new Session."
                                started = false
                                retryAfter = None
                            }
                    )
        }

    let internal cachedScopeKey (loadKey: unit -> Result<byte array, string>) =
        let mutable key: byte array | null = null

        fun () ->
            match Volatile.Read(&key) with
            | NonNull cached -> Some cached
            | Null ->
                match loadKey () with
                | Ok loaded ->
                    match Interlocked.CompareExchange(&key, loaded, null) with
                    | NonNull cached -> Some cached
                    | Null -> Some loaded
                | Error _ -> None

    let services: ServiceFactory =
        fun directory settings cancellation ->
            let startup = settings.Current
            let initialSecrets = Config.secretEnvironment startup
            let authorization = ChatGptAuth.AuthorizationLifetime()

            let registrations =
                RegistrationSources(ChatGptAuth.createTrackedSource authorization)

            let scopeKey = cachedScopeKey (fun () -> ProviderScope.loadKey directory)

            let chatGptModels remember path cancellation =
                task {
                    use deadline =
                        CancellationTokenSource.CreateLinkedTokenSource(cancellation: CancellationToken)

                    deadline.CancelAfter(TimeSpan.FromSeconds 15.)

                    try
                        match registrations.Get path with
                        | Error error -> return Error error.message
                        | Ok(_, source) ->
                            let! models = ChatGptLogin.queryModels source deadline.Token
                            cancellation.ThrowIfCancellationRequested()

                            if deadline.IsCancellationRequested then
                                return Error "ChatGPT model discovery timed out."
                            else
                                return
                                    models
                                    |> Result.map (
                                        remember (
                                            ClientSettings.DiscoveryIdentity.ChatGpt(source.clientId, source.subject)
                                        )
                                    )
                                    |> Result.mapError (fun (error, _) -> error.message)
                    with :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                        return Error "ChatGPT model discovery timed out."
                }

            let availableModels (provider: ProviderDefinition) cancellation =
                let remember = settings.BeginModelDiscovery provider

                match provider.kind, provider.auth with
                | ProviderKind.ChatGpt, ProviderAuth.ChatGptAuthFile path -> chatGptModels remember path cancellation
                | (ProviderKind.Anthropic | ProviderKind.OpenAi | ProviderKind.OpenAiCompat), auth ->
                    let key =
                        match auth with
                        | ProviderAuth.ApiKeyEnv name -> ApiKeyStore.environmentKey name
                        | ProviderAuth.ApiKeyFile path -> ApiKeyStore.read path
                        | ProviderAuth.ChatGptAuthFile _ -> Error "Expected a provider API key."

                    match key with
                    | Ok secret ->
                        let query =
                            if provider.kind = ProviderKind.Anthropic then
                                AnthropicModels.queryModels
                            else
                                OpenAiModels.queryModels

                        task {
                            let! result =
                                query (ProviderKinds.apiBase provider.kind provider.baseUrl) secret cancellation

                            return result |> Result.map (remember (ClientSettings.apiKeyIdentity secret))
                        }
                    | Error reason -> Task.FromResult(Error reason)
                | _ -> Task.FromResult(Error "Expected a ChatGPT registration.")

            let secretEnvironment config =
                Set.union initialSecrets (Config.secretEnvironment config)

            let shellEnvironment binding =
                let config = settings.Current

                let profile =
                    Config.sessionModel binding
                    |> Result.toOption
                    |> Option.flatten
                    |> Option.bind _.keyEnvironment
                    |> Option.map (fun name -> name.ToUpperInvariant())
                    |> Option.toList
                    |> Set.ofList

                Set.union (secretEnvironment config) profile, config.passEnvironment


            task {
                match Sandbox.require directory with
                | Error message -> return Error message
                | Ok shell ->
                    let options =
                        {
                            shell = shell
                            allowUnsandboxed = fun () -> settings.Current.permissions.allowUnsandboxed
                            shellEnvironment = shellEnvironment
                            mcpEnvironment =
                                fun passed ->
                                    ExecutionEnvironment.keepEnvironment (secretEnvironment settings.Current) passed
                            fileRead = readFile
                            webRedirectDecision =
                                fun binding ->
                                    let scope =
                                        {
                                            directory = binding.directory
                                            sessionDirectory = ""
                                            worktreeRoot = None
                                            readablePaths = []
                                            protectedPaths = []
                                            home = ""
                                        }

                                    let rules = settings.Current.permissions.rules

                                    fun uri ->
                                        let subject =
                                            {
                                                tool = "web_fetch"
                                                kind = ToolKind.ReadWithoutWorkspace
                                                target = Target.Url uri.AbsoluteUri
                                            }

                                        Permissions.decide binding.mode rules scope subject
                            prepareImage =
                                ImagePreparation.tryPrepareHigh
                                >> Result.map (fun image -> image.mediaType, image.bytes)
                            hooks = fun () -> settings.Current.hooks
                            mcp = startup.mcp
                            providerName =
                                Config.sessionModel
                                >> Result.toOption
                                >> Option.flatten
                                >> Option.map _.provider
                            profileNames = fun () -> Profiles.list directory
                            skillDirectories = [ Path.Combine(directory, "skills") ]
                        }

                    let! toolSet = ToolSet.create options cancellation

                    return
                        toolSet
                        |> Result.map (fun toolSet ->
                            let model thinking settings =
                                match Config.sessionModel settings with
                                | Ok(Some configured) ->
                                    ProviderScope.createAdapter
                                        scopeKey
                                        (thinking = ModelThinking.Suppressed)
                                        ProviderHttpStream.read
                                        configured
                                        (sessionFiles directory)
                                        registrations
                                        settings
                                | Ok None -> unconfigured settings
                                | Error detail ->
                                    {
                                        stream =
                                            fun _ _ _ ->
                                                Task.FromResult(
                                                    Error
                                                        {
                                                            kind = ProviderErrorKind.InvalidRequest
                                                            message = detail
                                                            started = false
                                                            retryAfter = None
                                                        }
                                                )
                                    }

                            settings.MarkMcpLoaded startup.mcp

                            {
                                model = model
                                availableModels = availableModels
                                toolSnapshot = toolSet.snapshot ()
                                liveTools = Some toolSet
                                stop =
                                    fun session text cancellation ->
                                        if session.settings.mode = PermissionMode.Plan then
                                            Task.FromResult(Ok())
                                        else
                                            HookRunner.stop settings.Current.hooks session text cancellation
                                fileTracker = toolSet.fileTracker
                                notices = toolSet.notices
                                close =
                                    fun () ->
                                        task {
                                            do! authorization.Drain()
                                            return! toolSet.close ()
                                        }
                            })
            }
