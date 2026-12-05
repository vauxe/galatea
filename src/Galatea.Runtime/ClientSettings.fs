namespace Galatea.App

open System
open System.IO
open System.Threading
open Galatea.Protocol
open Galatea.App.Common
open Galatea.App.Providers
open ResultWorkflow

[<RequireQualifiedAccess>]
type internal SettingsWriteError =
    | Conflict
    | Refused of string

    member this.text =
        match this with
        | SettingsWriteError.Conflict -> "Configuration changed; refresh settings before applying."
        | SettingsWriteError.Refused reason -> reason

module internal ClientSettings =
    let private modelView lookup (model: ProviderConfiguration) : ProviderSettings =
        {
            provider = model.provider
            kind = model.kind
            model = model.model
            base_url = model.baseUrl
            key_env = model.keyEnvironment
            key_file = model.keyFile
            auth_file = model.authFile
            context_window = Config.previewWindow lookup model
            max_tokens = model.maxOutputTokens
            reasoning_effort = model.reasoningEffort
            reasoning_summary = model.reasoningSummary |> Option.map _.key
        }

    let private envPresent name =
        Environment.GetEnvironmentVariable name |> String.IsNullOrWhiteSpace |> not

    let private chatGptReadiness path =
        let local = ChatGptCredentials.localStatus DateTimeOffset.UtcNow path
        let status, command, canQuery = ChatGptCredentials.describe local.state

        {
            status = status
            next_command = command
            can_query = canQuery
            email = local.email
        }

    let private readiness (provider: ProviderDefinition) =
        let present, status =
            match provider.auth with
            | ProviderAuth.ApiKeyEnv name ->
                let present = envPresent name

                present,
                (if present then
                     "✓ " + name + " set"
                 else
                     "! " + name + " not set")
                + " · authentication not checked"
            | ProviderAuth.ApiKeyFile path ->
                match ApiKeyStore.check path with
                | Ok() -> true, "✓ API key file readable · authentication not checked"
                | Error reason -> false, "! " + reason
            | ProviderAuth.ChatGptAuthFile path ->
                let local = chatGptReadiness path

                local.can_query,
                (match local.next_command with
                 | Some command -> local.status + " Run " + command + "."
                 | None -> local.status)

        {
            credential_present = present
            status = status
        }

    let private snapshot lookup directory loadedMcp (saved: HostConfiguration) version project =
        let configured =
            [
                yield! Option.toList saved.model
                yield! Option.toList saved.classifierModel
                yield! project |> Option.map snd |> Option.toList
            ]

        let providerModels =
            saved.providers
            |> Map.map (fun name _ ->
                configured
                |> List.filter (fun model -> model.provider = name)
                |> List.map _.model
                |> List.distinct)

        let defaultPath = AgentDirectory.chatGptAuthPath directory
        let defaultChatGpt = chatGptReadiness defaultPath

        let defaultChatGpt =
            match saved.model |> Option.bind _.authFile with
            | Some path when path <> defaultPath ->
                let quotedPath = "'" + defaultPath.Replace("'", "'\\''") + "'"

                { defaultChatGpt with
                    next_command =
                        defaultChatGpt.next_command
                        |> Option.map (fun command -> command + " " + quotedPath)
                }
            | _ -> defaultChatGpt

        {
            version = version
            saved = Option.map (modelView lookup) saved.model
            config = saved.document
            project =
                project
                |> Option.map (fun (workdir, model: ProviderConfiguration) ->
                    {
                        workdir = workdir
                        context_window = Some(Config.previewWindow lookup model)
                        provider = model.provider
                        model = model.model
                        reasoning_effort = model.reasoningEffort
                    })
            provider_models = providerModels
            provider_readiness = saved.providers |> Map.map (fun _ provider -> readiness provider)
            default_chatgpt = Some defaultChatGpt
            preset_env_present =
                [
                    for name in ProviderPresets.keyEnvironments do
                        if envPresent name then
                            yield name
                    if File.Exists(AgentDirectory.chatGptAuthPath directory) then
                        yield ProviderPresets.chatGptAuthPreset
                ]
            model_choices = providerModels |> Map.values |> Seq.concat |> Seq.distinct |> Seq.toList
            reasoning_choices =
                match project |> Option.map snd |> Option.orElse saved.model with
                | Some model ->
                    [
                        match ModelReasoning.resolve None None model.kind (Some model.baseUrl) model.model with
                        | ReasoningSupport.Supported(levels, _) -> yield! levels
                        | _ -> ()
                        yield! model.reasoningEffort |> Option.filter ModelReasoning.isEffort |> Option.toList
                    ]
                    |> List.distinct
                | None -> []
            restart_required = saved.mcp <> loadedMcp
            notices = None
        }

    let private replyBytes codec value =
        (JsonCodec.encodeToBytes codec value).Length

    let private checkReply view =
        check
            (replyBytes ProtocolCodecs.settingsSnapshot view
             <= ClientLimits.maxReplyUtf8Bytes)
            "Configuration is too large for a settings reply."
        |> Result.map (fun () -> view)

    let private withReloadNotices (view: SettingsSnapshot) (notices: string list) =
        let empty = { view with notices = None }

        if notices.IsEmpty then
            empty
        else
            let available =
                ClientLimits.maxReplyUtf8Bytes
                - replyBytes ProtocolCodecs.settingsSnapshot { view with notices = Some [] }

            let rec fit remaining kept =
                function
                | (text: string) :: rest when text.Length < remaining ->
                    let needed = replyBytes JsonCodec.string text + 1

                    if needed <= remaining then
                        fit (remaining - needed) ((text, needed) :: kept) rest
                    else
                        remaining, kept, text :: rest
                | rest -> remaining, kept, rest

            let rec summarize remaining omitted kept =
                let summary = $"(+%d{omitted} more notices)"

                if replyBytes JsonCodec.string summary + 1 <= remaining then
                    Some(summary :: List.map fst kept)
                else
                    match kept with
                    | (_, bytes) :: rest -> summarize (remaining + bytes) (omitted + 1) rest
                    | [] -> None

            let remaining, kept, omitted = fit (available + 1) [] notices

            let included =
                if omitted.IsEmpty then
                    List.map fst kept
                else
                    summarize remaining omitted.Length kept
                    |> Option.defaultWith (fun () -> List.map fst kept)

            { view with
                notices = if included.IsEmpty then None else Some(List.rev included)
            }

    let private apply (config: ConfigDto) section =
        match section with
        | ConfigurationSection.Providers providers -> { config with providers = providers }
        | ConfigurationSection.Model model -> { config with model = model }
        | ConfigurationSection.ClassifierModel model -> { config with classifier_model = model }
        | ConfigurationSection.Permissions permissions ->
            { config with
                permissions = permissions
            }
        | ConfigurationSection.Shell shell -> { config with shell = shell }
        | ConfigurationSection.Mcp mounts -> { config with mcp = mounts }
        | ConfigurationSection.Hooks hooks -> { config with hooks = hooks }


    let private claimConfig directory =
        let path = Path.Combine(directory, "config.lock")

        try
            Ok(Galatea.UnixFileStatus.openLock path Galatea.UnixFileStatus.StoreLockMode.Exclusive false)
        with :? IOException as failure when
            (match failure.InnerException with
             | :? System.ComponentModel.Win32Exception as error ->
                 error.NativeErrorCode = 11 || error.NativeErrorCode = 35
             | _ -> false) ->
            Error(SettingsWriteError.Refused "Another configuration writer holds config.lock. Retry the update.")

    let initial directory =
        use source = AgentDirectory.openDefaultConfig ()
        use output = new MemoryStream()
        source.CopyTo output
        let bytes = output.ToArray()

        Config.parse (Utf8.decode bytes)
        // First-run setup consumes this bundled configuration locally, before there is a host connection.
        |> Result.map (fun configuration ->
            snapshot Config.offlineWindow directory configuration.mcp configuration (Config.version bytes) None)

    [<RequireQualifiedAccess>]
    type DiscoveryIdentity =
        | ApiKey of ContentDigest
        | ChatGpt of clientId: string * subject: string

    let apiKeyIdentity =
        Utf8.encode >> ContentDigest.compute >> DiscoveryIdentity.ApiKey

    let private currentIdentity =
        function
        | ProviderAuth.ApiKeyEnv name -> ApiKeyStore.environmentKey name |> Result.toOption |> Option.map apiKeyIdentity
        | ProviderAuth.ApiKeyFile path -> ApiKeyStore.read path |> Result.toOption |> Option.map apiKeyIdentity
        | ProviderAuth.ChatGptAuthFile path ->
            ChatGptCredentials.tryRead path
            |> Result.toOption
            |> Option.flatten
            |> Option.bind (fun registration ->
                registration.tokens
                |> Option.map (fun _ -> DiscoveryIdentity.ChatGpt(registration.clientId, registration.subject)))

    type State(directory: string, startup: HostConfiguration, readConfig) =
        let gate = obj ()
        let path = Config.configurationPath directory
        let mutable current = startup
        let mutable loadedMcp = startup.mcp

        let mutable generation = 0L
        let mutable revision = 0L
        let mutable readEpoch = 0L
        let mutable currentVersion = None

        let mutable catalogs: (ProviderDefinition * DiscoveryIdentity * Map<string, int64>) list =
            []

        let lookup definition slug =
            let find () =
                catalogs |> List.tryFind (fun (owner, _, _) -> owner = definition)

            match lock gate find with
            | None -> None
            | Some _ ->
                let identity = currentIdentity definition.auth

                lock gate (fun () ->
                    find ()
                    |> Option.bind (fun (_, savedIdentity, windows) ->
                        if Some savedIdentity = identity then
                            windows.TryFind slug
                        else
                            catalogs <- catalogs |> List.filter (fun (owner, _, _) -> owner <> definition)
                            None))

        let publish version next =
            readEpoch <- readEpoch + 1L

            if currentVersion <> Some version then
                currentVersion <- Some version
                revision <- revision + 1L

            if next.document.providers <> current.document.providers then
                catalogs <- []
                generation <- generation + 1L

            Volatile.Write(&current, next)

        let rec read () =
            let expected = lock gate (fun () -> readEpoch)

            match readConfig directory with
            | Error reason ->
                lock gate (fun () -> readEpoch <- readEpoch + 1L)
                Error reason
            | Ok(configuration, version) ->
                let observed =
                    lock gate (fun () ->
                        if readEpoch <> expected then
                            None
                        else
                            publish version configuration
                            Some(configuration, version, revision, loadedMcp))

                match observed with
                | Some value -> Ok value
                | None -> read ()

        let replace (saved: HostConfiguration, previous, expected, mounts) edit =
            result {
                let! next = Config.validate edit |> Result.mapError SettingsWriteError.Refused

                let bytes =
                    JsonCodec.writeBytes JsonCodec.indented (fun w -> JsonCodec.encode Config.documentFile w edit)

                do!
                    check
                        (bytes.Length <= ClientLimits.maxObjectUtf8Bytes)
                        (SettingsWriteError.Refused "Configuration exceeds 1 MiB.")

                let preview =
                    if edit.providers = saved.document.providers then
                        lookup
                    else
                        Config.offlineWindow

                let version = Config.version bytes

                let! view =
                    snapshot preview directory mounts next version None
                    |> checkReply
                    |> Result.mapError SettingsWriteError.Refused

                let commit publishFile =
                    result {
                        use! _claim = claimConfig directory

                        let latest =
                            BoundedIO.readDirectFile ClientLimits.maxObjectUtf8Bytes "configuration" path

                        let versionMatches = Config.version latest = previous

                        return!
                            lock gate (fun () ->
                                if not versionMatches || revision <> expected then
                                    readEpoch <- readEpoch + 1L
                                    Error SettingsWriteError.Conflict
                                else
                                    publishFile ()
                                    publish version next
                                    Ok())
                    }

                do! SafeFs.replaceFile path bytes (File.GetUnixFileMode path) commit
                return view
            }

        let write change =
            try
                read () |> Result.mapError SettingsWriteError.Refused |> Result.bind change
            with
            | :? IOException
            | :? InvalidDataException
            | :? UnauthorizedAccessException as failure -> Error(SettingsWriteError.Refused failure.Message)

        new(directory, startup) = State(directory, startup, Config.read)

        member _.LookupWindow = lookup

        member _.BeginModelDiscovery(definition) =
            let revision = lock gate (fun () -> generation)

            fun identity (models: AvailableModel list) ->
                let windows =
                    models
                    |> List.choose (fun model -> model.context_window |> Option.map (fun total -> model.slug, total))
                    |> Map.ofList

                let observed = currentIdentity definition.auth

                lock gate (fun () ->
                    if revision = generation && observed = Some identity then
                        let others = catalogs |> List.filter (fun (owner, _, _) -> owner <> definition)
                        catalogs <- (definition, identity, windows) :: List.truncate 31 others)

                models

        member _.Current = Volatile.Read(&current)

        member _.MarkMcpLoaded(mounts) =
            lock gate (fun () -> loadedMcp <- mounts)

        member _.Reload() =
            read () |> Result.map (fun (saved, _, _, _) -> saved)

        member _.Get workdir =
            result {
                let! saved, previous, _, mounts = read ()

                let! project =
                    workdir
                    |> traverseOption (fun workdir ->
                        result {
                            let! fullPath = HostFilePath.fullPath workdir
                            let! model = Config.projectModel directory workdir saved
                            return model |> Option.map (fun configured -> fullPath, configured)
                        })

                return!
                    snapshot lookup directory mounts saved previous (Option.flatten project)
                    |> checkReply
            }

        member _.WithReloadNotices(view, notices) =
            withReloadNotices view notices |> checkReply

        member _.Update(expectedVersion, sections) =
            write (fun ((configuration, previous, _, _) as observed) ->
                let saved = configuration.document

                result {
                    do! check (expectedVersion = previous) SettingsWriteError.Conflict
                    let keys = List.map ConfigurationSection.key sections
                    do! check (not keys.IsEmpty) (SettingsWriteError.Refused "No settings sections were supplied.")

                    do!
                        check
                            ((Set.ofList keys).Count = keys.Length)
                            (SettingsWriteError.Refused "Duplicate settings section.")

                    return! List.fold apply saved sections |> replace observed
                })

        member _.AllowAlways(added: string list) =
            write (fun ((configuration, _, _, _) as observed) ->
                let saved = configuration.document

                let existing =
                    defaultArg
                        saved.permissions
                        {
                            mode = None
                            allow_unsandboxed = None
                            allow = None
                            ask = None
                            deny = None
                        }

                let allow = defaultArg existing.allow []

                let permissions =
                    { existing with
                        allow = Some(List.distinct (allow @ added))
                    }

                replace
                    observed
                    { saved with
                        permissions = Some permissions
                    }
                |> Result.map ignore)
