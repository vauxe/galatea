namespace Galatea.Tui

open System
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

    let private savePreferences inlineEditorVersion (updated: ClientPreferences) (state: ClientSnapshot) =
        let id, next = state |> resolveLocal ClientOperation.Preferences |> requestId

        let next = ClientPanels.update (fun panel -> { panel with notice = None }) next

        let pending: PreferencesPending =
            { operation = id
              target = next.selected
              preferences = updated
              panelScope = state.panel |> Option.map _.scope
              inlineEditorVersion = inlineEditorVersion }

        { next with
            preferencesPending = Some pending },
        [ ClientEffect.SavePreferences(id, updated) ]

    let private applyAvatarField inlineEditorVersion field value (state: ClientSnapshot) =
        if state.preferencesPending.IsSome then
            state, []
        else
            match AvatarSettingFields.apply field value state.preferences with
            | Error reason -> reportValidation ClientOperation.Preferences reason state
            | Ok updated ->
                let retryingFailedAvatar = updated.avatar.IsSome && state.interaction.avatar.IsNone

                if updated = state.preferences && not retryingFailedAvatar then
                    let next = resolveLocal ClientOperation.Preferences state

                    match inlineEditorVersion with
                    | Some _ -> ClientPanels.update ClientPanel.clearSettingEdit next, []
                    | None -> next, []
                else
                    savePreferences inlineEditorVersion updated state

    let onPreferencesLoaded result (state: ClientSnapshot) =
        match result with
        | Ok preferences -> { state with preferences = preferences }, []
        | Error problem ->
            reportValidation ClientOperation.Preferences ("Interface preferences were not loaded: " + problem) state

    let onPreferencesSaved operation (result: Result<unit, string>) (state: ClientSnapshot) =
        match state.preferencesPending with
        | Some pending when pending.operation = operation ->
            let next = { state with preferencesPending = None }

            let updateOrigin transform =
                ClientPanels.map (fun panel ->
                    if pending.panelScope = Some panel.scope then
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
                let avatarEdit = saved.avatar <> state.preferences.avatar

                let avatarRetry =
                    not notificationEdit && saved.avatar.IsSome && state.interaction.avatar.IsNone

                let summary =
                    if notificationEdit then "Notification preferences saved."
                    elif saved.avatar.IsSome then "Avatar settings saved."
                    else "Avatar disabled."

                let next =
                    { next with
                        preferences = saved
                        interaction =
                            match saved.avatar with
                            | None -> { next.interaction with avatar = None }
                            | Some _ -> next.interaction }
                    |> resolveOperation ClientOperation.Preferences
                    |> (if avatarEdit then
                            resolveOperation ClientOperation.Avatar
                        else
                            id)
                    |> updateOrigin (fun panel ->
                        match pending.inlineEditorVersion, panel.settingField with
                        | Some version, Some field when panel.editors[field].Version = version ->
                            ClientPanel.clearSettingEdit panel
                        | _ -> panel)

                { next with
                    feedback = ClientFeedback.progress summary next.feedback },
                [ if avatarEdit || avatarRetry then
                      ClientEffect.ApplyAvatar saved.avatar ]
        | _ -> state, []

    let private submitBudget (value: string) state =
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

    let actSubmitInline (state: ClientSnapshot) =
        let clear =
            ClientPanelUpdate.update PanelOwner.Active PanelAction.ClearSelectedField

        match state.panel with
        | Some({ state = PanelState.Settings(settings, Some(field, baseVersion), refused) } as panel) ->
            let editor = panel.editors[field]
            let value = editor.Text

            match field with
            | PanelField.Session SettingField.Workdir when String.IsNullOrWhiteSpace value ->
                actSetBinding (Some value) None None state
            | PanelField.Session setting ->
                let next, effects = actApplySessionField setting value state
                clear next, effects
            | PanelField.TokenBudget ->
                let next, effects = submitBudget value state
                (if effects.IsEmpty then next else clear next), effects
            | PanelField.Avatar avatarField -> applyAvatarField (Some editor.Version) avatarField value state
            | PanelField.Default _ when savingDefaults state -> state, []
            | PanelField.Default setting ->
                let currentVersion = settings |> Option.map _.version |> Option.defaultValue ""
                let version = if refused then currentVersion else baseVersion

                if
                    version <> ""
                    && version = currentVersion
                    && value = SettingFields.savedField setting settings
                then
                    clear state, []
                else
                    let next, effects =
                        applyDefault
                            (RequestContext.InlineDefaultSave(panel.scope, field, editor.Version))
                            version
                            setting
                            value
                            state

                    if refused && not effects.IsEmpty then
                        ClientPanels.update
                            (fun panel ->
                                { panel with
                                    state = PanelState.Settings(settings, Some(field, version), false) })
                            next,
                        effects
                    else
                        next, effects
            | _ -> state, []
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
        | PanelField.Avatar AvatarSettingField.Model -> applyAvatarField None AvatarSettingField.Model value state
        | _ -> state, []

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
        | PanelField.Notifications when state.preferencesPending.IsNone ->
            let current = state.preferences.notifications

            match cycleChoice NotificationSetting.choices current delta with
            | Some mode when mode <> current ->
                savePreferences
                    None
                    { state.preferences with
                        notifications = mode }
                    state
            | _ -> state, []
        | PanelField.Avatar name ->
            let current = AvatarSettingFields.rawValue name state.preferences.avatar
            let avatarChoices = AvatarSettingFields.choices name

            match cycleChoice avatarChoices current delta with
            | Some value when value <> current -> applyAvatarField None name value state
            | _ -> state, []
        | _ -> state, []

    let actModelPicker action (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelState.ModelPicker(settings, selection, customProvider) } as panel) ->
            let activeModel, activeEffort = modelPickerBinding panel state
            let activeProvider = modelPickerProvider panel state
            let effort = selection |> Option.defaultValue (defaultArg activeEffort "")
            let optional value = if value = "" then None else Some value

            let apply provider (model: string) =
                let model = model.Trim()
                let view = conversation state

                if model = "" then
                    reportValidation ClientOperation.Binding "Enter a model ID." state
                else
                    let changedEffort =
                        if provider <> activeProvider || selection.IsSome then
                            Some(optional effort)
                        else
                            None

                    let next, effects =
                        match view.session with
                        | Some _ ->
                            let binding =
                                { BindingRequest.empty with
                                    provider = if provider <> activeProvider then provider else None
                                    model = Some model
                                    reasoning_effort = changedEffort }

                            sendControl (fun session -> ControlRequest.Bind(session, binding)) state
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

                    if view.session.IsSome && effects.IsEmpty then
                        next, effects
                    else
                        let next, saveEffects =
                            match modelPickerSettings panel state, provider with
                            | Some snapshot, Some provider when
                                next.connected && snapshot.version <> "" && not (savingDefaults next)
                                ->
                                let initial = snapshot.config.model

                                let saved =
                                    initial
                                    |> Option.filter (fun model -> model.provider = provider)
                                    |> Option.defaultValue
                                        { provider = provider
                                          model = model
                                          reasoning_effort = None
                                          max_tokens = None
                                          context_window = None }

                                let replacement =
                                    Some
                                        { saved with
                                            model = model
                                            reasoning_effort = optional effort }

                                if initial = replacement then
                                    next, []
                                else
                                    querySettings
                                        RequestContext.Default
                                        (SettingsRequest.Update(
                                            snapshot.version,
                                            [ ConfigurationSection.Model replacement ]
                                        ))
                                        next
                            | _ -> next, []

                        let closed, closeEffects = closePanel next
                        closed, effects @ saveEffects @ closeEffects

            match action with
            | ModelPickerAction.StepEffort delta ->
                let choices = "" :: SettingFields.reasoningChoices (modelPickerSettings panel state)

                match cycleChoice choices effort delta with
                | Some value ->
                    ClientPanels.update
                        (fun panel ->
                            { panel with
                                state = PanelState.ModelPicker(settings, Some value, customProvider) })
                        state,
                    []
                | None -> state, []
            | ModelPickerAction.EditCustom provider ->
                let value =
                    if provider = activeProvider then
                        defaultArg activeModel ""
                    else
                        ""

                let editor = Galatea.Terminal.TextEditor value

                let next =
                    ClientPanels.update
                        (fun panel ->
                            { panel with
                                state = PanelState.ModelPicker(settings, selection, provider) })
                        state

                ClientPanelUpdate.update PanelOwner.Active (PanelAction.SetField(PanelField.CustomModel, editor)) next,
                []
            | ModelPickerAction.ApplyProvider(provider, model) -> apply provider model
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
