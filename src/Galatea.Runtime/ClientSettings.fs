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
            connection = ProviderConnection.Resolve model.definition.toDto
            model = model.model
            context_window = Config.previewWindow lookup model
            reasoning_effort = model.reasoningEffort
        }

    let private envPresent name =
        Environment.GetEnvironmentVariable name |> String.IsNullOrWhiteSpace |> not

    let private readiness (provider: ProviderDefinition) =
        let present, status =
            match provider with
            | ProviderDefinition.ApiKey(_, _, CredentialSource.Environment name) ->
                let present = envPresent name

                present,
                (if present then
                     "✓ " + name + " set"
                 else
                     "! " + name + " not set")
                + " · authentication not checked"
            | ProviderDefinition.ApiKey(_, _, CredentialSource.File path) ->
                match ApiKeyStore.check path with
                | Ok() -> true, "✓ API key file readable · authentication not checked"
                | Error reason -> false, "! " + reason
            | ProviderDefinition.ChatGpt(_, path) ->
                let local = ChatGptCredentials.localStatus DateTimeOffset.UtcNow path
                let status, command, canQuery = ChatGptCredentials.describe local.state

                canQuery,
                (match command with
                 | Some command -> status + " Run " + command + "."
                 | None -> status)

        {
            credential_present = present
            status = status
        }

    let private snapshot lookup loadedMcp (saved: HostConfiguration) version project =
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
            restart_required = Set.ofList saved.mcp <> Set.ofList loadedMcp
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

    let private withNotices (view: SettingsSnapshot) (notices: string list) =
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

    let private effortNotices lookup (saved: HostConfiguration) project =
        [
            "$.model", saved.model
            "$.classifier_model", saved.classifierModel
            "Project model", project
        ]
        |> List.choose (fun (path, binding) ->
            binding
            |> Option.bind (fun model ->
                model.reasoningEffort
                |> Option.bind (fun effort ->
                    let levels =
                        lookup model.definition model.model
                        |> Option.bind (fun item -> item.available.reasoning_levels)

                    match
                        ModelRegistry.bindRequest model.kind model.baseUrl model.model (Some effort) false
                        |> Result.bind (fun resolve -> resolve levels None)
                    with
                    | Ok _ -> None
                    | Error detail ->
                        Some
                            $"{path} reasoning_effort '{effort}': {detail} Choose a supported effort or clear the setting.")))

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

        match Galatea.UnixFileStatus.tryAcquireLock path with
        | Ok handle -> Ok handle
        | Error(Galatea.UnixFileStatus.FileLockError.Busy _) ->
            Error(SettingsWriteError.Refused "Another configuration writer holds config.lock. Retry the update.")
        | Error failure -> raise (Galatea.UnixFileStatus.lockException failure)


    let private currentIdentity =
        function
        | ProviderDefinition.ApiKey(_, _, source) ->
            ApiKeyStore.readSource source
            |> Result.toOption
            |> Option.map DiscoveryIdentity.ofApiKey
        | ProviderDefinition.ChatGpt(_, path) ->
            ChatGptCredentials.tryRead path
            |> Result.toOption
            |> Option.flatten
            |> Option.bind (fun registration ->
                registration.tokens
                |> Option.map (fun _ -> DiscoveryIdentity.ChatGpt(registration.clientId, registration.subject)))

    type State(directory: string, startup: HostConfiguration, readConfig) =
        let bindings = Config.ModelBindings()
        let configFile = Lock()
        let gate = Lock()
        let path = Config.configurationPath directory
        let mutable current = startup

        let mutable generation = 0L
        let mutable revision = 0L
        let mutable currentVersion = None

        let mutable catalogs: (ProviderDefinition * DiscoveryIdentity * Map<string, DiscoveredModel>) list =
            []

        let findCatalog definition =
            catalogs |> List.tryFind (fun (owner, _, _) -> owner = definition)

        let lookup definition slug =
            let find () = findCatalog definition

            match Galatea.Sync.withLock gate find with
            | None -> None
            | Some _ ->
                let identity = currentIdentity definition

                Galatea.Sync.withLock gate (fun () ->
                    find ()
                    |> Option.bind (fun (_, savedIdentity, models) ->
                        if Some savedIdentity = identity then
                            models.TryFind slug
                        else
                            catalogs <- catalogs |> List.filter (fun (owner, _, _) -> owner <> definition)
                            None))

        let lookupWindow lookup definition slug =
            lookup definition slug
            |> Option.bind (fun item -> item.available.context_window)

        let publish version next =
            if currentVersion <> Some version then
                currentVersion <- Some version
                revision <- revision + 1L

                if next.document.providers <> current.document.providers then
                    catalogs <- []
                    generation <- generation + 1L

                Volatile.Write(&current, next)

        let read () =
            // Keep disk observations and commits in file order while leaving catalog and credential reads independent.
            Galatea.Sync.withLock configFile (fun () ->
                readConfig directory
                |> Result.map (fun (configuration, version) ->
                    Galatea.Sync.withLock gate (fun () ->
                        publish version configuration
                        current, version, revision)))

        let replace mounts (saved: HostConfiguration, previous, expected) edit =
            result {
                let! next = Config.validate edit |> Result.mapError SettingsWriteError.Refused

                let bytes =
                    JsonCodec.writeBytes JsonCodec.indented (fun w -> JsonCodec.encode Config.documentFile w edit)

                do!
                    check
                        (bytes.Length <= ClientLimits.maxObjectUtf8Bytes)
                        (SettingsWriteError.Refused "Configuration exceeds 1 MiB.")

                let catalog =
                    if edit.providers = saved.document.providers then
                        lookup
                    else
                        fun _ _ -> None

                let version = Config.version bytes

                let! view =
                    snapshot (lookupWindow catalog) mounts next version None
                    |> fun view -> withNotices view (effortNotices catalog next None)
                    |> checkReply
                    |> Result.mapError SettingsWriteError.Refused

                let commit publishFile =
                    Galatea.Sync.withLock configFile (fun () ->
                        result {
                            use! _claim = claimConfig directory

                            let latest =
                                BoundedIO.readDirectFile ClientLimits.maxObjectUtf8Bytes "configuration" path

                            let versionMatches = Config.version latest = previous

                            return!
                                Galatea.Sync.withLock gate (fun () ->
                                    if not versionMatches || revision <> expected then
                                        Error SettingsWriteError.Conflict
                                    else
                                        publishFile ()
                                        publish version next
                                        Ok())
                        })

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

        member internal _.Bindings = bindings

        member _.LookupModel definition identity slug =
            Galatea.Sync.withLock gate (fun () ->
                findCatalog definition
                |> Option.bind (fun (_, owner, models) -> if owner = identity then models.TryFind slug else None))

        member _.LookupWindow = lookupWindow lookup

        member _.EffortNotices() =
            effortNotices lookup (Volatile.Read(&current)) None

        member _.BeginModelDiscovery(definition: ProviderDefinition) =
            let revision = Galatea.Sync.withLock gate (fun () -> generation)

            fun identity (models: DiscoveredModel list) ->
                let catalog =
                    models |> List.map (fun item -> item.available.slug, item) |> Map.ofList

                let observed = currentIdentity definition

                Galatea.Sync.withLock gate (fun () ->
                    if revision = generation && observed = Some identity then
                        let others = catalogs |> List.filter (fun (owner, _, _) -> owner <> definition)
                        catalogs <- (definition, identity, catalog) :: List.truncate 31 others)

                models |> List.map _.available

        member _.Current = Volatile.Read(&current)

        member _.AllowUnsandboxed() =
            (Volatile.Read(&current)).permissions.allowUnsandboxed

        member _.Reload() =
            read () |> Result.map (fun (saved, _, _) -> saved)

        member _.Get(workdir, loadedMcp) =
            result {
                let! saved, previous, _ = read ()

                let! project =
                    workdir
                    |> traverseOption (fun workdir ->
                        result {
                            let! fullPath = HostFilePath.fullPath workdir
                            let! model = Config.projectModel directory workdir saved
                            return model |> Option.map (fun configured -> fullPath, configured)
                        })

                let project = Option.flatten project
                let view = snapshot (lookupWindow lookup) loadedMcp saved previous project

                return!
                    withNotices view (effortNotices lookup saved (Option.map snd project))
                    |> checkReply
            }

        member _.WithReloadNotices(view, notices) =
            withNotices view (defaultArg view.notices [] @ notices) |> checkReply

        member _.Update(expectedVersion, sections, loadedMcp) =
            write (fun ((configuration, previous, _) as observed) ->
                let saved = configuration.document

                result {
                    do! check (expectedVersion = previous) SettingsWriteError.Conflict
                    let keys = List.map ConfigurationSection.key sections
                    do! check (not keys.IsEmpty) (SettingsWriteError.Refused "No settings sections were supplied.")

                    do!
                        check
                            ((Set.ofList keys).Count = keys.Length)
                            (SettingsWriteError.Refused "Duplicate settings section.")

                    return! List.fold apply saved sections |> replace loadedMcp observed
                })

        member _.AllowAlways(added: string list) =
            write (fun ((configuration, _, _) as observed) ->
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
                    []
                    observed
                    { saved with
                        permissions = Some permissions
                    }
                |> Result.map ignore)
