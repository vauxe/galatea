namespace Galatea.Tui

open System
open System.Globalization
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Protocol

module internal SettingsActions =
    open ClientConversations
    open ClientRequests
    open ClientState

    let private reportValidation operation reason state = validationFailed operation reason state

    let modelDefault provider model effort (state: ClientSnapshot) =
        match state.conversationDefaults, provider, model with
        | Some snapshot, Some provider, Some model when
            not (String.IsNullOrWhiteSpace model)
            && (providerDefinition state.conversationDefaults provider).IsSome
            ->
            let existing =
                snapshot.config.model
                |> Option.filter (fun value -> value.provider = provider)
                |> Option.defaultValue
                    {
                        provider = provider
                        model = model
                        reasoning_effort = None
                        reasoning_summary = None
                        max_tokens = None
                        context_window = None
                    }

            let updated =
                { existing with
                    model = model
                    reasoning_effort = effort
                }

            Some(snapshot.version, ConfigurationSection.Model(Some updated))
        | _ -> None

    let bindWithDefault session binding defaults state =
        let control = ControlRequest.Bind(session, binding)

        match defaults with
        | Some(version, section) ->
            let id, next = requestId (resolveLocal ClientOperation.Binding state)
            sendRequest (RequestContext.SaveDefaultAfterBind(version, section)) (Request.Control(id, control)) next
        | None -> sendControlRequest control state

    let private setBinding workdir model effort defaults (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.Binding state

        let view = conversation state

        match view.session with
        | None ->
            let directoryChanged =
                workdir |> Option.exists ((<>) (view.Workdir(state.sessions)))

            let choose (current: BindingChoice) selection =
                let current =
                    if directoryChanged then
                        current.withDefault None
                    else
                        current

                current.choose selection

            let summary =
                match workdir, model, Option.flatten effort with
                | _, Some m, Some e -> Some($"Model: {m} · effort: {e}.")
                | _, Some m, None -> Some($"Session model: {m}.")
                | _, None, Some e -> Some($"Reasoning effort: {e}.")
                | Some w, None, None -> Some($"Working directory: {w}.")
                | None, None, None when effort.IsSome -> Some "Reasoning effort cleared."
                | None, None, None -> None

            let next =
                change
                    state.selected
                    (fun v ->
                        (v
                         |> ConversationState.workdir (defaultArg workdir (v.Workdir(state.sessions)))
                         |> ConversationState.providerChoice (choose v.providerChoice None)
                         |> ConversationState.modelChoice (choose v.modelChoice model)
                         |> ConversationState.effortChoice (
                             effort
                             |> Option.map BindingChoice.effort
                             |> Option.defaultWith (fun () -> choose v.effortChoice None)
                         )))
                    state

            let next =
                match summary with
                | Some msg ->
                    { next with
                        feedback = ClientFeedback.confirm msg next.feedback
                    }
                | None -> next

            match defaults with
            | Some(version, section) -> saveChatDefault state.selected true version section next
            | None when directoryChanged -> queryConfiguration next
            | None -> next, []
        | Some _ when workdir.IsNone && model.IsNone && effort.IsNone -> state, []
        | Some session ->
            match Galatea.App.Common.ResultWorkflow.traverseOption AbsolutePath.tryCreate workdir with
            | Error reason -> reportValidation ClientOperation.Binding ("Working directory " + reason) state
            | Ok path ->
                let change =
                    { BindingRequest.empty with
                        workdir = path
                        model = model
                        reasoning_effort = Change.ofOverride effort
                    }

                bindWithDefault session change defaults state

    let actSetBinding workdir model effort state =
        if workdir |> Option.exists String.IsNullOrWhiteSpace then
            reportValidation ClientOperation.Binding "Enter a working directory." state
        else
            setBinding workdir model (Option.map Some effort) None state

    let private effortDefault effort (state: ClientSnapshot) =
        let settings = state.conversationDefaults
        let provider = bindingProvider settings state
        let model, _ = modelBinding settings state
        modelDefault provider model effort state

    let private setEffort effort state =
        setBinding None None (Some effort) (effortDefault effort state) state

    let setManualEffort (text: string) state =
        let effort =
            if String.IsNullOrWhiteSpace text then
                None
            else
                Some(text.Trim())

        setEffort effort state

    let switchModel model (state: ClientSnapshot) =
        let settings = state.conversationDefaults
        let provider = bindingProvider settings state
        let activeModel, current = modelBinding settings state
        let support = reasoningSupport settings provider (Some model) state
        let effort = reconcileEffort support (activeModel = Some model) current
        let defaults = modelDefault provider (Some model) effort state
        setBinding None (Some model) (Some effort) defaults state

    let private savePreferences origin retryAvatar updated (state: ClientSnapshot) =
        let id, next = state |> resolveLocal ClientOperation.Preferences |> requestId

        let next =
            match origin with
            | PreferenceSaveOrigin.Config _ -> PanelRouter.update (fun panel -> { panel with notice = None }) next
            | PreferenceSaveOrigin.Stage -> next

        let pending: PreferencesPending =
            {
                operation = id
                target = next.active.target
                preferences = updated
                origin = origin
                retryAvatar = retryAvatar
                queuedBackdropDim = None
            }

        { next with
            preferencesPending = Some pending
        },
        [ ClientEffect.SavePreferences(id, updated) ]

    let private configOrigin (state: ClientSnapshot) =
        PreferenceSaveOrigin.Config(state.panel |> Option.map _.scope)

    let private saveConfigPreferences updated state =
        savePreferences (configOrigin state) false updated state

    let actEditStagePreferences edit (state: ClientSnapshot) =
        match state.preferencesPending, state.interaction.avatar with
        | None, Some stage when stage.uiHidden ->
            let preferences = state.preferences
            let companion = preferences.companion

            let save updated =
                savePreferences PreferenceSaveOrigin.Stage false updated state

            match state.stageDisplay, preferences.avatar, edit with
            | StageDisplay.Pmx(current, preferred), Some options, StagePreferenceEdit.CyclePmxDisplay ->
                save
                    { preferences with
                        avatar =
                            Some
                                { options with
                                    Display = AvatarInteraction.nextPmxDisplay current preferred
                                }
                    }
            | StageDisplay.Pmx _, Some options, StagePreferenceEdit.ToggleColor ->
                save
                    { preferences with
                        avatar =
                            Some
                                { options with
                                    Color = options.Color.Next
                                }
                    }
            | StageDisplay.Companion current, None, StagePreferenceEdit.SetCompanionDisplay display when
                companion.Mode <> CompanionMode.Off && display <> current
                ->
                save
                    { preferences with
                        companion = { companion with Display = display }
                    }
            | StageDisplay.Companion _, None, StagePreferenceEdit.SetCompanionCharacter id when
                companion.Mode <> CompanionMode.Off
                && CompanionValidation.validId id
                && companion.Mode <> CompanionMode.Character id
                ->
                save
                    { preferences with
                        companion =
                            { companion with
                                Mode = CompanionMode.Character id
                            }
                    }
            | StageDisplay.Companion _, None, StagePreferenceEdit.ToggleColor when companion.Mode <> CompanionMode.Off ->
                save
                    { preferences with
                        companion =
                            { companion with
                                Color = companion.Color.Next
                            }
                    }
            | _ -> state, []
        | _ -> state, []

    let private applyAvatarField field value (state: ClientSnapshot) =
        if state.preferencesPending.IsSome then
            ClientState.savingPreferences state
        else
            match AvatarSettingFields.apply field value state.preferences with
            | Error reason -> reportValidation ClientOperation.Preferences reason state
            | Ok updated ->
                if updated = state.preferences then
                    let retry =
                        field = AvatarSettingField.Model
                        && updated.avatar.IsSome
                        && (state.feedback.conditions
                            |> Map.exists (fun owner _ ->
                                match owner with
                                | FeedbackOwner.Local(_, ClientOperation.Avatar) -> true
                                | _ -> false))

                    if retry then
                        resolveLocal ClientOperation.Preferences state, [ ClientEffect.ApplyAvatar updated.avatar ]
                    else
                        resolveLocal ClientOperation.Preferences state, []
                else
                    savePreferences
                        (configOrigin state)
                        (field = AvatarSettingField.Model && updated.avatar.IsSome)
                        updated
                        state

    let onPreferencesLoaded (result: Result<ClientPreferences, string>) (state: ClientSnapshot) =
        match result with
        | Ok preferences ->
            { state with preferences = preferences }, [ ClientEffect.ReloadThemes; ClientEffect.ReloadCompanionPacks ]
        | Error problem ->
            let next, effects =
                reportValidation ClientOperation.Preferences ("Interface preferences were not loaded: " + problem) state

            next, ClientEffect.ReloadThemes :: effects

    let onPreferencesSaved operation (result: Result<ClientPreferences, string>) (state: ClientSnapshot) =
        match state.preferencesPending with
        | Some pending when pending.operation = operation ->
            let next = { state with preferencesPending = None }

            let drainBackdropDim (next: ClientSnapshot) =
                match pending.queuedBackdropDim with
                | Some(value, scope) when value <> next.preferences.backdropDim ->
                    savePreferences
                        (PreferenceSaveOrigin.Config scope)
                        false
                        { next.preferences with
                            backdropDim = value
                        }
                        next
                | _ -> next, []

            let updateOrigin transform =
                PanelRouter.map (fun panel ->
                    if pending.origin = PreferenceSaveOrigin.Config(Some panel.scope) then
                        transform panel
                    else
                        panel)

            match result with
            | Error reason ->
                let next, queued = drainBackdropDim next

                let next =
                    updateOrigin
                        (fun panel ->
                            { panel with
                                notice = Some(PanelNotice.Attention reason)
                            })
                        next

                { next with
                    feedback = localFeedbackFor pending.target ClientOperation.Preferences reason next
                },
                queued
            | Ok saved ->
                let themeEdit = saved.theme <> state.preferences.theme
                let notificationEdit = saved.notifications <> state.preferences.notifications
                let companionEdit = saved.companion <> state.preferences.companion
                let avatarEdit = saved.avatar <> state.preferences.avatar
                let dimEdit = saved.backdropDim <> state.preferences.backdropDim

                let configSave = pending.origin <> PreferenceSaveOrigin.Stage

                let summary =
                    if themeEdit then
                        "Theme set to "
                        + (SettingChoices.describeTheme state.customThemes saved.theme |> fst)
                        + "."
                    elif dimEdit then
                        $"Backdrop dim set to {saved.backdropDim}%%."
                    elif companionEdit then
                        "Companion settings saved."
                    elif notificationEdit then
                        "ServerFrame preferences saved."
                    elif saved.avatar.IsSome then
                        "Avatar settings saved."
                    else
                        "Avatar disabled."

                let interaction =
                    if avatarEdit then
                        let shortcut =
                            match pending.origin, state.stageDisplay with
                            | PreferenceSaveOrigin.Stage, StageDisplay.Pmx(_, preferred) -> preferred
                            | _ -> None

                        { next.interaction with
                            avatar =
                                next.interaction.avatar
                                |> Option.map (fun avatar ->
                                    { avatar with
                                        graphicsShortcut = shortcut
                                    })
                        }
                    else
                        next.interaction

                let next =
                    { next with
                        preferences = saved
                        interaction = interaction
                    }
                    |> resolveOperation ClientOperation.Preferences
                    |> (if avatarEdit || companionEdit then
                            resolveOperation ClientOperation.Avatar
                        else
                            id)

                let next =
                    { next with
                        feedback = ClientFeedback.confirm summary next.feedback
                    }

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
                [
                    yield! closed
                    yield! queued
                    if
                        configSave
                        && (avatarEdit || (pending.retryAvatar && saved.avatar = pending.preferences.avatar))
                    then
                        ClientEffect.ApplyAvatar saved.avatar
                    if configSave && saved.companion.Mode <> state.preferences.companion.Mode then
                        ClientEffect.ReloadCompanionPacks
                ]
        | _ -> state, []

    let submitBudget (value: string) state =
        let value = if String.IsNullOrWhiteSpace value then "0" else value

        match Int64.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture) with
        | true, value when value >= 0L -> sendControl (fun session -> ControlRequest.Budget(session, value)) state
        | _ -> reportValidation ClientOperation.Budget "Enter a nonnegative integer total token budget." state

    let applyPickedPath target value state =
        match target with
        | FormField.Session SettingField.Workdir -> actSetBinding (Some value) None None state
        | FormField.Avatar AvatarSettingField.Model -> applyAvatarField AvatarSettingField.Model value state
        | _ -> state, []


    let sessionPermission (mode: SessionPermissionMode) (defaults: SettingsSnapshot option) (state: ClientSnapshot) =
        let current = permissionMode (state.conversationDefaults) state

        let section =
            defaults
            |> Option.map (fun snapshot ->
                let permissions =
                    defaultArg snapshot.config.permissions ConfigForms.emptyPermissions

                snapshot.version, ConfigurationSection.Permissions(Some { permissions with mode = Some mode }))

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
                                Some current
                    }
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
                                    permissionMode = Some mode
                                })
                        state

                let next =
                    { next with
                        feedback = ClientFeedback.permissionMode mode next.feedback
                    }

                match section with
                | Some(version, section) -> saveChatDefault state.selected true version section next
                | None -> next, []
            | Some session ->
                let binding =
                    { BindingRequest.empty with
                        permission_mode = Some mode
                    }

                let next, effects = bindWithDefault session binding section state

                if effects.IsEmpty then
                    next, effects
                else
                    change state.selected remember next, effects

    let setSessionPermission mode state = sessionPermission mode None state

    let conversationReasoning state =
        let settings = state.conversationDefaults
        let provider = bindingProvider settings state
        let model, effort = modelBinding settings state
        reasoningSupport settings provider model state, effort

    let private themeChoices state =
        let customs =
            state.customThemes.Values
            |> Seq.sortBy (fun theme -> theme.name, theme.id)
            |> Seq.map (fun theme -> ClientTheme.Custom theme.id)
            |> List.ofSeq

        ClientTheme.ordered @ customs |> List.map SettingChoice.Theme

    let settingChoices field (state: ClientSnapshot) =
        let companion = state.preferences.companion
        let setup = (conversation state).setup
        let settings = state.conversationDefaults

        let options current wrap values =
            Some(wrap current, List.map wrap values)

        match field with
        | FormField.Session SettingField.ReasoningEffort ->
            match conversationReasoning state with
            | ReasoningSupport.Supported(levels, preferred), effort ->
                let current = defaultArg effort preferred
                options current SettingChoice.Effort levels
            | _ -> None
        | FormField.SettingsRow SettingsRowId.SessionRawPrompt when (conversation state).session.IsNone ->
            if setup.profile.IsSome then
                options setup.rawPrompt SettingChoice.RawPrompt [ None; Some true; Some false ]
            else
                options (Some(defaultArg setup.rawPrompt false)) SettingChoice.RawPrompt [ Some false; Some true ]
        | FormField.SettingsRow SettingsRowId.SessionPermissionMode ->
            options (permissionMode settings state) SettingChoice.Permission DetailForms.modes
        | FormField.SettingsRow SettingsRowId.AllowUnsandboxed ->
            settings
            |> Option.bind (fun snapshot ->
                let current =
                    snapshot.config.permissions
                    |> Option.bind _.allow_unsandboxed
                    |> Option.defaultValue true

                options current SettingChoice.AllowUnsandboxed [ false; true ])
        | FormField.Theme -> Some(SettingChoice.Theme state.preferences.theme, themeChoices state)
        | FormField.Notifications ->
            options
                state.preferences.notifications
                SettingChoice.Notifications
                [ NotificationMode.Desktop; NotificationMode.Bell; NotificationMode.Off ]
        | FormField.Avatar field ->
            state.preferences.avatar
            |> Option.bind (fun avatar ->
                match field with
                | AvatarSettingField.Display ->
                    options avatar.Display SettingChoice.AvatarDisplay AvatarOptions.displays
                | AvatarSettingField.Color -> options avatar.Color SettingChoice.Color StageColor.Ordered
                | AvatarSettingField.Model -> None)
        | FormField.Companion field when state.preferences.avatar.IsNone ->
            match field with
            | CompanionSettingField.Character ->
                let installed =
                    state.companionPacks
                    |> List.map (fun pack -> CompanionMode.Character pack.Id)
                    |> List.sort

                let installed =
                    if List.contains companion.Mode installed then
                        installed
                    else
                        match companion.Mode with
                        | CompanionMode.Character _ -> installed @ [ companion.Mode ]
                        | _ -> installed

                options
                    companion.Mode
                    SettingChoice.CompanionMode
                    (CompanionMode.Auto :: installed @ [ CompanionMode.Off ])
            | _ when companion.Mode = CompanionMode.Off -> None
            | CompanionSettingField.Display ->
                options companion.Display SettingChoice.CompanionDisplay CellDisplay.Ordered
            | CompanionSettingField.Color -> options companion.Color SettingChoice.Color StageColor.Ordered
            | CompanionSettingField.Emotes -> options companion.Emotes SettingChoice.CompanionEmotes [ false; true ]
        | _ -> None

    let private applyChoice field value (state: ClientSnapshot) =
        let save updated =
            if state.preferencesPending.IsSome then
                ClientState.savingPreferences state
            elif updated = state.preferences then
                state, []
            else
                saveConfigPreferences updated state

        let saveCompanion update =
            save
                { state.preferences with
                    companion = update state.preferences.companion
                }

        match field, value with
        | FormField.Session SettingField.ReasoningEffort, SettingChoice.Effort value -> setEffort (Some value) state
        | FormField.SettingsRow SettingsRowId.SessionRawPrompt, SettingChoice.RawPrompt value ->
            change state.selected (fun view -> ConversationState.setup { view.setup with rawPrompt = value } view) state,
            []
        | FormField.SettingsRow SettingsRowId.SessionPermissionMode, SettingChoice.Permission mode ->
            sessionPermission mode state.conversationDefaults state
        | FormField.SettingsRow SettingsRowId.AllowUnsandboxed, SettingChoice.AllowUnsandboxed enabled ->
            match state.conversationDefaults with
            | Some snapshot ->
                let permissions =
                    defaultArg snapshot.config.permissions ConfigForms.emptyPermissions

                let section =
                    ConfigurationSection.Permissions(
                        Some
                            { permissions with
                                allow_unsandboxed = Some enabled
                            }
                    )

                saveChatDefault state.selected false snapshot.version section state
            | None -> state, []
        | FormField.Theme, SettingChoice.Theme theme -> save { state.preferences with theme = theme }
        | FormField.Notifications, SettingChoice.Notifications mode ->
            save
                { state.preferences with
                    notifications = mode
                }
        | FormField.Avatar AvatarSettingField.Display, SettingChoice.AvatarDisplay value ->
            save
                { state.preferences with
                    avatar =
                        state.preferences.avatar
                        |> Option.map (fun avatar -> { avatar with Display = value })
                }
        | FormField.Avatar AvatarSettingField.Color, SettingChoice.Color value ->
            save
                { state.preferences with
                    avatar =
                        state.preferences.avatar
                        |> Option.map (fun avatar -> { avatar with Color = value })
                }
        | FormField.Companion CompanionSettingField.Character, SettingChoice.CompanionMode mode ->
            saveCompanion (fun companion -> { companion with Mode = mode })
        | FormField.Companion CompanionSettingField.Display, SettingChoice.CompanionDisplay value ->
            saveCompanion (fun companion -> { companion with Display = value })
        | FormField.Companion CompanionSettingField.Color, SettingChoice.Color value ->
            saveCompanion (fun companion -> { companion with Color = value })
        | FormField.Companion CompanionSettingField.Emotes, SettingChoice.CompanionEmotes value ->
            saveCompanion (fun companion -> { companion with Emotes = value })
        | _ -> state, []

    let private saveBackdropDim value (state: ClientSnapshot) =
        let closeEditor (state: ClientSnapshot) =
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
                            queuedBackdropDim = queued
                        }
            },
            effects
        | None when value = state.preferences.backdropDim -> closeEditor state
        | None ->
            saveConfigPreferences
                { state.preferences with
                    backdropDim = value
                }
                state

    let submitBackdropDim (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelPage.BackdropDim _ } as panel) ->
            match
                Int32.TryParse(
                    ClientEditors.pageText panel FormField.BackdropDim "",
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture
                )
            with
            | true, value when ClientPreferences.validBackdropDim value -> saveBackdropDim value state
            | _ ->
                PanelRouter.update
                    (fun panel ->
                        { panel with
                            notice = Some(PanelNotice.Attention ClientPreferences.backdropDimError)
                        })
                    state,
                []
        | _ -> state, []

    let actStepSetting field delta (state: ClientSnapshot) =
        if field = FormField.BackdropDim then
            let current = backdropDim state
            let updated = Math.Clamp(current + 5 * delta, 0, 100)

            if updated = current then
                state, []
            else
                saveBackdropDim updated state
        else
            match settingChoices field state with
            | Some(current, values) ->
                match SettingFields.cycleChoice values current delta with
                | Some value when value <> current -> applyChoice field value state
                | _ -> state, []
            | None -> state, []

    let private choiceOptions state choices =
        choices
        |> List.map (fun value ->
            let label, description = SettingChoices.describe state.customThemes value

            {
                key = value.key
                label = label
                description = description
            })

    let themesDiscovered themes diagnostics (state: ClientSnapshot) =
        let catalog = VsCodeTheme.catalog themes
        let diagnostics = List.distinct diagnostics

        let feedback =
            if diagnostics = state.themeDiagnostics then
                state.feedback
            else
                let owner = FeedbackOwner.Global ClientOperation.ThemeDiscovery

                match diagnostics with
                | [] -> ClientFeedback.resolve owner state.feedback
                | issues ->
                    let message = String.concat "\n" issues
                    ClientFeedback.report owner message None message state.feedback

        let next =
            { state with
                customThemes = catalog
                themeDiagnostics = diagnostics
                feedback = feedback
            }

        if catalog = state.customThemes then
            next, []
        else
            let pickerScopes =
                PanelRouter.pages state
                |> List.choose (fun panel ->
                    match panel.state with
                    | PanelPage.Settings local ->
                        local.pendingPick
                        |> Option.bind (fun (scope, field) -> if field = FormField.Theme then Some scope else None)
                    | _ -> None)

            let options = themeChoices next |> choiceOptions next

            let available key =
                options |> List.exists (fun option -> option.key = key)

            let refresh (panel: ClientPanel) =
                match panel.state with
                | PanelPage.ChoicePicker picker when
                    Some panel.scope = state.themePicker || List.contains panel.scope pickerScopes
                    ->
                    let selected =
                        picker.selected
                        |> Option.filter available
                        |> Option.orElseWith (fun () ->
                            let current =
                                state.preferencesPending
                                |> Option.map _.preferences.theme
                                |> Option.defaultValue state.preferences.theme

                            if available current.key then Some current.key else None)

                    { panel with
                        state =
                            PanelPage.ChoicePicker
                                { picker with
                                    options = options
                                    selected = selected
                                }
                    }
                | _ -> panel

            PanelRouter.map refresh next, []

    let private openChoice field state show =
        match settingChoices field state with
        | None -> state, []
        | Some(current, choices) ->
            let title =
                match field with
                | FormField.Session SettingField.ReasoningEffort -> "Reasoning effort"
                | FormField.SettingsRow SettingsRowId.SessionPermissionMode -> "Permission mode"
                | FormField.SettingsRow SettingsRowId.SessionRawPrompt -> "Raw prompt"
                | FormField.SettingsRow SettingsRowId.AllowUnsandboxed -> "Allow unsandboxed"
                | FormField.Theme -> "Theme"
                | FormField.Notifications -> "Notifications"
                | FormField.Avatar AvatarSettingField.Display -> "Avatar display"
                | FormField.Avatar AvatarSettingField.Color -> "Avatar color"
                | FormField.Companion CompanionSettingField.Character -> "Companion"
                | FormField.Companion CompanionSettingField.Display -> "Companion display"
                | FormField.Companion CompanionSettingField.Color -> "Companion color"
                | FormField.Companion CompanionSettingField.Emotes -> "Companion emotes"
                | _ -> "Choose a value"

            let options = choiceOptions state choices

            let current =
                if field = FormField.Theme then
                    SettingChoice.Theme(displayedTheme state)
                else
                    current

            let selected =
                if List.contains current choices then Some current.key
                elif field = FormField.Theme then None
                else choices |> List.tryHead |> Option.map _.key

            let picker =
                ChoicePicker.init title options selected (field = FormField.Session SettingField.ReasoningEffort)

            show picker,
            (if field = FormField.Theme then
                 [ ClientEffect.ReloadThemes ]
             else
                 [])

    let private dismissCoveredThemePicker (state: ClientSnapshot) =
        state.themePicker
        |> Option.fold (fun current scope -> PanelRouter.dismissCovered scope id current) state

    let openSettingChoice field (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelPage.Settings _ } when field = FormField.BackdropDim ->
            let text = string<int>(backdropDim state)

            PanelRouter.openPanel (PanelPage.BackdropDim(Galatea.Terminal.TextEditor text)) state, []
        | Some { state = PanelPage.Settings _ } ->
            let state =
                if field = FormField.Theme then
                    dismissCoveredThemePicker state
                else
                    state

            openChoice field state (fun picker ->
                let scope = PanelId(state.panelSequence + 1L)

                state
                |> PanelRouter.update (fun panel ->
                    match panel.state with
                    | PanelPage.Settings local ->
                        { panel with
                            state =
                                PanelPage.Settings
                                    { local with
                                        pendingPick = Some(scope, field)
                                    }
                        }
                    | _ -> panel)
                |> PanelRouter.openPanel (PanelPage.ChoicePicker picker))
        | _ -> state, []

    let openThemePicker themeArg (state: ClientSnapshot) =
        match themeArg with
        | None when ClientState.choiceTarget state = Some FormField.Theme -> state, []
        | None ->
            openChoice FormField.Theme state (fun picker ->
                let next =
                    dismissCoveredThemePicker state
                    |> PanelRouter.openPanel (PanelPage.ChoicePicker picker)

                { next with
                    themePicker = next.panel |> Option.map _.scope
                })
        | Some raw ->
            match VsCodeTheme.parseArgument state.customThemes raw with
            | Error reason -> reportValidation ClientOperation.Preferences reason state
            | Ok _ when state.preferencesPending.IsSome -> savingPreferences state
            | Ok theme when theme = state.preferences.theme ->
                let next = resolveLocal ClientOperation.Preferences state

                { next with
                    feedback =
                        ClientFeedback.confirm
                            ("Theme is already "
                             + (SettingChoices.describeTheme state.customThemes theme |> fst)
                             + ".")
                            next.feedback
                },
                []
            | Ok theme -> saveConfigPreferences { state.preferences with theme = theme } state

    let completeChoice outcome (state: ClientSnapshot) =
        let close state =
            let next, effects = closePanel state

            PanelRouter.update
                (fun panel ->
                    match panel.state with
                    | PanelPage.Settings local ->
                        { panel with
                            state = PanelPage.Settings { local with pendingPick = None }
                        }
                    | _ -> panel)
                next,
            effects

        let rejected message =
            PanelRouter.notify (PanelNotice.Attention message) state

        match outcome with
        | ChoiceOutcome.Cancelled -> close state
        | ChoiceOutcome.Confirmed selection ->
            match
                choiceTarget state
                |> Option.bind (fun field ->
                    settingChoices field state
                    |> Option.map (fun (current, values) -> field, current, values))
            with
            | Some(field, current, values) ->
                match values |> List.tryFind (fun value -> value.key = selection.key) with
                | None -> rejected "This value is no longer available."
                | Some value ->
                    let view = conversation state

                    let defaultDiffers =
                        match value, state.conversationDefaults with
                        | SettingChoice.Permission mode, Some snapshot ->
                            snapshot.config.permissions |> Option.bind _.mode |> (<>) (Some mode)
                        | SettingChoice.Effort effort, Some snapshot ->
                            match effortDefault (Some effort) state with
                            | Some(_, ConfigurationSection.Model model) -> snapshot.config.model <> model
                            | _ -> false
                        | _ -> false

                    let pinPermission =
                        field = FormField.SettingsRow SettingsRowId.SessionPermissionMode
                        && view.session.IsNone
                        && view.setup.permissionMode.IsNone

                    let busyTheme = field = FormField.Theme && state.preferencesPending.IsSome

                    if value = current && not defaultDiffers && not pinPermission && not busyTheme then
                        close state
                    else
                        let next, effects = applyChoice field value state

                        let refusal =
                            next.feedback.actionOwner
                            |> Option.bind (fun owner ->
                                match next.feedback.conditions.TryFind owner with
                                | Some current when state.feedback.conditions.TryFind owner <> Some current ->
                                    Some current.text
                                | _ -> None)

                        if
                            effects.IsEmpty
                            && state.preferencesPending.IsSome
                            && (match field with
                                | FormField.Theme
                                | FormField.Notifications
                                | FormField.Companion _
                                | FormField.Avatar _ -> true
                                | _ -> false)
                        then
                            PanelRouter.notify
                                (PanelNotice.Attention "Choice not applied. Retry after the current save.")
                                next
                        elif effects.IsEmpty && obj.ReferenceEquals(next, state) then
                            rejected "This setting cannot be updated right now."
                        else
                            match effects, refusal with
                            | [], Some text -> PanelRouter.notify (PanelNotice.Attention text) next
                            | _ ->
                                let closed, cleanup = close next
                                closed, effects @ cleanup
            | None -> rejected "This setting is no longer available."

    let actChoicePicker action (state: ClientSnapshot) =
        match state.panel with
        | Some {
                   state = PanelPage.ChoicePicker picker
               } ->
            let next, outcome = ChoicePicker.update action picker

            let next =
                PanelRouter.update
                    (fun panel ->
                        { panel with
                            state = PanelPage.ChoicePicker next
                        })
                    state

            match outcome with
            | Some result -> completeChoice result next
            | None -> next, []
        | _ -> state, []
