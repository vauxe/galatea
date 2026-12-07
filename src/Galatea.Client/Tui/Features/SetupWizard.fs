namespace Galatea.Tui

open System
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal

module SetupWizard =
    type ChatGptState =
        | Unregistered
        | SignedOut
        | ConsentRequired
        | Refreshable
        | Expired
        | RefreshPending
        | Invalid
        | Ready

    type Registration =
        {
            state: ChatGptState
            description: string
            email: string option
        }

    type LoginPrompt =
        {
            url: string
            sshCommand: string option
            browserOpened: bool
        }

    [<RequireQualifiedAccess>]
    type LoginOutcome =
        | SignedIn of restartRequired: bool
        | Cancelled
        | Failed of string

    [<RequireQualifiedAccess>]
    type ApiDiscoveryCredential =
        | Pasted of string
        | KeyFile of string
        | Environment of string

    type ModelDiscoverySource =
        | HostRegistration of provider: string option
        | LocalRegistration of path: string option
        | AnthropicApi of baseUrl: string * credential: ApiDiscoveryCredential
        | OpenAiApi of kind: ProviderKind * baseUrl: string * credential: ApiDiscoveryCredential

    [<RequireQualifiedAccess>]
    type SaveFailure =
        | Refused of string
        | Uncertain of string
        | Conflict of Result<SettingsSnapshot, string>

    [<NoEquality; NoComparison>]
    type Services =
        {
            settings: CancellationToken -> Task<Result<SettingsSnapshot, string>>
            writeKey: string -> string -> Result<string, string>
            discardKey: string -> Result<unit, string>
            chatGptStatus: string option -> Registration
            chatGptLogin:
                (LoginPrompt -> unit)
                    -> string option
                    -> bool
                    -> string option list
                    -> CancellationToken
                    -> Task<LoginOutcome>
            models: ModelDiscoverySource -> CancellationToken -> Task<Result<AvailableModel list, string>>
            companionPacks: unit -> CompanionPack list * string list
            install:
                PackReleaseSpec
                    -> (CompanionDownloadProgress -> unit)
                    -> CancellationToken
                    -> Task<Result<CompanionPack, string>>
            save:
                string -> ConfigurationSection list -> CancellationToken -> Task<Result<SettingsSnapshot, SaveFailure>>
            saveCompanion: CompanionOptions -> CompanionOptions -> Task<Result<ClientPreferences, string>>
            sandboxHint: unit -> string option
        }

    [<RequireQualifiedAccess>]
    type ProviderChoice =
        | Existing of string
        | Preset of ProviderPreset

    [<NoComparison>]
    type ProviderForm =
        {
            choice: ProviderChoice
            name: TextEditor
            endpoint: TextEditor
            advanced: bool
        }

    type ApiProvider =
        {
            name: string
            kind: ProviderKind
            endpoint: string option
            defaultModel: string option
            existing: bool
        }

    type ChatGptProvider =
        {
            name: string
            path: string option
            existing: bool
        }

    [<NoComparison>]
    type ApiCredential =
        | ExistingEnv of name: string * ready: bool
        | File of path: string * ready: bool
        | Paste of TextEditor

    type ChatGptPhase =
        | Checking of Guid
        | Registered of Registration
        | SigningIn of id: Guid * status: Registration * prompt: LoginPrompt option * cancelling: bool

    [<NoComparison>]
    type Credential<'Registration> =
        | ApiKey of ApiProvider * ApiCredential
        | ChatGpt of ChatGptProvider * 'Registration

    type Discovery =
        | Unrequested
        | Discovering of Guid
        | Discovered
        | DiscoveryFailed of string

    type ModelSave =
        | Editing
        | WritingKey of Guid * model: string
        | SavingConfig of Guid * model: string * pendingKey: string option

    [<RequireQualifiedAccess>]
    type ModelChoice =
        | Catalog of slug: string
        | Custom

    [<RequireQualifiedAccess>]
    type ModelCandidate =
        | Catalog of slug: string * displayName: string
        | Custom of slug: string

        member this.slug =
            match this with
            | Catalog(slug, _)
            | Custom slug -> slug

        member this.choice =
            match this with
            | Catalog(slug, _) -> ModelChoice.Catalog slug
            | Custom _ -> ModelChoice.Custom

    [<NoComparison>]
    type ModelForm =
        {
            credential: Credential<Registration>
            query: TextEditor
            selected: ModelChoice option
            modelEdited: bool
            reasoningEffort: string option
            reasoningEdited: bool
            discovery: Discovery
            save: ModelSave
        }

    [<NoComparison>]
    type DownloadScope =
        | Single of Guid * PackReleaseSpec
        | Batch of active: Map<Guid, PackReleaseSpec> * pending: PackReleaseSpec list

    [<NoComparison>]
    type Download =
        {
            scope: DownloadScope
            progress: Map<string, CompanionDownloadProgress>
            cancelling: bool
        }

        member this.active =
            match this.scope with
            | Single(id, spec) -> Map.ofList [ id, spec ]
            | Batch(active, _) -> active

        member this.pending =
            match this.scope with
            | Single _ -> []
            | Batch(_, pending) -> pending

        member this.tryRelease id =
            match this.scope with
            | Single(key, spec) when key = id -> Some spec
            | Single _ -> None
            | Batch(active, _) -> active.TryFind id

    [<NoComparison>]
    type CompanionActivity =
        | OfferDownload
        | Idle
        | ConfirmDownload of PackReleaseSpec
        | Downloading of Download
        | SavingCompanion of Guid

    [<NoComparison>]
    type CompanionForm =
        {
            options: CompanionOptions
            focus: int
            failures: Map<string, string>
            activity: CompanionActivity
        }

    [<NoComparison>]
    type Step =
        | Provider of ProviderForm
        | Credential of Credential<ChatGptPhase>
        | Model of ModelForm
        | Companion of CompanionForm

    [<RequireQualifiedAccess>]
    type Reaction =
        | Idle
        | Waiting
        | Error

    type Feedback =
        | Confirm of string
        | Notice of string
        | Problem of string
        | CopyProblem of string

    type EntryMode =
        | Onboarding
        | ManageChatGpt

    type CredentialDestination =
        | Providers
        | ChooseModel

    type Baseline =
        | Loading of Guid
        | LoadFailed of string
        | ReadySettings

    [<RequireQualifiedAccess; NoComparison>]
    type ProviderHint =
        | Keep
        | Custom
        | Character of PackReleaseSpec

    module ProviderHint =
        let release =
            function
            | ProviderHint.Character spec -> Some spec
            | _ -> None

    [<NoComparison>]
    type Model =
        {
            mode: EntryMode
            settings: Baseline
            packScan: Guid option
            companionSync: (Guid * CompanionOptions) option
            providerHint: ProviderHint
            providerDraft: ProviderForm option
            packDiagnostics: string list
            attached: bool
            step: Step
            copyAttempt: Guid option
            feedback: Feedback option
            sandbox: string option
            restart: bool
            retryModel: string option
        }

        member this.baselineError =
            match this.settings with
            | LoadFailed reason -> Some reason
            | _ -> None

        member this.loading =
            match this.settings with
            | Loading id -> Some id
            | _ -> None

        member this.error =
            match this.feedback with
            | Some(Problem reason)
            | Some(CopyProblem reason) -> Some reason
            | _ -> None

    [<NoComparison>]
    type Data =
        {
            settings: SettingsSnapshot option
            preferences: ClientPreferences
            packs: CompanionPack list
            models: AvailableModel list option
        }

    let baseline (data: Data) (state: Model) =
        match state.settings with
        | ReadySettings -> data.settings
        | _ -> None

    [<RequireQualifiedAccess>]
    type Field =
        | Name
        | Endpoint
        | Key
        | ModelId

    [<RequireQualifiedAccess>]
    type CredentialChoice =
        | Paste
        | ExistingFile

    type private SavePlan =
        | PrivateKey of provider: string * secret: string
        | SettingsUpdate of version: string * sections: ConfigurationSection list

    [<RequireQualifiedAccess>]
    [<NoComparison>]
    type Effect =
        | Load of Guid
        | CheckSandbox
        | DiscoverPacks of Guid
        | CheckRegistration of Guid * path: string option
        | Login of Guid * path: string option * consent: bool * configuredPaths: string option list
        | CancelLogin of Guid
        | Copy of attemptId: Guid * text: string
        | DiscoverModels of Guid * ModelDiscoverySource
        | CancelModelDiscovery of Guid
        | WriteKey of Guid * provider: string * secret: string
        | Save of Guid * version: string * sections: ConfigurationSection list * pendingKey: string option
        | Download of Guid * PackReleaseSpec
        | CancelDownload of Guid
        | SaveCompanion of Guid * baseline: CompanionOptions * edited: CompanionOptions

    [<RequireQualifiedAccess>]
    [<NoComparison>]
    type Msg =
        | SelectProvider of ProviderChoice
        | ToggleAdvanced
        | ToggleRegion
        | Edit of Field * TextEditor
        | SelectCredential of CredentialChoice
        | CycleReasoning of int
        | MoveModel of int
        | SelectModel of int
        | RefreshModels
        | Login
        | ChooseChatGptModel
        | Back
        | Advance
        | Escape
        | Cancel
        | SkipCharacter
        | ScrollTiles of int
        | FocusTile of int
        | PickTile of int
        | SelectCompanion of CompanionMode
        | ChangeDisplay of int
        | ChangeColor
        | Download
        | SettingsLoaded of Guid * Result<SettingsSnapshot, string>
        | SandboxChecked of string option
        | PacksDiscovered of Guid * CompanionPack list * diagnostics: string list
        | OperationNotice of string
        | PackScanFailed of Guid * string
        | RegistrationFailed of Guid * string
        | RegistrationChecked of Guid * Registration
        | LoginPromptReady of Guid * LoginPrompt
        | CancelLogin
        | CopyFrameText of text: string
        | CopyFinished of attemptId: Guid * Result<ClipboardDelivery, string>
        | LoginFinished of Guid * Registration * LoginOutcome
        | ModelsLoaded of Guid * Result<AvailableModel list, string>
        | KeyWritten of Guid * Result<string, string>
        | Saved of Guid * Result<SettingsSnapshot, SaveFailure> * cleanupNote: string option
        | DownloadProgress of Guid * CompanionDownloadProgress
        | DownloadFinished of Guid * Result<CompanionPack, string>
        | CompanionSaved of Guid * Result<ClientPreferences, string>

    type Outcome =
        | Continue
        | CredentialClosed of ChatGptProvider * CredentialDestination
        | ModelSaved of SettingsSnapshot * string * string * effort: string option * restart: bool
        | PreferencesSaved of ClientPreferences
        | Cancel

    let private editor value = (TextEditor value).MoveDocumentEnd()
    let private text (editor: TextEditor) = editor.Text.Trim()

    let private optional value =
        if String.IsNullOrWhiteSpace value then None else Some value

    let private providers settings =
        settings
        |> Option.bind (fun snapshot -> snapshot.config.providers)
        |> Option.defaultValue Map.empty

    let private unusedName existing (preset: ProviderPreset) =
        let rec available name suffix =
            if Map.containsKey name existing then
                available $"{preset.name}-{suffix}" (suffix + 1)
            else
                name

        available preset.name 2

    let private providerForm baseline choice =
        let existing = providers baseline

        let name, endpoint =
            match choice with
            | ProviderChoice.Existing name ->
                let found = existing[name]
                name, found.base_url
            | ProviderChoice.Preset preset -> unusedName existing preset, preset.baseUrl

        {
            choice = choice
            name = editor name
            endpoint = editor (defaultArg endpoint "")
            advanced = false
        }

    let providerChoices baseline =
        [
            for KeyValue(name, _) in providers baseline do
                ProviderChoice.Existing name
            for preset in ProviderPresets.all do
                ProviderChoice.Preset preset
        ]

    let private roster activity options =
        Companion
            {
                options = options
                focus = 4
                failures = Map.empty
                activity = activity
            }

    let installed (data: Data) (release: PackReleaseSpec) =
        data.packs |> List.tryFind (fun pack -> pack.Id = release.Id)

    let hasRelease data =
        CompanionReleaseCatalog.all |> List.exists (installed data >> Option.isSome)

    let private initial mode attached (data: Data) choice =
        let preferences = data.preferences
        let baseline = data.settings
        let form = providerForm baseline choice
        let packScan = Guid.NewGuid()

        {
            mode = mode
            settings =
                match baseline with
                | Some _ -> ReadySettings
                | None -> Loading(Guid.NewGuid())
            packScan = Some packScan
            companionSync = None
            providerHint = ProviderHint.Keep
            providerDraft = None
            packDiagnostics = []
            attached = attached
            step =
                if preferences.avatar.IsSome then
                    Provider form
                else
                    roster (if hasRelease data then Idle else OfferDownload) preferences.companion
            copyAttempt = None
            feedback = None
            sandbox = None
            restart = false
            retryModel = None
        },
        Effect.DiscoverPacks packScan

    let start attached (data: Data) =
        let model, scan =
            initial Onboarding attached data (providerChoices data.settings |> List.head)

        model,
        [
            for id in Option.toList model.loading do
                Effect.Load id
            scan
            Effect.CheckSandbox
        ]

    let private validEndpoint (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, NonNull url ->
            (url.Scheme = Uri.UriSchemeHttps || url.Scheme = Uri.UriSchemeHttp)
            && url.Host.Length > 0
            && url.UserInfo = ""
            && url.Query = ""
            && url.Fragment = ""
        | _ -> false

    let private compatiblePreset name (dto: ProviderDto) (release: PackReleaseSpec option) =
        ProviderPresets.savedCompatible name dto.base_url
        |> Option.orElseWith (fun () ->
            release
            |> Option.filter (fun spec ->
                spec.ModelMatch
                |> List.exists (fun hint ->
                    name.Contains(hint, StringComparison.OrdinalIgnoreCase)
                    || (dto.base_url
                        |> Option.exists (fun url -> url.Contains(hint, StringComparison.OrdinalIgnoreCase)))))
            |> Option.bind (fun spec -> ProviderPresets.forCharacter spec.Id))

    let private presetFor name dto release =
        function
        | ProviderKind.OpenAiCompat ->
            compatiblePreset name dto release
            |> Option.defaultValue ProviderPresets.compatible
        | ProviderKind.Anthropic -> ProviderPresets.anthropic
        | ProviderKind.OpenAi -> ProviderPresets.openAi
        | ProviderKind.ChatGpt -> ProviderPresets.chatGpt

    let savedCredential (baseline: SettingsSnapshot) (provider: ApiProvider) =
        if provider.existing then
            let dto = (providers (Some baseline))[provider.name]

            let ready =
                baseline.provider_readiness.TryFind provider.name
                |> Option.exists _.credential_present

            match dto.key_file, dto.key_env with
            | Some path, _ -> Some(File(path, ready))
            | _, Some variable -> Some(ExistingEnv(variable, ready))
            | _ -> None
        else
            None

    let private credentialFrom baseline release (form: ProviderForm) =
        let name = text form.name
        let endpoint = text form.endpoint |> optional

        let choose existing authFile (preset: ProviderPreset) =
            if preset.kind = ProviderKind.ChatGpt then
                Ok(
                    ChatGpt(
                        {
                            name = name
                            path = authFile
                            existing = existing
                        },
                        ()
                    )
                )
            else
                let provider =
                    {
                        name = name
                        kind = preset.kind
                        endpoint = endpoint
                        defaultModel = preset.model
                        existing = existing
                    }

                let credential =
                    savedCredential baseline provider
                    |> Option.defaultWith (fun () -> Paste(editor ""))

                Ok(ApiKey(provider, credential))

        match form.choice with
        | ProviderChoice.Existing name ->
            let dto = (providers (Some baseline))[name]

            choose true dto.auth_file (presetFor name dto release dto.kind)
        | ProviderChoice.Preset preset ->
            if not (AgentDirectory.validProviderName name) then
                Error "Use 1–64 letters, digits, underscores, or hyphens for the provider name."
            elif (providers (Some baseline)).ContainsKey name then
                Error "That provider name is already in use. Choose another name under Custom provider name."
            elif preset.kind = ProviderKind.OpenAiCompat && endpoint.IsNone then
                Error "Enter the Base URL for the compatible endpoint."
            elif endpoint |> Option.exists (validEndpoint >> not) then
                Error "Enter an HTTP or HTTPS Base URL without credentials, a query, or a fragment."
            else
                choose false None preset

    let private ready registration =
        registration.state = Ready || registration.state = Refreshable

    let private checkRegistration (provider: ChatGptProvider) state =
        let id = Guid.NewGuid()

        { state with
            step = Credential(ChatGpt(provider, Checking id))
            feedback = None
        },
        [ Effect.CheckRegistration(id, provider.path) ]

    let manageChatGpt (data: Data) provider =
        let state, scan =
            initial ManageChatGpt true data (ProviderChoice.Existing provider.name)

        let checking, work = checkRegistration provider state
        checking, work @ [ scan ]

    let private registrationSource attached (provider: ChatGptProvider) =
        match attached, provider.existing, provider.path with
        | true, false, None -> HostRegistration None
        | true, true, _ -> HostRegistration(Some provider.name)
        | _ -> LocalRegistration provider.path

    let private cancelModelDiscovery form =
        [
            match form.discovery with
            | Discovering id -> Effect.CancelModelDiscovery id
            | _ -> ()
        ]

    let discoverySource state credential =
        match credential with
        | ChatGpt(provider, _) -> Some(registrationSource state.attached provider)
        | ApiKey(provider, key) ->
            match key with
            | (ExistingEnv _ | File _) when state.attached && provider.existing ->
                Some(HostRegistration(Some provider.name))
            | _ ->
                let credential =
                    match key with
                    | ExistingEnv(name, _) -> ApiDiscoveryCredential.Environment name
                    | File(path, _) -> ApiDiscoveryCredential.KeyFile path
                    | Paste editor -> ApiDiscoveryCredential.Pasted(text editor)

                let endpoint = defaultArg provider.endpoint provider.kind.defaultBaseUrl

                match provider.kind with
                | ProviderKind.Anthropic -> Some(AnthropicApi(endpoint, credential))
                | ProviderKind.OpenAi
                | ProviderKind.OpenAiCompat -> Some(OpenAiApi(provider.kind, endpoint, credential))
                | ProviderKind.ChatGpt -> None

    let private discover state form =
        match discoverySource state form.credential with
        | Some source ->
            let id = Guid.NewGuid()

            { state with
                step = Model { form with discovery = Discovering id }
            },
            cancelModelDiscovery form @ [ Effect.DiscoverModels(id, source) ]
        | None -> { state with step = Model form }, []

    let providerName =
        function
        | ApiKey(provider, _) -> provider.name
        | ChatGpt(provider, _) -> provider.name

    let private presetModel =
        function
        | ApiKey(provider, _) -> provider.defaultModel
        | ChatGpt _ -> None

    let private configuredModels data state credential =
        let name = providerName credential

        (baseline data state)
        |> Option.bind (fun snapshot -> snapshot.provider_models.TryFind name)
        |> Option.defaultValue []

    let private suggestions data state credential =
        List.distinct (configuredModels data state credential @ Option.toList (presetModel credential))

    let private catalogModels (data: Data) state credential =
        [
            for item in Option.defaultValue [] data.models do
                item.slug, item.display_name
            for slug in suggestions data state credential do
                slug, slug
        ]
        |> List.distinctBy fst

    let hasCatalogModels (data: Data) state credential =
        not (catalogModels data state credential).IsEmpty

    let modelCandidates (data: Data) state (form: ModelForm) =
        let catalog = catalogModels data state form.credential

        if catalog.IsEmpty then
            []
        else
            let query = text form.query

            let matching =
                catalog
                |> List.filter (fun (slug, name) -> query = "" || AvailableModel.matches query slug name)
                |> List.map ModelCandidate.Catalog

            let exactCatalogMatch =
                query <> ""
                && catalog
                   |> List.exists (fun (slug, _) -> String.Equals(slug, query, StringComparison.Ordinal))

            if query <> "" && not exactCatalogMatch then
                matching @ [ ModelCandidate.Custom query ]
            else
                matching

    let selectedModelIndex (candidates: ModelCandidate list) (form: ModelForm) =
        if candidates.IsEmpty then
            -1
        else
            form.selected
            |> Option.bind (fun choice -> candidates |> List.tryFindIndex (fun candidate -> candidate.choice = choice))
            |> Option.defaultValue 0

    let private selectionForQuery (candidates: ModelCandidate list) (query: string) (previous: ModelChoice option) =
        let find choice =
            candidates |> List.tryFind (fun candidate -> candidate.choice = choice)

        let exact =
            if query = "" then
                None
            else
                find (ModelChoice.Catalog query)

        exact
        |> Option.orElseWith (fun () ->
            match previous with
            | Some(ModelChoice.Catalog _ as choice) -> find choice
            | _ -> None)
        |> Option.orElseWith (fun () -> List.tryHead candidates)
        |> Option.map _.choice

    let resolvedModel (data: Data) state (form: ModelForm) =
        match form.save with
        | WritingKey(_, model)
        | SavingConfig(_, model, _) -> model
        | Editing ->
            let candidates = modelCandidates data state form

            if candidates.IsEmpty then
                text form.query
            else
                candidates
                |> List.tryItem (selectedModelIndex candidates form)
                |> Option.map _.slug
                |> Option.defaultValue ""

    let reasoning (data: Data) state (form: ModelForm) =
        let slug = resolvedModel data state form

        let kind, endpoint =
            match form.credential with
            | ApiKey(provider, _) -> provider.kind, provider.endpoint
            | ChatGpt _ -> ProviderKind.ChatGpt, None

        let live =
            data.models |> Option.bind (List.tryFind (fun model -> model.slug = slug))

        AvailableModel.reasoning live kind endpoint slug

    let private selectReasoning data state form =
        let slug = resolvedModel data state form

        let saved =
            (baseline data state)
            |> Option.bind _.config.model
            |> Option.filter (fun model -> model.provider = providerName form.credential && model.model = slug)
            |> Option.bind _.reasoning_effort
            |> Option.filter ModelReasoning.isEffort

        let effort =
            match reasoning data state form with
            | ReasoningSupport.Supported(levels, preferred) ->
                (if form.reasoningEdited then form.reasoningEffort else saved)
                |> Option.filter (fun value -> List.contains value levels)
                |> Option.defaultValue preferred
                |> Some
            | ReasoningSupport.Unknown -> saved
            | ReasoningSupport.Unsupported -> None

        { form with reasoningEffort = effort }

    let modelBadge data state credential slug =
        let starter =
            match credential with
            | ChatGpt _ -> ProviderPresets.chatGpt.model
            | ApiKey _ -> presetModel credential

        if starter = Some slug then
            "recommended"
        elif List.contains slug (configuredModels data state credential) then
            "configured"
        else
            ""

    let private restoreModel data state model (form: ModelForm) =
        let catalog = catalogModels data state form.credential
        let filter = text form.query

        let query, selected =
            match
                catalog
                |> List.tryFind (fun (slug, _) -> String.Equals(slug, model, StringComparison.Ordinal))
            with
            | Some(slug, name) ->
                let query =
                    if AvailableModel.matches filter slug name then
                        form.query
                    else
                        editor ""

                query, Some(ModelChoice.Catalog slug)
            | None ->
                let query = if filter = model then form.query else editor model
                query, (if catalog.IsEmpty then None else Some ModelChoice.Custom)

        { form with
            query = query
            selected = selected
            save = Editing
        }

    let private modelEntry data (state: Model) credential =
        let query, selected =
            match suggestions data state credential with
            | first :: _ -> editor "", Some(ModelChoice.Catalog first)
            | [] ->
                let starter =
                    match credential, state.providerHint with
                    | ChatGpt({ existing = false }, _), ProviderHint.Character _ -> ProviderPresets.chatGpt.model
                    | _ -> None

                editor (defaultArg starter ""), None

        let form =
            {
                credential = credential
                query = query
                selected = selected
                modelEdited = state.retryModel.IsSome
                reasoningEffort = None
                reasoningEdited = false
                discovery = Unrequested
                save = Editing
            }

        let form =
            match state.retryModel with
            | Some model -> restoreModel data state model form
            | None -> form

        discover
            { state with
                feedback = None
                retryModel = None
            }
            form

    let credentialReference =
        function
        | ApiKey(_, ExistingEnv(name, _)) -> name
        | ApiKey(_, File(path, _)) -> "Key file · " + path
        | ApiKey(_, Paste _) -> "Private key file"
        | ChatGpt(provider, _) -> defaultArg provider.path "ChatGPT registration"

    let tiles =
        let releases = CompanionReleaseCatalog.all |> List.map Some
        List.take 4 releases @ [ None ] @ List.skip 4 releases

    let tileName (release: PackReleaseSpec) = release.DisplayName.Split(' ')[0]

    let private suggestedProvider baseline (release: PackReleaseSpec option) =
        let preset =
            match release |> Option.map _.Id with
            | Some "claude" -> ProviderPresets.anthropic
            | Some "gpt" -> ProviderPresets.chatGpt
            | Some id ->
                ProviderPresets.forCharacter id
                |> Option.defaultValue ProviderPresets.compatible
            | _ -> ProviderPresets.compatible

        let matches (name: string, dto: ProviderDto) =
            match release with
            | None -> false
            | Some _ when preset = ProviderPresets.chatGpt || preset = ProviderPresets.anthropic ->
                dto.kind = preset.kind
            | Some _ ->
                dto.kind = ProviderKind.OpenAiCompat
                && compatiblePreset name dto release = Some preset

        let saved = providers baseline |> Map.toList

        saved
        |> List.tryFind matches
        |> Option.orElseWith (fun () ->
            match release with
            | Some spec when spec.Id = "gpt" ->
                saved
                |> List.tryFind (fun (_, dto) -> dto.kind = ProviderKind.OpenAi || dto.kind = ProviderKind.ChatGpt)
            | _ -> None)
        |> Option.map (fst >> ProviderChoice.Existing)
        |> Option.defaultValue (ProviderChoice.Preset preset)

    let private characterForChoice
        (baseline: SettingsSnapshot option)
        (packs: CompanionPack list)
        (choice: ProviderChoice)
        =
        let hint =
            match choice with
            | ProviderChoice.Preset preset ->
                ProviderPresets.characterForKindAndEndpoint preset.kind preset.name preset.baseUrl
            | ProviderChoice.Existing name ->
                (providers baseline).TryFind name
                |> Option.bind (fun dto -> ProviderPresets.characterForKindAndEndpoint dto.kind name dto.base_url)

        match hint, choice with
        | Some id, _ -> packs |> List.tryFind (fun pack -> pack.Id = id)
        | None, ProviderChoice.Existing name ->
            CompanionValidation.matching (fun (pack: CompanionPack) -> pack.ModelMatch) packs (Some name)
        | _ -> None

    let private desiredCompanion (data: Data) state =
        state.companionSync
        |> Option.map snd
        |> Option.defaultValue data.preferences.companion

    let preview (data: Data) (state: Model) =
        let options = desiredCompanion data state
        let withOptions pack = options, pack

        let resolve model provider fallback =
            CompanionCatalog.resolve options.Mode model (Some provider) fallback data.packs

        let credentialPreview model credential =
            let kind, endpoint =
                match credential with
                | ApiKey(provider, _) -> provider.kind, provider.endpoint
                | ChatGpt _ -> ProviderKind.ChatGpt, None

            let name = providerName credential

            resolve model name (ProviderPresets.characterForKindAndEndpoint kind name endpoint)
            |> Option.map withOptions

        match state.step with
        | _ when data.preferences.avatar.IsSome -> None
        | Companion form ->
            tiles
            |> List.tryItem form.focus
            |> Option.flatten
            |> Option.bind (installed data)
            |> Option.map (fun pack -> form.options, pack)
        | _ when options.Mode = CompanionMode.Off -> None
        | Provider form ->
            characterForChoice (baseline data state) data.packs form.choice
            |> Option.orElseWith (fun () ->
                let model =
                    match form.choice with
                    | ProviderChoice.Preset preset -> preset.model
                    | ProviderChoice.Existing _ -> None

                resolve model (text form.name) None)
            |> Option.map withOptions
        | Credential credential -> credentialPreview (presetModel credential) credential
        | Model form -> credentialPreview (optional (resolvedModel data state form)) form.credential

    let reaction (state: Model) =
        let waiting =
            state.loading.IsSome
            || (match state.step with
                | Credential(ChatGpt(_, (Checking _ | SigningIn _))) -> true
                | Model { save = WritingKey _ | SavingConfig _ }
                | Model { discovery = Discovering _ } -> true
                | Companion {
                                activity = SavingCompanion _ | Downloading _
                            } -> true
                | _ -> false)

        if waiting then
            Reaction.Waiting
        elif state.error.IsSome then
            Reaction.Error
        else
            match state.step with
            | Model { discovery = DiscoveryFailed _ }
            | Credential(ApiKey(_, (File(_, false) | ExistingEnv(_, false))))
            | Credential(ChatGpt(_,
                                 Registered {
                                                state = Invalid | Expired | RefreshPending
                                            })) -> Reaction.Error
            | _ -> Reaction.Idle

    let focusKey (data: Data) state =
        match state.step with
        | Provider _ when (baseline data state).IsSome -> "setup:providers"
        | Provider _ -> "setup:advance"
        | Credential(ApiKey(_, Paste _)) -> "setup:Key"
        | Credential(ChatGpt(_, Checking _)) -> "setup:back"
        | Credential(ChatGpt(_, SigningIn _)) -> "setup:cancel-login"
        | Credential _ -> "setup:advance"
        | Model { save = Editing } -> "setup:ModelId"
        | Model _ -> "setup:advance"
        | Companion { activity = Downloading _ } -> "setup:cancel-download"
        | Companion { activity = Idle; focus = index } -> $"setup:tile-%d{index}"
        | Companion _ -> "setup:download"

    let stepNumber state =
        match state.step with
        | Provider _ -> 2
        | Credential _ -> 3
        | Model _ -> 4
        | Companion _ -> 1

    let pointerScope state =
        match state.step with
        | Companion form ->
            match form.activity with
            | OfferDownload -> "offer" :> obj
            | Idle -> "wall" :> obj
            | ConfirmDownload spec -> spec.Id :> obj
            | Downloading _ -> "downloading" :> obj
            | SavingCompanion id -> id :> obj
        | Credential(ChatGpt(_, SigningIn(id, _, prompt, cancelling))) -> (id, prompt.IsSome, cancelling) :> obj
        | _ -> (stepNumber state) :> obj

    let focusAfter data message previous next =
        let changedStep =
            previous |> Option.forall (fun prior -> stepNumber prior <> stepNumber next)

        let changedControls =
            match message, next.step with
            | Some Msg.Escape, Model { save = Editing } -> true
            | _, Model { save = Editing } when
                previous
                |> Option.exists (fun prior ->
                    match prior.step with
                    | Model { save = WritingKey _ | SavingConfig _ } -> true
                    | _ -> false)
                ->
                true
            | Some(Msg.SettingsLoaded _), _ -> stepNumber next = 2
            | Some(Msg.PacksDiscovered _ | Msg.PackScanFailed _), _ ->
                previous
                |> Option.exists (fun prior ->
                    match prior.step, next.step with
                    | Companion { activity = OfferDownload }, Companion _ ->
                        prior.packScan.IsSome && next.packScan.IsNone
                    | Companion { activity = Idle }, Companion { activity = OfferDownload } -> true
                    | _ -> false)
            | Some(Msg.Back | Msg.Escape), _ when stepNumber next = 1 -> true
            | Some(Msg.SelectCredential _), _
            | Some(Msg.RegistrationFailed _), _
            | Some(Msg.RegistrationChecked _), _
            | Some(Msg.LoginFinished _), _
            | Some(Msg.PickTile _), _
            | Some Msg.Download, _
            | Some(Msg.DownloadFinished _), _ -> true
            | _ -> false

        match message, next.step with
        | _, Credential(ChatGpt(_, SigningIn(_, _, _, false))) when
            previous
            |> Option.forall (fun prior -> focusKey data prior <> focusKey data next)
            ->
            Some(focusKey data next)
        | Some Msg.ToggleAdvanced, Provider { advanced = true } -> Some "setup:Name"
        | _ when
            changedStep
            || (changedControls
                && (previous |> Option.exists (fun prior -> not (obj.ReferenceEquals(prior, next)))))
            ->
            Some(focusKey data next)
        | _ -> None

    let private prepareSave (baseline: SettingsSnapshot) (model: string) (form: ModelForm) =
        let name = providerName form.credential
        let existing = providers (Some baseline)

        let reuse, kind =
            match form.credential with
            | ApiKey(provider, _) -> provider.existing, provider.kind
            | ChatGpt(provider, _) -> provider.existing, ProviderKind.ChatGpt

        let previous = existing.TryFind name

        if model = "" then
            Error "Enter a model ID."
        elif not reuse && previous.IsSome then
            Error "That provider name is now in use. Go back and choose a different name."
        elif reuse && (previous |> Option.forall (fun provider -> provider.kind <> kind)) then
            Error "The provider was changed or removed. Go back and select a provider."
        else
            let setProvider provider =
                let binding =
                    baseline.config.model
                    |> Option.filter (fun binding -> binding.provider = name)
                    |> Option.map (fun binding -> { binding with model = model })
                    |> Option.defaultValue
                        {
                            provider = name
                            model = model
                            max_tokens = None
                            context_window = None
                            reasoning_effort = None
                            reasoning_summary = None
                        }

                Ok(
                    SettingsUpdate(
                        baseline.version,
                        [
                            ConfigurationSection.Providers(Some(existing.Add(name, provider)))
                            ConfigurationSection.Model(
                                Some
                                    { binding with
                                        reasoning_effort = form.reasoningEffort
                                    }
                            )
                        ]
                    )
                )

            RequestChecks.modelOptions (Some name) (Some model) None
            |> Result.bind (fun () ->
                match form.credential with
                | ApiKey(provider, credential) ->
                    let endpoint =
                        if reuse then
                            previous |> Option.bind _.base_url
                        else
                            provider.endpoint

                    let saveCredential source =
                        ApiKeyDialect.tryOfKind provider.kind
                        |> ResultWorkflow.ofOption "Choose an API-key provider."
                        |> Result.bind (fun dialect -> setProvider (ProviderDto.ApiKey(dialect, endpoint, source)))

                    match credential with
                    | ExistingEnv(variable, _) -> saveCredential (CredentialSource.Environment variable)
                    | File(path, _) -> saveCredential (CredentialSource.File path)
                    | Paste value -> Ok(PrivateKey(name, value.Text))
                | ChatGpt(provider, _) -> setProvider (ProviderDto.ChatGpt provider.path))

    let private startSave data pendingKey state form =
        let model = resolvedModel data state form

        let plan =
            match baseline data state with
            | Some baseline -> prepareSave baseline model form
            | _ -> Error "Load settings before saving a model."

        match plan with
        | Error reason ->
            { state with
                step = Model { form with save = Editing }
                feedback = Some(Problem reason)
            },
            []
        | Ok(PrivateKey(provider, secret)) ->
            let id = Guid.NewGuid()

            { state with
                step =
                    Model
                        { form with
                            save = WritingKey(id, model)
                        }
                feedback = None
            },
            [ Effect.WriteKey(id, provider, secret) ]
        | Ok(SettingsUpdate(version, sections)) ->
            let id = Guid.NewGuid()

            { state with
                step =
                    Model
                        { form with
                            save = SavingConfig(id, model, pendingKey)
                        }
                feedback = None
            },
            [ Effect.Save(id, version, sections, pendingKey) ]

    let discardPendingKey path failure =
        match failure with
        | SaveFailure.Uncertain _ -> false
        | SaveFailure.Conflict(Ok latest) ->
            providers (Some latest)
            |> Map.forall (fun _ provider -> provider.key_file <> Some path)
        | SaveFailure.Conflict(Error _)
        | SaveFailure.Refused _ -> true

    let private finishCopy id result state =
        if state.copyAttempt <> Some id then
            state
        else
            let feedback =
                match state.feedback, result with
                | Some(Problem _), _ -> state.feedback
                | _, Ok ClipboardDelivery.Native -> Some(Confirm "✓ Copied.")
                | _, Ok ClipboardDelivery.Terminal -> Some(Confirm "✓ Sent to terminal clipboard.")
                | _, Error reason -> Some(CopyProblem reason)

            { state with
                copyAttempt = None
                feedback = feedback
            }

    let private transition (data: Data) message (state: Model) setData =
        let stay next = next, [], Continue
        let effects (next, commands) = next, commands, Continue

        let selectCandidate (form: ModelForm) (candidate: ModelCandidate) =
            stay
                { state with
                    step =
                        Model
                            { form with
                                selected = Some candidate.choice
                                modelEdited = true
                            }
                    feedback = None
                }

        let error message =
            stay
                { state with
                    feedback = Some(Problem message)
                }

        let providerForReturn (current: Model) =
            current.providerDraft
            |> Option.defaultWith (fun () ->
                let settings = baseline data current

                let choice =
                    match current.providerHint with
                    | ProviderHint.Keep -> List.head (providerChoices settings)
                    | hint -> suggestedProvider settings (ProviderHint.release hint)

                providerForm settings choice)

        let saveSelectionFrom current form hint =
            let id = Guid.NewGuid()

            effects (
                { current with
                    step =
                        Companion
                            { form with
                                activity = SavingCompanion id
                            }
                    providerDraft =
                        match hint with
                        | ProviderHint.Keep -> current.providerDraft
                        | _ -> None
                    companionSync = None
                    providerHint = hint
                    feedback = None
                },
                [ Effect.SaveCompanion(id, desiredCompanion data current, form.options) ]
            )

        let saveSelection = saveSelectionFrom state

        let download (current: Model) form job slots =
            effects (
                { current with
                    step = Companion { form with activity = Downloading job }
                },
                List.map Effect.Download slots
            )

        let scheduleBatch
            (current: Model)
            form
            job
            (active: Map<Guid, PackReleaseSpec>)
            (pending: PackReleaseSpec list)
            =
            let starting, pending = List.splitAt (min (4 - active.Count) pending.Length) pending
            let slots = starting |> List.map (fun spec -> Guid.NewGuid(), spec)

            let active =
                List.fold (fun (active: Map<_, _>) (id, spec) -> active.Add(id, spec)) active slots

            download
                current
                form
                { job with
                    scope = Batch(active, pending)
                }
                slots

        match message, state.step with
        | Msg.SettingsLoaded(id, result), _ when state.loading = Some id ->
            match result with
            | Ok snapshot ->
                let form =
                    match state.providerHint with
                    | ProviderHint.Keep -> providerChoices (Some snapshot) |> List.head
                    | hint -> suggestedProvider (Some snapshot) (ProviderHint.release hint)
                    |> providerForm (Some snapshot)

                setData { data with settings = Some snapshot }

                stay
                    { state with
                        settings = ReadySettings
                        step =
                            (match state.step with
                             | Provider _ -> Provider form
                             | other -> other)
                    }
            | Error reason ->
                stay
                    { state with
                        settings = LoadFailed reason
                        feedback =
                            match state.step with
                            | Provider _ -> None
                            | _ -> Some(Problem reason)
                    }
        | Msg.CopyFrameText text, _ ->
            let id = Guid.NewGuid()
            effects ({ state with copyAttempt = Some id }, [ Effect.Copy(id, text) ])
        | Msg.CopyFinished(id, result), _ -> stay (finishCopy id result state)
        | Msg.OperationNotice reason, _ -> error reason
        | Msg.PackScanFailed(id, reason), _ when state.packScan = Some id ->
            stay
                { state with
                    packScan = None
                    feedback = Some(Problem reason)
                }
        | Msg.RegistrationFailed(id, reason),
          Credential(ChatGpt(provider, (Checking pending | SigningIn(pending, _, _, true)))) when
            id = pending && state.mode = ManageChatGpt
            ->
            { state with
                feedback = Some(Problem reason)
            },
            [],
            CredentialClosed(provider, Providers)
        | Msg.RegistrationFailed(id, reason), Credential(ChatGpt(_, Checking pending)) when id = pending ->
            stay
                { state with
                    step = Provider(providerForReturn state)
                    providerDraft = None
                    feedback = Some(Problem reason)
                }
        | Msg.RegistrationFailed(id, reason), Credential(ChatGpt(provider, SigningIn(pending, original, _, _))) when
            id = pending
            ->
            stay
                { state with
                    step = Credential(ChatGpt(provider, Registered original))
                    feedback = Some(Problem reason)
                }
        | Msg.SandboxChecked hint, _ -> stay { state with sandbox = hint }
        | Msg.PacksDiscovered(id, packs, diagnostics), _ when state.packScan = Some id ->
            let data = { data with packs = packs }
            setData data

            let next =
                { state with
                    packScan = None
                    packDiagnostics = diagnostics
                }

            match next.step with
            | Companion({ activity = OfferDownload } as form) when hasRelease data ->
                stay
                    { next with
                        step = Companion { form with activity = Idle }
                    }
            | Companion({ activity = Idle } as form) when not (hasRelease data) ->
                stay
                    { next with
                        step = Companion { form with activity = OfferDownload }
                    }
            | _ -> stay next
        | Msg.SelectProvider choice, Provider form when
            choice <> form.choice
            && List.contains choice (providerChoices (baseline data state))
            ->
            let form = providerForm (baseline data state) choice

            stay
                { state with
                    step = Provider form
                    providerHint = ProviderHint.Keep
                    feedback = None
                }
        | Msg.ToggleRegion,
          Provider({
                       choice = ProviderChoice.Preset preset
                   } as form) ->
            match preset.baseUrl, ProviderPresets.internationalEndpoint preset with
            | Some domestic, Some international ->
                let matches = ProviderKind.matchesOfficialEndpoint form.endpoint.Text

                let target = if matches international then domestic else international

                let form = { form with endpoint = editor target }

                stay
                    { state with
                        step = Provider form
                        feedback = None
                    }
            | _ -> stay state
        | Msg.ToggleAdvanced, Provider form ->
            let form =
                { form with
                    advanced = not form.advanced
                }

            stay { state with step = Provider form }
        | Msg.Edit(field, value), Provider form ->
            let next =
                match field with
                | Field.Name -> { form with name = value }
                | Field.Endpoint -> { form with endpoint = value }
                | _ -> form

            stay
                { state with
                    step = Provider next
                    feedback = None
                }
        | Msg.Advance, Provider _ when (baseline data state).IsNone && state.loading.IsNone ->
            let id = Guid.NewGuid()

            effects (
                { state with
                    settings = Loading id
                    feedback = None
                },
                [ Effect.Load id ]
            )
        | Msg.Advance, Provider form when (baseline data state).IsSome ->
            match
                (baseline data state)
                |> Option.map (fun baseline -> credentialFrom baseline (ProviderHint.release state.providerHint) form)
            with
            | None -> stay state
            | Some(Error reason) -> error reason
            | Some(Ok credential) ->
                let leaving = { state with providerDraft = Some form }

                let next, work =
                    match credential with
                    | ChatGpt(provider, _) -> checkRegistration provider leaving
                    | ApiKey(provider, key) ->
                        { leaving with
                            step = Credential(ApiKey(provider, key))
                            feedback = None
                        },
                        []

                let companion = desiredCompanion data state

                match data.preferences.avatar, companion.Mode with
                | None, CompanionMode.Character currentId ->
                    match characterForChoice (baseline data state) data.packs form.choice with
                    | Some matched when matched.Id <> currentId ->
                        let id = Guid.NewGuid()

                        let updated =
                            { companion with
                                Mode = CompanionMode.Character matched.Id
                            }

                        effects (
                            { next with
                                companionSync = Some(id, updated)
                            },
                            Effect.SaveCompanion(id, companion, updated) :: work
                        )
                    | _ -> effects (next, work)
                | _ -> effects (next, work)
        | Msg.SelectCredential choice, Credential(ApiKey(provider, current)) ->
            let next =
                match choice with
                | CredentialChoice.Paste -> Paste(editor "")
                | CredentialChoice.ExistingFile ->
                    (baseline data state)
                    |> Option.bind (fun baseline -> savedCredential baseline provider)
                    |> Option.defaultValue current

            stay
                { state with
                    step = Credential(ApiKey(provider, next))
                    feedback = None
                }
        | Msg.Edit(Field.Key, value), Credential(ApiKey(provider, Paste _)) ->
            stay
                { state with
                    step = Credential(ApiKey(provider, Paste value))
                    feedback = None
                }
        | Msg.Advance, Credential(ApiKey(_, Paste value)) when String.IsNullOrWhiteSpace value.Text ->
            error "Paste an API key."
        | Msg.Advance, Credential(ApiKey(provider, apiKey)) ->
            modelEntry data state (ApiKey(provider, apiKey)) |> effects
        | Msg.RegistrationChecked(id, registration), Credential(ChatGpt(provider, Checking pending)) when id = pending ->
            stay
                { state with
                    step = Credential(ChatGpt(provider, Registered registration))
                }
        | Msg.ChooseChatGptModel, Credential(ChatGpt(provider, Registered registration)) when
            state.mode = ManageChatGpt && ready registration
            ->
            state, [], CredentialClosed(provider, ChooseModel)
        | (Msg.Back | Msg.Escape | Msg.Cancel), Credential(ChatGpt(provider, (Registered _ | Checking _))) when
            state.mode = ManageChatGpt
            ->
            state, [], CredentialClosed(provider, Providers)
        | Msg.Advance, Credential(ChatGpt(provider, Registered registration)) when
            state.mode = ManageChatGpt && ready registration
            ->
            state, [], CredentialClosed(provider, Providers)
        | Msg.Advance, Credential(ChatGpt(provider, Registered registration)) when ready registration ->
            modelEntry data state (ChatGpt(provider, registration)) |> effects
        | (Msg.Advance | Msg.Login), Credential(ChatGpt(provider, Registered registration)) ->
            let id = Guid.NewGuid()

            effects (
                { state with
                    step = Credential(ChatGpt(provider, SigningIn(id, registration, None, false)))
                    feedback = None
                },
                [
                    let configuredPaths =
                        [
                            for KeyValue(_, dto) in providers (baseline data state) do
                                if dto.kind = ProviderKind.ChatGpt then
                                    yield dto.auth_file
                        ]

                    Effect.Login(id, provider.path, registration.state = ConsentRequired, configuredPaths)
                ]
            )
        | Msg.LoginPromptReady(id, prompt), Credential(ChatGpt(provider, SigningIn(active, status, _, cancelling))) when
            id = active
            ->
            stay
                { state with
                    step = Credential(ChatGpt(provider, SigningIn(id, status, Some prompt, cancelling)))
                }
        | (Msg.Escape | Msg.Cancel | Msg.CancelLogin),
          Credential(ChatGpt(provider, SigningIn(id, status, prompt, false))) ->
            effects (
                { state with
                    step = Credential(ChatGpt(provider, SigningIn(id, status, prompt, true)))
                },
                [ Effect.CancelLogin id ]
            )
        | (Msg.Escape | Msg.Cancel | Msg.CancelLogin), Credential(ChatGpt(_, SigningIn _)) -> stay state
        | Msg.LoginFinished(id, registration, outcome),
          Credential(ChatGpt(provider, SigningIn(pending, _, _, cancelling))) when id = pending ->
            let registered current feedback =
                stay
                    { current with
                        step = Credential(ChatGpt(provider, Registered registration))
                        feedback = feedback
                    }

            match outcome with
            | _ when state.mode = ManageChatGpt && cancelling ->
                { state with
                    restart = state.restart || outcome = LoginOutcome.SignedIn true
                    feedback =
                        match outcome with
                        | LoginOutcome.Failed reason -> Some(Problem reason)
                        | _ -> None
                },
                [],
                CredentialClosed(provider, Providers)
            | LoginOutcome.Cancelled when state.mode = ManageChatGpt -> state, [], CredentialClosed(provider, Providers)
            | LoginOutcome.Cancelled -> registered state (Some(Notice "Sign-in cancelled."))
            | LoginOutcome.Failed reason -> registered state (Some(Problem reason))
            | LoginOutcome.SignedIn restart ->
                let next =
                    { state with
                        restart = state.restart || restart
                    }

                if ready registration && state.mode = ManageChatGpt then
                    registered next None
                elif ready registration then
                    modelEntry data next (ChatGpt(provider, registration)) |> effects
                else
                    registered
                        next
                        (if registration.state = ConsentRequired then
                             None
                         else
                             Some(Problem registration.description))
        | (Msg.Back | Msg.Escape), Credential(ApiKey _ | ChatGpt(_, (Checking _ | Registered _))) ->
            stay
                { state with
                    step = Provider(providerForReturn state)
                    providerDraft = None
                    retryModel = None
                    feedback = None
                }
        | Msg.Escape, Model form when
            form.save = Editing
            && form.query.Text <> ""
            && hasCatalogModels data state form.credential
            ->
            let cleared = { form with query = editor "" }
            let candidates = modelCandidates data state cleared

            stay
                { state with
                    step =
                        Model
                            { cleared with
                                selected = selectionForQuery candidates "" form.selected
                            }
                    feedback = None
                }
        | (Msg.Back | Msg.Escape), Model form when form.save = Editing ->
            let credential =
                match form.credential with
                | ApiKey(provider, apiKey) -> ApiKey(provider, apiKey)
                | ChatGpt(provider, registration) -> ChatGpt(provider, Registered registration)

            effects (
                { state with
                    step = Credential credential
                    feedback = None
                },
                cancelModelDiscovery form
            )
        | Msg.CycleReasoning delta, Model form when form.save = Editing ->
            match reasoning data state form with
            | ReasoningSupport.Supported(levels, preferred) ->
                let index =
                    levels |> List.findIndex ((=) (defaultArg form.reasoningEffort preferred))

                let value = levels[(index + delta % levels.Length + levels.Length) % levels.Length]

                stay
                    { state with
                        step =
                            Model
                                { form with
                                    reasoningEffort = Some value
                                    reasoningEdited = true
                                }
                    }
            | _ -> stay state
        | Msg.Edit(Field.ModelId, value), Model form when form.save = Editing ->
            let textChanged = form.query.Text <> value.Text
            let updated = { form with query = value }

            let selected =
                if textChanged then
                    let candidates = modelCandidates data state updated
                    selectionForQuery candidates (text value) form.selected
                else
                    form.selected

            stay
                { state with
                    step =
                        Model
                            { updated with
                                selected = selected
                                modelEdited = form.modelEdited || textChanged
                            }
                    feedback = None
                }
        | Msg.MoveModel delta, Model form when form.save = Editing ->
            let candidates = modelCandidates data state form

            if candidates.IsEmpty then
                stay state
            else
                let current = selectedModelIndex candidates form
                let target = max 0 (min (candidates.Length - 1) (current + delta))

                match List.tryItem target candidates with
                | Some candidate when target <> current || form.selected <> Some candidate.choice ->
                    selectCandidate form candidate
                | _ -> stay state
        | Msg.SelectModel index, Model form when form.save = Editing ->
            match modelCandidates data state form |> List.tryItem index with
            | Some candidate -> selectCandidate form candidate
            | None -> stay state
        | Msg.RefreshModels, Model form when form.save = Editing ->
            discover { state with feedback = None } form |> effects
        | Msg.ModelsLoaded(id, result), Model form when form.discovery = Discovering id ->
            let discovery =
                match result with
                | Ok _ -> Discovered
                | Error reason -> DiscoveryFailed reason

            let updatedData =
                { data with
                    models = result |> Result.toOption |> Option.orElse data.models
                }

            setData updatedData

            let nextForm =
                match result, form.save with
                | Ok(first :: _ as models), Editing when
                    not form.modelEdited && form.selected <> Some ModelChoice.Custom
                    ->
                    let starter = resolvedModel data state form

                    let preferred =
                        if starter <> "" && models |> List.exists (fun item -> item.slug = starter) then
                            starter
                        else
                            first.slug

                    { form with
                        discovery = discovery
                        query = editor ""
                        selected = Some(ModelChoice.Catalog preferred)
                    }
                | Ok _, Editing ->
                    let candidates = modelCandidates updatedData state form

                    let selected =
                        match form.selected, List.tryLast candidates with
                        | Some ModelChoice.Custom, Some(ModelCandidate.Custom _) -> form.selected
                        | _ -> selectionForQuery candidates (text form.query) form.selected

                    { form with
                        discovery = discovery
                        selected = selected
                    }
                | _ -> { form with discovery = discovery }

            stay { state with step = Model nextForm }
        | Msg.Advance, Model form when form.save = Editing -> startSave data None state form |> effects
        | Msg.KeyWritten(id, result),
          Model({
                    save = WritingKey(pending, model)
                    credential = ApiKey(provider, Paste _)
                } as form) when id = pending ->
            match result with
            | Ok path ->
                startSave
                    data
                    (Some path)
                    state
                    { form with
                        credential = ApiKey(provider, File(path, true))
                    }
                |> effects
            | Error reason ->
                stay
                    { state with
                        step = Model(restoreModel data state model form)
                        feedback = Some(Problem reason)
                    }
        | Msg.Saved(id, result, cleanupNote),
          Model({
                    save = SavingConfig(pending, model, pendingKey)
                } as form) when id = pending ->
            match result with
            | Error(SaveFailure.Uncertain reason) ->
                let refresh = Guid.NewGuid()
                let fallback = providerForm None (List.head (providerChoices None))

                effects (
                    { state with
                        settings = Loading refresh
                        providerDraft = None
                        step = Provider fallback
                        feedback = Some(Problem("Save outcome unknown. Review settings before retrying. " + reason))
                    },
                    Effect.Load refresh :: cancelModelDiscovery form
                )
            | Error failure ->
                let latest, reason =
                    match failure with
                    | SaveFailure.Conflict(Ok latest) -> Some latest, "Configuration changed."
                    | SaveFailure.Conflict(Error reason) ->
                        (baseline data state), "Configuration changed. Couldn't refresh settings. " + reason
                    | SaveFailure.Refused reason
                    | SaveFailure.Uncertain reason -> (baseline data state), reason

                let withCleanup message =
                    match cleanupNote with
                    | Some note -> message + " " + note
                    | None -> message

                let updatedData = { data with settings = latest }
                setData updatedData

                let choice = (providerForReturn state).choice

                let changed =
                    match choice with
                    | ProviderChoice.Existing name ->
                        (providers (baseline data state)).TryFind name
                        <> (providers latest).TryFind name
                    | ProviderChoice.Preset _ -> false

                if changed then
                    let choices = providerChoices latest

                    let selected =
                        if List.contains choice choices then
                            choice
                        else
                            List.head choices

                    let provider = providerForm latest selected

                    effects (
                        { state with
                            settings = ReadySettings
                            providerDraft = None
                            step = Provider provider
                            feedback =
                                Some(
                                    Problem(
                                        withCleanup
                                            "The provider changed externally or was removed. Review the provider and credential again."
                                    )
                                )
                        },
                        cancelModelDiscovery form
                    )
                else
                    match form.credential, pendingKey with
                    | ApiKey(provider, _), Some path when discardPendingKey path failure ->
                        stay
                            { state with
                                settings = ReadySettings
                                retryModel = Some model
                                step = Credential(ApiKey(provider, Paste(editor "")))
                                feedback = Some(Problem(withCleanup (reason + " Paste the API key again.")))
                            }
                    | _ ->
                        stay
                            { state with
                                settings = ReadySettings
                                step = Model(restoreModel updatedData state model form)
                                feedback = Some(Problem(withCleanup (reason + " Review your edits and retry.")))
                            }
            | Ok settings ->
                let provider = providerName form.credential

                setData { data with settings = Some settings }

                { state with
                    settings = ReadySettings
                    feedback = None
                },
                cancelModelDiscovery form,
                ModelSaved(settings, provider, model, form.reasoningEffort, state.restart)
        | (Msg.Back | Msg.Escape), Provider form when data.preferences.avatar.IsNone ->
            stay
                { state with
                    providerDraft = Some form
                    step = roster (if hasRelease data then Idle else OfferDownload) (desiredCompanion data state)
                    feedback = None
                }
        | Msg.SkipCharacter, Companion({ activity = Idle | OfferDownload } as form) ->
            saveSelection
                { form with
                    options =
                        { form.options with
                            Mode = CompanionMode.Off
                        }
                }
                ProviderHint.Keep
        | Msg.ScrollTiles delta, Companion({ activity = Idle } as form) ->
            let index = (form.focus + sign delta + tiles.Length) % tiles.Length

            stay
                { state with
                    step = Companion { form with focus = index }
                }
        | Msg.FocusTile index, Companion({ activity = Idle | Downloading _ } as form) when
            index >= 0 && index < tiles.Length && index <> form.focus
            ->
            stay
                { state with
                    step = Companion { form with focus = index }
                }
        | Msg.PickTile index, Companion({ activity = Idle } as form) when index >= 0 && index < tiles.Length ->
            let release = tiles[index]

            let mode =
                release
                |> Option.map (fun spec -> CompanionMode.Character spec.Id)
                |> Option.defaultValue CompanionMode.Auto

            let form =
                { form with
                    focus = index
                    options = { form.options with Mode = mode }
                }

            match release with
            | Some spec when (installed data spec).IsNone ->
                stay
                    { state with
                        step =
                            Companion
                                { form with
                                    activity = ConfirmDownload spec
                                }
                        feedback = None
                    }
            | _ ->
                saveSelection
                    form
                    (release
                     |> Option.map ProviderHint.Character
                     |> Option.defaultValue ProviderHint.Custom)
        | Msg.SelectCompanion(CompanionMode.Auto | CompanionMode.Off as mode), Companion({ activity = Idle } as form) ->
            saveSelection
                { form with
                    options = { form.options with Mode = mode }
                }
                ProviderHint.Keep
        | Msg.ChangeDisplay delta, Companion({ activity = Idle } as form) ->
            let displays = CellDisplay.Ordered
            let index = List.findIndex ((=) form.options.Display) displays

            let display =
                displays[(index + (delta % displays.Length) + displays.Length) % displays.Length]

            stay
                { state with
                    step =
                        Companion
                            { form with
                                options = { form.options with Display = display }
                            }
                }
        | Msg.ChangeColor, Companion({ activity = Idle } as form) ->
            stay
                { state with
                    step =
                        Companion
                            { form with
                                options =
                                    { form.options with
                                        Color = form.options.Color.Next
                                    }
                            }
                }
        | Msg.Download, Companion form ->
            match form.activity with
            | ConfirmDownload spec ->
                let id = Guid.NewGuid()

                download
                    { state with feedback = None }
                    { form with
                        failures = form.failures.Remove spec.Id
                    }
                    {
                        scope = Single(id, spec)
                        progress = Map.empty
                        cancelling = false
                    }
                    [ id, spec ]
            | OfferDownload when state.packScan.IsNone ->
                scheduleBatch
                    { state with feedback = None }
                    { form with failures = Map.empty }
                    {
                        scope = Batch(Map.empty, [])
                        progress = Map.empty
                        cancelling = false
                    }
                    Map.empty
                    CompanionReleaseCatalog.all
            | _ -> stay state
        | Msg.DownloadProgress(id, progress), Companion({ activity = Downloading job } as form) when not job.cancelling ->
            match job.tryRelease id with
            | None -> stay state
            | Some spec ->
                let job =
                    { job with
                        progress = job.progress.Add(spec.Id, progress)
                    }

                stay
                    { state with
                        step = Companion { form with activity = Downloading job }
                    }
        | Msg.DownloadFinished(id, result), Companion({ activity = Downloading job } as form) ->
            match job.tryRelease id with
            | None -> stay state
            | Some spec ->
                let data =
                    match result with
                    | Ok pack ->
                        { data with
                            packs = pack :: (data.packs |> List.filter (fun old -> old.Id <> pack.Id))
                        }
                    | Error _ -> data

                setData data

                let next, failures =
                    match result with
                    | Ok _ -> state, form.failures
                    | Error reason when not job.cancelling ->
                        { state with
                            feedback = Some(Problem(tileName spec + " · " + reason))
                        },
                        form.failures.Add(spec.Id, reason)
                    | Error _ -> state, form.failures

                let form =
                    { form with
                        activity = Idle
                        failures = failures
                    }

                let finish activity =
                    stay
                        { next with
                            step = Companion { form with activity = activity }
                        }

                match job.scope, result with
                | Single _, Ok _ when not job.cancelling -> saveSelectionFrom next form (ProviderHint.Character spec)
                | Single _, _ -> finish Idle
                | Batch(active, pending), _ ->
                    let active = active.Remove id

                    if pending.IsEmpty && active.IsEmpty then
                        if not job.cancelling && not failures.IsEmpty && not (hasRelease data) then
                            finish OfferDownload
                        else
                            finish Idle
                    else
                        scheduleBatch
                            next
                            form
                            { job with
                                progress = job.progress.Remove spec.Id
                            }
                            active
                            pending
        | Msg.CompanionSaved(id, result), _ ->
            // FIFO receipts confirm the disk state even when a newer selection owns the preview.
            let next =
                match state.step, state.companionSync with
                | Companion { activity = SavingCompanion pending }, _ when id = pending ->
                    { state with
                        step = Provider(providerForReturn state)
                        providerDraft = None
                    }
                | _, Some(pending, _) when id = pending -> { state with companionSync = None }
                | _ -> state

            match result with
            | Ok preferences ->
                setData { data with preferences = preferences }
                next, [], PreferencesSaved preferences
            | Error reason ->
                stay
                    { next with
                        feedback = Some(Problem("Couldn't save companion preferences. " + reason))
                    }
        | (Msg.Back | Msg.Escape), Companion({ activity = ConfirmDownload _ } as form) ->
            stay
                { state with
                    step = Companion { form with activity = Idle }
                    feedback = None
                }
        | (Msg.Escape | Msg.Cancel), Companion({ activity = Downloading job } as form) when not job.cancelling ->
            effects (
                { state with
                    step =
                        Companion
                            { form with
                                activity =
                                    Downloading
                                        { job with
                                            cancelling = true
                                            scope =
                                                match job.scope with
                                                | Batch(active, _) -> Batch(active, [])
                                                | single -> single
                                        }
                            }
                },
                [ for KeyValue(id, _) in job.active -> Effect.CancelDownload id ]
            )
        | (Msg.Escape | Msg.Cancel),
          Companion {
                        activity = Downloading _ | SavingCompanion _
                    } -> stay state
        | (Msg.Escape | Msg.Cancel), Model { save = WritingKey _ | SavingConfig _ } -> stay state
        | Msg.Cancel, Model form -> state, cancelModelDiscovery form, Cancel
        | (Msg.Escape | Msg.Cancel), _ -> state, [], Cancel
        | _ -> stay state

    let update data message state =
        let mutable updated = data

        let next, work, outcome =
            transition data message state (fun data -> updated <- data)

        let updated =
            match state.step, next.step, outcome with
            | Model _, Model _, _ -> updated
            | _ when updated.models.IsSome -> { updated with models = None }
            | _ -> updated

        let next =
            match next.step with
            | Model form when form.save = Editing ->
                { next with
                    step = Model(selectReasoning updated next form)
                }
            | _ -> next

        if
            next.copyAttempt.IsSome
            && (next.feedback <> state.feedback || pointerScope next <> pointerScope state)
        then
            { next with copyAttempt = None }, updated, work, outcome
        else
            next, updated, work, outcome
