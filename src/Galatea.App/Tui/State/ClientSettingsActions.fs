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
                        ({ v with
                            workdir = defaultArg workdir v.workdir }
                         |> ConversationState.providerChoice (choose v.providerChoice None)
                         |> ConversationState.modelChoice (choose v.modelChoice model)
                         |> ConversationState.effortChoice (
                             match effort with
                             | Some None -> BindingChoice.Inherited((draft state v.workdir).effort)
                             | Some(Some value) -> BindingChoice.Explicit value
                             | None -> choose v.effortChoice None
                         )))
                    state

            let next =
                match summary with
                | Some msg ->
                    { next with
                        feedback = ClientFeedback.confirm msg next.feedback }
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
              origin = origin
              queuedBackdropDim = None }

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
            | StageDisplay.Companion _, None, StagePreferenceEdit.SetCompanionCharacter id when
                companion.Mode <> CompanionMode.Off
                && CompanionValidation.validId id
                && companion.Mode <> CompanionMode.Character id
                ->
                save
                    { preferences with
                        companion =
                            { companion with
                                Mode = CompanionMode.Character id } }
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

            let drainBackdropDim (next: ClientSnapshot) =
                match pending.queuedBackdropDim with
                | Some(value, scope) when value <> next.preferences.backdropDim ->
                    savePreferences
                        (PreferenceSaveOrigin.Config scope)
                        { next.preferences with
                            backdropDim = value }
                        next
                | _ -> next, []

            let updateOrigin transform =
                ClientPanels.map (fun panel ->
                    if pending.origin = PreferenceSaveOrigin.Config(Some panel.scope) then
                        transform panel
                    else
                        panel)

            match result with
            | Error reason ->
                let next, queued = drainBackdropDim next
                let next = updateOrigin (fun panel -> { panel with notice = Some reason }) next

                { next with
                    feedback = localFeedbackFor pending.target ClientOperation.Preferences reason next },
                queued
            | Ok() ->
                let saved = pending.preferences

                let notificationEdit = saved.notifications <> state.preferences.notifications
                let companionEdit = saved.companion <> state.preferences.companion
                let avatarEdit = saved.avatar <> state.preferences.avatar
                let dimEdit = saved.backdropDim <> state.preferences.backdropDim

                let configSave = pending.origin <> PreferenceSaveOrigin.Stage

                let avatarRetry =
                    configSave
                    && not notificationEdit
                    && not dimEdit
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
                    if dimEdit then
                        sprintf "Backdrop dim set to %d%%." saved.backdropDim
                    elif companionEdit then
                        "Companion settings saved."
                    elif notificationEdit then
                        "Notification preferences saved."
                    elif saved.avatar.IsSome then
                        "Avatar settings saved."
                    else
                        "Avatar disabled."

                let next =
                    { next with
                        preferences = saved
                        interaction =
                            { next.interaction with
                                avatar = display } }
                    |> resolveOperation ClientOperation.Preferences
                    |> (if avatarEdit || companionEdit then
                            resolveOperation ClientOperation.Avatar
                        else
                            id)

                let next =
                    { next with
                        feedback = ClientFeedback.confirm summary next.feedback }

                let next, closed =
                    match next.panel with
                    | Some panel when
                        panel.name = PanelKind.BackdropDim
                        && pending.origin = PreferenceSaveOrigin.Config(Some panel.scope)
                        ->
                        closePanel next
                    | _ -> next, []

                let next, queued = drainBackdropDim next

                next,
                [ yield! closed
                  yield! queued
                  if configSave && (avatarEdit || avatarRetry) then
                      ClientEffect.ApplyAvatar saved.avatar
                  if not configSave && avatarEdit then
                      yield! saved.avatar |> Option.map ClientEffect.RefreshAvatarOptions |> Option.toList
                  if configSave && saved.companion.Mode <> state.preferences.companion.Mode then
                      ClientEffect.ReloadCompanionPacks ]
        | _ -> state, []

    let submitBudget (value: string) state =
        let value = if String.IsNullOrWhiteSpace value then "0" else value

        match Int64.TryParse value with
        | true, value when value >= 0L -> sendControl (fun session -> ControlRequest.Budget(session, value)) state
        | _ -> reportValidation ClientOperation.Budget "Enter a nonnegative integer total token budget." state

    let applyPickedPath target value state =
        match target with
        | PanelField.Session SettingField.Workdir -> actSetBinding (Some value) None None state
        | PanelField.Avatar AvatarSettingField.Model -> applyAvatarField AvatarSettingField.Model value state
        | _ -> state, []

    let private settingsFor (state: ClientSnapshot) =
        state.panel
        |> Option.bind _.settings
        |> Option.orElseWith (fun () -> state.coveredPanels |> List.tryHead |> Option.bind (fst >> _.settings))
        |> Option.orElse state.conversationDefaults

    let private sessionPermission
        (mode: SessionPermissionMode)
        (saveDefault: SettingsSnapshot option)
        (state: ClientSnapshot)
        =
        let current = permissionMode (settingsFor state) state

        let section =
            saveDefault
            |> Option.map (fun snapshot ->
                let permissions =
                    defaultArg snapshot.config.permissions ConfigForms.emptyPermissions

                snapshot.version,
                ConfigurationSection.Permissions(
                    Some
                        { permissions with
                            mode = Some mode.key }
                ))

        match selectedSession state with
        | Some session when session.state = SessionRunState.Closed -> state, []
        | Some session when
            mode = SessionPermissionMode.Plan
            && current <> SessionPermissionMode.Plan
            && (session.stepping || session.state = SessionRunState.Waiting)
            ->
            reportValidation ClientOperation.Binding "Stop the current turn before entering Plan mode." state
        | _ ->
            let remember (view: ConversationState) =
                if mode = SessionPermissionMode.Plan && current <> SessionPermissionMode.Plan then
                    { view with
                        previousPermissionMode =
                            if current = SessionPermissionMode.Bypass then
                                None
                            else
                                Some current }
                else
                    view

            match (conversation state).session with
            | None ->
                let next =
                    change
                        state.selected
                        (fun view ->
                            remember view
                            |> ConversationState.setup
                                { view.setup with
                                    permissionMode = Some mode })
                        state

                let next =
                    { next with
                        feedback = ClientFeedback.permissionMode mode next.feedback }

                match section with
                | Some(version, section) -> saveChatDefault state.selected true version section next
                | None -> next, []
            | Some session ->
                let binding =
                    { BindingRequest.empty with
                        permission_mode = Some mode }

                let control = ControlRequest.Bind(session, binding)

                let next, effects =
                    match section with
                    | Some(version, section) ->
                        let id, next = requestId (resolveLocal ClientOperation.Binding state)

                        sendRequest
                            (RequestContext.SaveDefaultAfterBind(version, section))
                            (Request.Control(id, control))
                            next
                    | None -> sendControlRequest control state

                if effects.IsEmpty then
                    next, effects
                else
                    change state.selected remember next, effects

    let setSessionPermission mode state = sessionPermission mode None state

    let settingChoices field (state: ClientSnapshot) =
        let companion = state.preferences.companion
        let setup = (conversation state).setup
        let settings = settingsFor state

        let options current wrap values =
            Some(wrap current, List.map wrap values)

        match field with
        | PanelField.Session SettingField.ReasoningEffort ->
            let current = defaultArg (conversation state).effort ""
            let choices = "" :: SettingFields.reasoningChoices settings

            let choices =
                if List.contains current choices then
                    choices
                else
                    choices @ [ current ]

            options current ChoiceValue.Effort choices
        | PanelField.SettingsRow SettingsRowId.SessionRawPrompt when (conversation state).session.IsNone ->
            if setup.profile.IsSome then
                options setup.rawPrompt ChoiceValue.RawPrompt [ None; Some true; Some false ]
            else
                options (Some(defaultArg setup.rawPrompt false)) ChoiceValue.RawPrompt [ Some false; Some true ]
        | PanelField.SettingsRow SettingsRowId.SessionPermissionMode ->
            options (permissionMode settings state) ChoiceValue.Permission DetailForms.modes
        | PanelField.SettingsRow SettingsRowId.AllowUnsandboxed ->
            settings
            |> Option.bind (fun snapshot ->
                let current =
                    snapshot.config.permissions
                    |> Option.bind _.allow_unsandboxed
                    |> Option.defaultValue true

                options current ChoiceValue.AllowUnsandboxed [ false; true ])
        | PanelField.Notifications ->
            options
                state.preferences.notifications
                ChoiceValue.Notifications
                [ NotificationMode.Desktop; NotificationMode.Bell; NotificationMode.Off ]
        | PanelField.Avatar field ->
            state.preferences.avatar
            |> Option.bind (fun avatar ->
                match field with
                | AvatarSettingField.Display -> options avatar.Display ChoiceValue.AvatarDisplay AvatarOptions.displays
                | AvatarSettingField.Color -> options avatar.Color ChoiceValue.Color StageColor.Ordered
                | AvatarSettingField.Model -> None)
        | PanelField.Companion field when state.preferences.avatar.IsNone ->
            match field with
            | CompanionSettingField.Character ->
                let installed =
                    state.companionPacks |> List.sort |> List.map CompanionMode.Character

                let installed =
                    if List.contains companion.Mode installed then
                        installed
                    else
                        match companion.Mode with
                        | CompanionMode.Character _ -> installed @ [ companion.Mode ]
                        | _ -> installed

                options
                    companion.Mode
                    ChoiceValue.CompanionMode
                    (CompanionMode.Auto :: installed @ [ CompanionMode.Off ])
            | _ when companion.Mode = CompanionMode.Off -> None
            | CompanionSettingField.Display ->
                options companion.Display ChoiceValue.CompanionDisplay CellDisplay.Ordered
            | CompanionSettingField.Color -> options companion.Color ChoiceValue.Color StageColor.Ordered
            | CompanionSettingField.Emotes -> options companion.Emotes ChoiceValue.CompanionEmotes [ false; true ]
        | _ -> None

    let private applyChoice field value saveDefault (state: ClientSnapshot) =
        let save updated =
            if state.preferencesPending.IsSome || updated = state.preferences then
                state, []
            else
                saveConfigPreferences updated state

        let saveCompanion update =
            save
                { state.preferences with
                    companion = update state.preferences.companion }

        match field, value with
        | PanelField.Session SettingField.ReasoningEffort, ChoiceValue.Effort value ->
            if value = "" then
                actClearEffort state
            else
                actSetBinding None None (Some value) state
        | PanelField.SettingsRow SettingsRowId.SessionRawPrompt, ChoiceValue.RawPrompt value ->
            change state.selected (fun view -> ConversationState.setup { view.setup with rawPrompt = value } view) state,
            []
        | PanelField.SettingsRow SettingsRowId.SessionPermissionMode, ChoiceValue.Permission mode ->
            match saveDefault, settingsFor state with
            | true, None -> reportValidation ClientOperation.Binding "Load configuration before saving a default." state
            | true, Some snapshot -> sessionPermission mode (Some snapshot) state
            | false, _ -> setSessionPermission mode state
        | PanelField.SettingsRow SettingsRowId.AllowUnsandboxed, ChoiceValue.AllowUnsandboxed enabled ->
            match settingsFor state with
            | Some snapshot ->
                let permissions =
                    defaultArg snapshot.config.permissions ConfigForms.emptyPermissions

                let section =
                    ConfigurationSection.Permissions(
                        Some
                            { permissions with
                                allow_unsandboxed = Some enabled }
                    )

                saveChatDefault state.selected false snapshot.version section state
            | None -> state, []
        | PanelField.Notifications, ChoiceValue.Notifications mode ->
            save
                { state.preferences with
                    notifications = mode }
        | PanelField.Avatar AvatarSettingField.Display, ChoiceValue.AvatarDisplay value ->
            save
                { state.preferences with
                    avatar =
                        state.preferences.avatar
                        |> Option.map (fun avatar -> { avatar with Display = value }) }
        | PanelField.Avatar AvatarSettingField.Color, ChoiceValue.Color value ->
            save
                { state.preferences with
                    avatar =
                        state.preferences.avatar
                        |> Option.map (fun avatar -> { avatar with Color = value }) }
        | PanelField.Companion CompanionSettingField.Character, ChoiceValue.CompanionMode mode ->
            saveCompanion (fun companion -> { companion with Mode = mode })
        | PanelField.Companion CompanionSettingField.Display, ChoiceValue.CompanionDisplay value ->
            saveCompanion (fun companion -> { companion with Display = value })
        | PanelField.Companion CompanionSettingField.Color, ChoiceValue.Color value ->
            saveCompanion (fun companion -> { companion with Color = value })
        | PanelField.Companion CompanionSettingField.Emotes, ChoiceValue.CompanionEmotes value ->
            saveCompanion (fun companion -> { companion with Emotes = value })
        | _ -> state, []

    let private saveBackdropDim value (state: ClientSnapshot) =
        let closeEditor state =
            if state.panel |> Option.exists (fun panel -> panel.name = PanelKind.BackdropDim) then
                closePanel state
            else
                state, []

        match state.preferencesPending with
        | Some pending ->
            let next, effects = closeEditor state

            let queued =
                if value = pending.preferences.backdropDim then
                    None
                else
                    Some(value, next.panel |> Option.map _.scope)

            { next with
                preferencesPending =
                    Some
                        { pending with
                            queuedBackdropDim = queued } },
            effects
        | None when value = state.preferences.backdropDim -> closeEditor state
        | None ->
            saveConfigPreferences
                { state.preferences with
                    backdropDim = value }
                state

    let submitBackdropDim (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelState.BackdropDim } as panel ->
            match Int32.TryParse(ClientEditors.pageText panel.Value PanelField.BackdropDim "") with
            | true, value when ClientPreferences.validBackdropDim value -> saveBackdropDim value state
            | _ ->
                ClientPanels.update
                    (fun panel ->
                        { panel with
                            notice = Some ClientPreferences.backdropDimError })
                    state,
                []
        | _ -> state, []

    let actStepSetting field delta (state: ClientSnapshot) =
        if field = PanelField.BackdropDim then
            let current = backdropDim state
            let updated = Math.Clamp(current + 5 * delta, 0, 100)

            if updated = current then
                state, []
            else
                saveBackdropDim updated state
        else
            match settingChoices field state with
            | Some(current, values) ->
                match cycleChoice values current delta with
                | Some value when value <> current -> applyChoice field value false state
                | _ -> state, []
            | None -> state, []

    let openSettingChoice field (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelState.Settings _ } when field = PanelField.BackdropDim ->
            let text = string<int> (backdropDim state)

            ClientPanels.openPanel PanelState.BackdropDim state
            |> ClientPanels.update (fun panel ->
                { panel with
                    editors = panel.editors.Add(field, Galatea.Terminal.TextEditor text) }),
            []
        | Some { state = PanelState.Settings _ } ->
            match settingChoices field state with
            | Some(current, _) ->
                let saveDefault =
                    match field with
                    | PanelField.SettingsRow SettingsRowId.SessionPermissionMode -> Some false
                    | _ -> None

                let key =
                    { panel = PanelKind.ChoicePicker
                      slot = PanelListSlot.Main }

                ClientPanels.openPanel
                    (PanelState.ChoicePicker
                        { field = field
                          saveDefault = saveDefault })
                    state
                |> ClientPanels.update (PanelInteraction.update (PanelAction.SelectList(key, current.key))),
                []
            | None -> state, []
        | _ -> state, []

    let actChoicePicker action (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelState.ChoicePicker picker } ->
            match action with
            | ChoicePickerAction.ToggleDefault ->
                ClientPanels.update
                    (fun panel ->
                        { panel with
                            state =
                                PanelState.ChoicePicker
                                    { picker with
                                        saveDefault = Option.map not picker.saveDefault } })
                    state,
                []
            | ChoicePickerAction.Confirm value ->
                match settingChoices picker.field state with
                | Some(current, values) when List.contains value values ->
                    let saveDefault = defaultArg picker.saveDefault false

                    let view = conversation state

                    let pinPermission =
                        picker.field = PanelField.SettingsRow SettingsRowId.SessionPermissionMode
                        && view.session.IsNone
                        && view.setup.permissionMode.IsNone

                    if value = current && not saveDefault && not pinPermission then
                        closePanel state
                    else
                        let next, effects = applyChoice picker.field value saveDefault state

                        if
                            effects.IsEmpty
                            && (obj.ReferenceEquals(next, state)
                                || next.feedback.conditions <> state.feedback.conditions)
                        then
                            next, effects
                        else
                            let closed, cleanup = closePanel next
                            closed, effects @ cleanup
                | _ -> state, []
        | _ -> state, []

    let actModelPicker action (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelState.ModelPicker(settings, selection, customProvider, alsoSaveDefault) } as panel) ->
            let activeModel, activeEffort = modelPickerBinding panel state
            let activeProvider = modelPickerProvider panel state
            let effort = selection |> Option.defaultValue (defaultArg activeEffort "")
            let optional value = if value = "" then None else Some value

            let apply (provider: string option) (model: string) =
                let model = model.Trim()
                let view = conversation state
                let snapshot = modelPickerSettings panel state

                if model = "" then
                    reportValidation ClientOperation.Binding "Enter a model ID." state
                elif alsoSaveDefault && (snapshot.IsNone || provider.IsNone) then
                    reportValidation ClientOperation.Binding "Load configuration and choose a provider first." state
                else
                    let replacement =
                        snapshot
                        |> Option.bind _.config.model
                        |> Option.filter (fun dto -> Some dto.provider = provider)
                        |> Option.defaultValue
                            { provider = defaultArg provider ""
                              model = model
                              reasoning_effort = None
                              reasoning_summary = None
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
                        match view.session with
                        | Some session ->
                            let binding =
                                { BindingRequest.empty with
                                    provider = if provider <> activeProvider then provider else None
                                    model = Some model
                                    reasoning_effort = changedEffort }

                            let id, next = requestId state

                            let context =
                                if alsoSaveDefault then
                                    RequestContext.SaveDefaultAfterBind(
                                        snapshot.Value.version,
                                        ConfigurationSection.Model(Some replacement)
                                    )
                                else
                                    RequestContext.Default

                            sendRequest context (Request.Control(id, ControlRequest.Bind(session, binding))) next
                        | None ->
                            change
                                state.selected
                                (fun view ->
                                    (view
                                     |> ConversationState.providerChoice (view.providerChoice.choose provider)
                                     |> ConversationState.modelChoice (BindingChoice.Explicit model)
                                     |> ConversationState.effortChoice (
                                         match changedEffort with
                                         | Some(Some value) -> BindingChoice.Explicit value
                                         | Some None -> BindingChoice.Inherited None
                                         | None -> view.effortChoice
                                     )))
                                state,
                            []

                    if view.session.IsSome && effects.IsEmpty then
                        next, effects
                    else
                        let next, saves =
                            if alsoSaveDefault && view.session.IsNone then
                                saveChatDefault
                                    state.selected
                                    true
                                    snapshot.Value.version
                                    (ConfigurationSection.Model(Some replacement))
                                    next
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
                                state = PanelState.ModelPicker(settings, Some value, customProvider, alsoSaveDefault) })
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
                                state = PanelState.ModelPicker(settings, selection, provider, alsoSaveDefault) })
                        state

                ClientPanelUpdate.update
                    PanelOwner.Active
                    (PanelAction.SetField(PanelField.CustomModel, Galatea.Terminal.TextEditor value))
                    next,
                []
            | ModelPickerAction.ApplyProvider(provider, model) -> apply provider model
            | ModelPickerAction.ToggleDefault ->
                ClientPanels.update
                    (fun panel ->
                        { panel with
                            state = PanelState.ModelPicker(settings, selection, customProvider, not alsoSaveDefault) })
                    state,
                []
        | _ -> state, []

    let private toggle tool current =
        if List.contains tool current then
            List.filter ((<>) tool) current
        else
            current @ [ tool ]

    let private editDraftTools tools (state: ClientSnapshot) =
        let view = conversation state
        let setup = { view.setup with tools = Some tools }

        match SessionSetup.validateDetails setup.instructions setup.profile setup.tools with
        | Ok() -> change state.selected (ConversationState.setup setup) state, []
        | Error reason -> validationFailed (ClientOperation.Settings SettingsOperation.Capabilities) reason state

    let actToggleTool tool (state: ClientSnapshot) =
        let view = conversation state

        if
            not (
                state.connected
                && (state.panel
                    |> Option.exists (fun panel -> panel.name = PanelKind.Tools && panel.owner = state.selected))
                && (view.capabilities
                    |> Option.exists (fun page ->
                        (page.status = CapabilityStatus.Ready || page.status = CapabilityStatus.Loading)
                        && List.exists (fun (entry: CapabilityEntry) -> entry.name = tool) page.entries))
            )
        then
            state, []
        else
            match view.session with
            | Some id ->
                match state.sessions.TryFind id with
                | Some session when session.state <> SessionRunState.Closed ->
                    let tools = toggle tool (allowedTools session state)

                    sendControl
                        (fun session ->
                            ControlRequest.Bind(
                                session,
                                { BindingRequest.empty with
                                    tools = Some tools }
                            ))
                        state
                | _ -> state, []
            | None ->
                match draftToolSelection view with
                | Some tools -> editDraftTools (toggle tool tools) state
                | None -> state, []

    let actStartEmptyDraftTools (state: ClientSnapshot) =
        let view = conversation state

        if
            state.connected
            && (state.panel
                |> Option.exists (fun panel -> panel.name = PanelKind.Tools && panel.owner = state.selected))
            && view.session.IsNone
            && view.setup.tools.IsNone
            && (view.capabilities
                |> Option.exists (fun page -> page.baseline = DraftToolBaseline.TooLarge))
        then
            editDraftTools [] state
        else
            state, []
