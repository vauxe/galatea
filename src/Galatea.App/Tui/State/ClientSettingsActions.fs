namespace Galatea.Tui

open System
open Galatea.Avatar
open Galatea.Protocol

module internal ClientSettingsActions =
    open ClientConversations
    open ClientRequests
    open ClientState

    let private cycleChoice (choices: 'T list) (currentVal: 'T) (delta: int) =
        if choices.IsEmpty then
            None
        else
            let ring =
                if List.contains currentVal choices then
                    choices
                else
                    currentVal :: choices

            let idx = List.findIndex ((=) currentVal) ring
            let nextIdx = (idx + delta + ring.Length) % ring.Length
            Some ring[nextIdx]

    let private reportValidation operation reason state = validationFailed operation reason state

    let private setBinding workdir model effort (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.Binding state

        let view = conversation state

        if view.session.IsNone then
            let directoryChanged = workdir |> Option.exists ((<>) view.workdir)

            let choose (current: BindingChoice) selection =
                let current =
                    if directoryChanged then
                        current.withDefault None
                    else
                        current

                current.choose selection

            let summary =
                match workdir, model, effort with
                | _, Some m, Some e -> Some(sprintf "Model: %s · effort: %s." m (defaultArg e "default"))
                | _, Some m, None -> Some(sprintf "Session model: %s." m)
                | _, None, Some e -> Some(sprintf "Reasoning effort: %s." (defaultArg e "default"))
                | Some w, None, None -> Some(sprintf "Working directory: %s." w)
                | None, None, None -> None

            let next =
                change
                    state.selected
                    (fun v ->
                        { v with
                            workdir = defaultArg workdir v.workdir
                            providerChoice = choose v.providerChoice None
                            modelChoice = choose v.modelChoice model
                            effortChoice =
                                match effort with
                                | Some None -> BindingChoice.Inherited((draft state v.workdir).effort)
                                | Some(Some value) -> BindingChoice.Explicit value
                                | None -> choose v.effortChoice None })
                    state

            let next =
                match summary with
                | Some msg ->
                    { next with
                        feedback = ClientFeedback.progress msg next.feedback }
                | None -> next

            if directoryChanged || (effort = Some None && next.connected) then
                queryConfiguration next
            else
                next, []
        else if workdir.IsNone && model.IsNone && effort.IsNone then
            state, []
        else
            let change =
                { BindingRequest.empty with
                    workdir = workdir
                    model = model
                    reasoning_effort = effort }

            sendControl (fun session -> ControlRequest.Bind(session, change)) state

    let actSetBinding workdir model effort state =
        if workdir |> Option.exists String.IsNullOrWhiteSpace then
            reportValidation ClientOperation.Binding "Enter a working directory." state
        else
            setBinding workdir model (Option.map Some effort) state

    let private actClearEffort (state: ClientSnapshot) = setBinding None None (Some None) state

    let private applyDefault context version field value state =
        let operation = ClientOperation.Settings SettingsOperation.Update

        if savingDefaults state then
            state, []
        else
            match state.panel |> Option.bind _.settings with
            | Some snapshot when version <> "" ->
                match
                    SettingFields.defaultEdit field value
                    |> Result.bind (fun edit -> SettingFields.patch snapshot [ edit ])
                with
                | Ok [] -> state, []
                | Ok sections -> querySettings context (SettingsRequest.Update(version, sections)) state
                | Error reason -> reportValidation operation reason state
            | _ -> reportValidation operation "Load configuration before editing defaults." state

    let private savePreferences origin updated (state: ClientSnapshot) =
        let id, next = state |> resolveLocal ClientOperation.Preferences |> requestId

        let next =
            match origin with
            | PreferenceSaveOrigin.Config _ -> ClientPanels.update (fun panel -> { panel with notice = None }) next
            | PreferenceSaveOrigin.Stage -> next

        let pending: PreferencesPending =
            { operation = id
              target = next.active.target
              preferences = updated
              origin = origin }

        { next with
            preferencesPending = Some pending },
        [ ClientEffect.SavePreferences(id, updated) ]

    let private saveConfigPreferences updated state =
        savePreferences (PreferenceSaveOrigin.Config(state.panel |> Option.map _.scope)) updated state

    let actEditStagePreferences edit (state: ClientSnapshot) =
        match state.preferencesPending, state.interaction.avatar with
        | None, Some stage when stage.uiHidden ->
            let preferences = state.preferences
            let companion = preferences.companion

            let save updated =
                savePreferences PreferenceSaveOrigin.Stage updated state

            match stage.display, preferences.avatar, edit with
            | StageDisplay.Pmx(current, preferred), Some options, StagePreferenceEdit.CyclePmxDisplay ->
                save
                    { preferences with
                        avatar =
                            Some
                                { options with
                                    Display = AvatarInteraction.nextPmxDisplay current preferred } }
            | StageDisplay.Pmx _, Some options, StagePreferenceEdit.ToggleColor ->
                save
                    { preferences with
                        avatar =
                            Some
                                { options with
                                    Color = options.Color.Next } }
            | StageDisplay.Companion current, None, StagePreferenceEdit.SetCompanionDisplay display when
                companion.Mode <> CompanionMode.Off && display <> current
                ->
                save
                    { preferences with
                        companion = { companion with Display = display } }
            | StageDisplay.Companion _, None, StagePreferenceEdit.ToggleColor when companion.Mode <> CompanionMode.Off ->
                save
                    { preferences with
                        companion =
                            { companion with
                                Color = companion.Color.Next } }
            | _ -> state, []
        | _ -> state, []

    let private applyAvatarField field value (state: ClientSnapshot) =
        if state.preferencesPending.IsSome then
            state, []
        else
            match AvatarSettingFields.apply field value state.preferences with
            | Error reason -> reportValidation ClientOperation.Preferences reason state
            | Ok updated ->
                let retryingFailedAvatar = updated.avatar.IsSome && state.interaction.avatar.IsNone

                if updated = state.preferences && not retryingFailedAvatar then
                    let next = resolveLocal ClientOperation.Preferences state

                    next, []
                else
                    saveConfigPreferences updated state

    let onPreferencesLoaded (result: Result<ClientPreferences, string>) (state: ClientSnapshot) =
        match result with
        | Ok preferences ->
            let avatar =
                if preferences.avatar.IsNone then
                    state.interaction.avatar
                    |> Option.map (AvatarInteraction.commitCompanionOptions preferences.companion)
                else
                    state.interaction.avatar

            { state with
                preferences = preferences
                interaction =
                    { state.interaction with
                        avatar = avatar } },
            [ ClientEffect.ReloadCompanionPacks ]
        | Error problem ->
            reportValidation ClientOperation.Preferences ("Interface preferences were not loaded: " + problem) state

    let onPreferencesSaved operation (result: Result<unit, string>) (state: ClientSnapshot) =
        match state.preferencesPending with
        | Some pending when pending.operation = operation ->
            let next = { state with preferencesPending = None }

            let updateOrigin transform =
                ClientPanels.map (fun panel ->
                    if pending.origin = PreferenceSaveOrigin.Config(Some panel.scope) then
                        transform panel
                    else
                        panel)

            match result with
            | Error reason ->
                let next = updateOrigin (fun panel -> { panel with notice = Some reason }) next

                { next with
                    feedback = localFeedbackFor pending.target ClientOperation.Preferences reason next },
                []
            | Ok() ->
                let saved = pending.preferences

                let notificationEdit = saved.notifications <> state.preferences.notifications
                let companionEdit = saved.companion <> state.preferences.companion
                let avatarEdit = saved.avatar <> state.preferences.avatar

                let configSave = pending.origin <> PreferenceSaveOrigin.Stage

                let avatarRetry =
                    configSave
                    && not notificationEdit
                    && saved.avatar.IsSome
                    && state.interaction.avatar.IsNone

                let display =
                    match saved.avatar with
                    | Some options when not configSave ->
                        next.interaction.avatar
                        |> Option.map (AvatarInteraction.commitPmxOptions options)
                    | None when avatarEdit -> next.interaction.avatar |> Option.filter _.uiHidden
                    | None when companionEdit ->
                        next.interaction.avatar
                        |> Option.map (AvatarInteraction.commitCompanionOptions saved.companion)
                    | _ -> next.interaction.avatar

                let summary =
                    if companionEdit then "Companion settings saved."
                    elif notificationEdit then "Notification preferences saved."
                    elif saved.avatar.IsSome then "Avatar settings saved."
                    else "Avatar disabled."

                let next =
                    { next with
                        preferences = saved
                        interaction =
                            { next.interaction with
                                avatar = display } }
                    |> resolveOperation ClientOperation.Preferences
                    |> (if avatarEdit then
                            resolveOperation ClientOperation.Avatar
                        else
                            id)

                { next with
                    feedback = ClientFeedback.progress summary next.feedback },
                [ if configSave && (avatarEdit || avatarRetry) then
                      ClientEffect.ApplyAvatar saved.avatar
                  if not configSave && avatarEdit then
                      yield! saved.avatar |> Option.map ClientEffect.RefreshAvatarOptions |> Option.toList
                  if configSave && companionEdit then
                      ClientEffect.ReloadCompanionPacks ]
        | _ -> state, []

    let submitBudget (value: string) state =
        let value = if String.IsNullOrWhiteSpace value then "0" else value

        match Int64.TryParse value with
        | true, value when value >= 0L -> sendControl (fun session -> ControlRequest.Budget(session, value)) state
        | _ -> reportValidation ClientOperation.Budget "Enter a nonnegative integer total token budget." state

    let private setProvider name state =
        let view = conversation state
        let settings = state.panel |> Option.bind _.settings

        let selection =
            settings
            |> Option.bind _.saved
            |> Option.filter (fun saved -> saved.provider = name)
            |> Option.map (fun saved -> saved.model, saved.reasoning_effort)
            |> Option.orElseWith (fun () ->
                SettingFields.suggestedModel settings name
                |> Option.map (fun model -> model, None))
            |> Option.orElseWith (fun () -> view.model |> Option.map (fun model -> model, None))

        match view.session, selection with
        | _, None -> reportValidation ClientOperation.Binding "Choose a model before switching providers." state
        | None, Some(model, effort) ->
            change
                state.selected
                (fun view ->
                    { view with
                        providerChoice = BindingChoice.Explicit name
                        modelChoice = BindingChoice.Explicit model
                        effortChoice =
                            effort
                            |> Option.map BindingChoice.Explicit
                            |> Option.defaultValue (BindingChoice.Inherited None) })
                state,
            []
        | Some _, Some(model, effort) ->
            let binding =
                { BindingRequest.empty with
                    provider = Some name
                    model = Some model
                    reasoning_effort = Some effort }

            sendControl (fun session -> ControlRequest.Bind(session, binding)) state

    let private actApplySessionField field (value: string) state =
        match field with
        | SettingField.Provider -> setProvider value state
        | SettingField.Model when not (String.IsNullOrWhiteSpace value) ->
            actSetBinding None (Some(value.Trim())) None state
        | SettingField.Workdir -> actSetBinding (Some value) None None state
        | SettingField.ReasoningEffort when String.IsNullOrWhiteSpace value -> actClearEffort state
        | SettingField.ReasoningEffort -> actSetBinding None None (Some(value.Trim())) state
        | _ -> state, []

    let applyPickedPath target version value state =
        match target with
        | PanelField.Session field -> actApplySessionField field value state
        | PanelField.Default field ->
            let settings = state.panel |> Option.bind _.settings

            if
                settings
                |> Option.exists (fun snapshot ->
                    snapshot.version = version && value = SettingFields.savedField field settings)
            then
                state, []
            else
                applyDefault RequestContext.Default version field value state
        | PanelField.Avatar AvatarSettingField.Model -> applyAvatarField AvatarSettingField.Model value state
        | _ -> state, []

    let setSessionPermission mode state =
        let current = permissionMode None state

        let state =
            if mode = SessionPermissionMode.Plan && current <> SessionPermissionMode.Plan then
                ClientConversations.change
                    state.selected
                    (fun view ->
                        { view with
                            previousPermissionMode =
                                if current = SessionPermissionMode.Bypass then
                                    None
                                else
                                    Some current })
                    state
            else
                state

        match (conversation state).session with
        | None ->
            let next =
                change
                    state.selected
                    (fun view ->
                        { view with
                            setup =
                                { view.setup with
                                    permissionMode = Some mode } })
                    state

            { next with
                feedback = ClientFeedback.permissionMode mode next.feedback },
            []
        | Some _ when
            selectedSession state
            |> Option.exists (fun session -> session.state = SessionRunState.Closed)
            ->
            state, []
        | Some _ ->
            sendControl
                (fun session ->
                    ControlRequest.Bind(
                        session,
                        { BindingRequest.empty with
                            permission_mode = Some mode }
                    ))
                state

    let actStepSetting field delta (state: ClientSnapshot) =
        let settings = state.panel |> Option.bind _.settings

        let choices =
            match field with
            | PanelField.Session SettingField.Model ->
                (conversation state).provider
                |> Option.map (SettingFields.providerModels settings)
                |> Option.defaultWith (fun () -> SettingFields.choices settings field)
            | PanelField.Default SettingField.Model ->
                settings
                |> Option.bind _.saved
                |> Option.map (fun model -> SettingFields.providerModels settings model.provider)
                |> Option.defaultWith (fun () -> SettingFields.choices settings field)
            | _ -> SettingFields.choices settings field

        match field with
        | PanelField.Session name ->
            let view = conversation state

            let current =
                match name with
                | SettingField.Provider -> defaultArg view.provider ""
                | SettingField.Model -> defaultArg view.model ""
                | SettingField.ReasoningEffort -> defaultArg view.effort ""
                | _ -> ""

            match cycleChoice choices current delta with
            | Some value when value <> current && (name <> SettingField.Model || value <> "") ->
                actApplySessionField name value state
            | _ -> state, []
        | PanelField.Default name ->
            let current = SettingFields.savedField name settings

            match cycleChoice choices current delta with
            | Some value when value <> current ->
                let version = settings |> Option.map _.version |> Option.defaultValue ""
                applyDefault RequestContext.Default version name value state
            | _ -> state, []
        | PanelField.SettingsRow SettingsRowId.SessionRawPrompt when (conversation state).session.IsNone ->
            let setup = (conversation state).setup

            let choices, current =
                if setup.profile.IsSome then
                    [ None; Some true; Some false ], setup.rawPrompt
                else
                    [ Some false; Some true ], Some(defaultArg setup.rawPrompt false)

            match cycleChoice choices current delta with
            | Some value ->
                change
                    state.selected
                    (fun view ->
                        { view with
                            setup = { view.setup with rawPrompt = value } })
                    state,
                []
            | None -> state, []
        | PanelField.SettingsRow SettingsRowId.SessionPermissionMode ->
            let current = permissionMode settings state

            match cycleChoice DetailForms.modes current delta with
            | Some mode -> setSessionPermission mode state
            | None -> state, []
        | PanelField.SettingsRow SettingsRowId.GlobalPermissionMode ->
            match settings with
            | Some snapshot when not (savingDefaults state) ->
                let permissions =
                    defaultArg snapshot.config.permissions ConfigForms.emptyPermissions

                let current = defaultArg permissions.mode "auto"

                match cycleChoice (DetailForms.modes |> List.map _.key) current delta with
                | Some mode ->
                    querySettings
                        RequestContext.Default
                        (SettingsRequest.Update(
                            snapshot.version,
                            [ ConfigurationSection.Permissions(Some { permissions with mode = Some mode }) ]
                        ))
                        state
                | None -> state, []
            | _ -> state, []
        | PanelField.Notifications when state.preferencesPending.IsNone ->
            let current = state.preferences.notifications

            match cycleChoice NotificationSetting.choices current delta with
            | Some mode when mode <> current ->
                saveConfigPreferences
                    { state.preferences with
                        notifications = mode }
                    state
            | _ -> state, []
        | PanelField.Companion field when
            state.preferencesPending.IsNone
            && state.preferences.avatar.IsNone
            && (field = CompanionSettingField.Character
                || state.preferences.companion.Mode <> CompanionMode.Off)
            ->
            let current = state.preferences.companion

            let updated =
                match field with
                | CompanionSettingField.Character ->
                    let choices =
                        CompanionMode.Auto
                        :: ((state.companionPacks |> List.sort |> List.map CompanionMode.Character)
                            @ [ CompanionMode.Off ])

                    cycleChoice choices current.Mode delta
                    |> Option.map (fun mode -> { current with Mode = mode })
                | CompanionSettingField.Display ->
                    cycleChoice CellDisplay.Ordered current.Display delta
                    |> Option.map (fun display -> { current with Display = display })
                | CompanionSettingField.Color ->
                    cycleChoice StageColor.Ordered current.Color delta
                    |> Option.map (fun color -> { current with Color = color })
                | CompanionSettingField.Emotes ->
                    Some
                        { current with
                            Emotes = not current.Emotes }

            match updated with
            | Some companion when companion <> current ->
                saveConfigPreferences
                    { state.preferences with
                        companion = companion }
                    state
            | _ -> state, []
        | PanelField.Avatar name ->
            let current = AvatarSettingFields.rawValue name state.preferences.avatar
            let avatarChoices = AvatarSettingFields.choices name

            match cycleChoice avatarChoices current delta with
            | Some value when value <> current -> applyAvatarField name value state
            | _ -> state, []
        | _ -> state, []

    let actModelPicker action (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelState.ModelPicker(destination, settings, selection, customProvider) } as panel) ->
            let activeModel, activeEffort = modelPickerBinding panel state
            let activeProvider = modelPickerProvider panel state
            let effort = selection |> Option.defaultValue (defaultArg activeEffort "")
            let optional value = if value = "" then None else Some value

            let apply destination (provider: string option) (model: string) =
                let model = model.Trim()
                let view = conversation state
                let snapshot = modelPickerSettings panel state

                let saveDefault = destination <> ModelPickerDestination.SessionOnly
                let applyChat = destination <> ModelPickerDestination.DefaultOnly

                if model = "" then
                    reportValidation ClientOperation.Binding "Enter a model ID." state
                elif saveDefault && (snapshot.IsNone || provider.IsNone) then
                    reportValidation ClientOperation.Binding "Load configuration and choose a provider first." state
                elif destination = ModelPickerDestination.DefaultOnly && savingDefaults state then
                    reportValidation ClientOperation.Binding "A default settings save is already pending." state
                else
                    let replacement =
                        snapshot
                        |> Option.bind _.config.model
                        |> Option.filter (fun dto -> Some dto.provider = provider)
                        |> Option.defaultValue
                            { provider = defaultArg provider ""
                              model = model
                              reasoning_effort = None
                              max_tokens = None
                              context_window = None }
                        |> fun dto ->
                            { dto with
                                model = model
                                reasoning_effort = optional effort }

                    let changedEffort =
                        if provider <> activeProvider || selection.IsSome then
                            Some(optional effort)
                        else
                            None

                    let next, effects =
                        if not applyChat then
                            state, []
                        else
                            match view.session with
                            | Some session ->
                                let binding =
                                    { BindingRequest.empty with
                                        provider = if provider <> activeProvider then provider else None
                                        model = Some model
                                        reasoning_effort = changedEffort }

                                let id, next = requestId state

                                let context =
                                    if saveDefault then
                                        RequestContext.ModelPickerBind(snapshot.Value.version, replacement)
                                    else
                                        RequestContext.Default

                                sendRequest context (Request.Control(id, ControlRequest.Bind(session, binding))) next
                            | None ->
                                change
                                    state.selected
                                    (fun view ->
                                        { view with
                                            providerChoice = view.providerChoice.choose provider
                                            modelChoice = BindingChoice.Explicit model
                                            effortChoice =
                                                match changedEffort with
                                                | Some(Some value) -> BindingChoice.Explicit value
                                                | Some None -> BindingChoice.Inherited None
                                                | None -> view.effortChoice })
                                    state,
                                []

                    if applyChat && view.session.IsSome && effects.IsEmpty then
                        next, effects
                    else
                        let next, saves =
                            if saveDefault && (not applyChat || view.session.IsNone) then
                                savePickedDefault state.selected applyChat snapshot.Value.version replacement next
                            else
                                next, []

                        let closed, cleanup = closePanel next
                        closed, effects @ saves @ cleanup

            match action with
            | ModelPickerAction.StepEffort delta ->
                let choices = "" :: SettingFields.reasoningChoices (modelPickerSettings panel state)

                match cycleChoice choices effort delta with
                | Some value ->
                    ClientPanels.update
                        (fun panel ->
                            { panel with
                                state = PanelState.ModelPicker(destination, settings, Some value, customProvider) })
                        state,
                    []
                | None -> state, []
            | ModelPickerAction.EditCustom provider ->
                let value =
                    if provider = activeProvider then
                        defaultArg activeModel ""
                    else
                        ""

                let next =
                    ClientPanels.update
                        (fun panel ->
                            { panel with
                                state = PanelState.ModelPicker(destination, settings, selection, provider) })
                        state

                ClientPanelUpdate.update
                    PanelOwner.Active
                    (PanelAction.SetField(PanelField.CustomModel, Galatea.Terminal.TextEditor value))
                    next,
                []
            | ModelPickerAction.ApplyProvider(provider, model) -> apply destination provider model
            | ModelPickerAction.ApplySessionOnly(provider, model) when destination = ModelPickerDestination.Interactive ->
                apply ModelPickerDestination.SessionOnly provider model
            | ModelPickerAction.ApplySessionOnly _ -> state, []
        | _ -> state, []

    let actToggleTool tool (state: ClientSnapshot) =
        match selectedSession state with
        | Some session when session.state <> SessionRunState.Closed ->
            let current = allowedTools session state

            let tools =
                if List.contains tool current then
                    List.filter ((<>) tool) current
                else
                    current @ [ tool ]

            sendControl
                (fun session ->
                    ControlRequest.Bind(
                        session,
                        { BindingRequest.empty with
                            tools = Some tools }
                    ))
                state
        | _ -> state, []
