namespace Galatea.Tui

open Galatea.Protocol

module internal ConfigDetailActions =
    open ClientState

    let private setSetup update (state: ClientSnapshot) =
        ClientConversations.change
            state.selected
            (fun view -> (view |> ConversationState.setup (update view.setup)))
            state

    let private submitSetup update state =
        match (conversation state).session with
        | Some _ -> state, []
        | None ->
            let value: DraftSetup = update (conversation state).setup

            match SessionSetup.validateDetails value.instructions value.profile value.tools with
            | Ok() -> setSetup (fun _ -> value) state |> closePanel
            | Error reason -> PanelRouter.attention reason state

    let private openSettings detail settings (state: ClientSnapshot) =
        let next =
            let openPanel =
                if state.panel |> Option.exists (fun panel -> panel.name = PanelKind.ModelPicker) then
                    PanelRouter.replaceTop
                else
                    PanelRouter.openPanel

            let version =
                match detail with
                | SettingsDetail.Collection _ -> None
                | _ -> settings |> Option.map (fun (snapshot: SettingsSnapshot) -> snapshot.version)

            openPanel (PanelPage.SettingsDetail(ConfigDetailModel.Create(detail, version))) state

        let fields = ConfigForms.seedValues detail settings (conversation state).setup
        PanelRouter.update (DetailForms.seedValues fields) next

    let private openDetail detail (state: ClientSnapshot) =
        match detail with
        | SettingsDetail.SessionEffort ->
            let _, _, effort = conversationBinding state (conversation state)

            openSettings detail None state
            |> PanelRouter.update (DetailForms.seedValues [ ConfigFieldId.SessionEffort, defaultArg effort "" ]),
            []
        | SettingsDetail.TokenBudget ->
            match selectedSession state with
            | Some session when session.root = session.session && session.state <> SessionRunState.Closed ->
                let text =
                    session.budget_limit |> Option.map string<int64> |> Option.defaultValue ""

                openSettings detail state.conversationDefaults state
                |> PanelRouter.update (DetailForms.seedValues [ ConfigFieldId.TokenBudget, text ]),
                []
            | _ -> state, []
        | SettingsDetail.SessionProfile _
        | SettingsDetail.Instructions ->
            if (conversation state).session.IsSome then
                state, []
            else
                let next = openSettings detail None state

                match detail with
                | SettingsDetail.SessionProfile _ -> listProfiles next
                | _ -> next, []
        | _ ->
            match state.conversationDefaults with
            | Some settings ->
                match detail with
                | SettingsDetail.Provider(Some name) when not ((ConfigForms.providers settings.config).ContainsKey name) ->
                    state, []
                | SettingsDetail.Mount(Some index) when
                    (ConfigForms.mounts settings.config |> List.tryItem index).IsNone
                    ->
                    state, []
                | SettingsDetail.Hook(group, Some index) when
                    (ConfigForms.hookList group settings.config |> List.tryItem index).IsNone
                    ->
                    state, []
                | _ -> openSettings detail (Some settings) state, []
            | None -> PanelRouter.attention "Load configuration before editing defaults." state

    let private saveTo destination (snapshot: SettingsSnapshot) sections (state: ClientSnapshot) =
        if not state.connected then
            PanelRouter.attention "Reconnect to save configuration." state
        else
            querySettings
                (state.panel |> Option.map _.scope)
                (RequestContext.DetailSettingsSave destination)
                (SettingsRequest.Update(snapshot.version, sections))
                state

    let private saveSettings selection =
        saveTo (DetailSaveDestination.Collection selection)

    let private save (panel: ClientPanel) (state: ClientSnapshot) =
        let read = DetailForms.read panel

        match panel.state, state.conversationDefaults with
        | PanelPage.SettingsDetail {
                                       detail = SettingsDetail.SessionEffort
                                   },
          _ ->
            let next, effects =
                SettingsActions.setManualEffort (read ConfigFieldId.SessionEffort) state

            if (conversation state).session.IsSome && effects.IsEmpty then
                next, effects
            else
                let closed, cleanup = closePanel next
                closed, effects @ cleanup
        | PanelPage.SettingsDetail { detail = SettingsDetail.TokenBudget }, _ ->
            let next, effects =
                SettingsActions.submitBudget (read ConfigFieldId.TokenBudget) state

            if effects.IsEmpty then
                next, effects
            else
                let closed, cleanup = closePanel next in closed, effects @ cleanup
        | PanelPage.SettingsDetail { detail = SettingsDetail.Instructions }, _ ->
            let text = read ConfigFieldId.Instructions

            submitSetup
                (fun setup ->
                    { setup with
                        instructions = if text = "" then None else Some text
                    })
                state
        | PanelPage.SettingsDetail {
                                       detail = detail
                                       baseVersion = version
                                   },
          Some settings when version = Some settings.version ->
            match ConfigForms.sections detail settings.config read with
            | Ok sections ->
                let selection =
                    match detail with
                    | SettingsDetail.Provider(Some original) ->
                        let name = read ConfigForms.providerNameField
                        if name = original then None else Some("provider:" + name)
                    | _ -> None

                saveSettings selection settings sections state
            | Error reason -> PanelRouter.attention reason state
        | _ -> state, []

    let private editEntry action detail settings state =
        let config = settings.config

        match action, detail with
        | DetailAction.RemoveProvider name, SettingsDetail.Provider(Some original) when name = original ->
            saveSettings None settings (ConfigForms.providerChanges config (Some name) None) state
        | DetailAction.RemoveMount index, SettingsDetail.Mount(Some original) when index = original ->
            let mounts = List.removeAt index (ConfigForms.mounts config)

            let row =
                if mounts.IsEmpty then
                    "add"
                else
                    string<int>(min index (mounts.Length - 1))

            saveSettings (Some row) settings [ ConfigurationSection.Mcp(Some mounts) ] state
        | DetailAction.RemoveHook(group, index), SettingsDetail.Hook(expected, Some original) when
            group = expected && index = original
            ->
            let hooks = List.removeAt index (ConfigForms.hookList group config)

            let row =
                if hooks.IsEmpty then
                    "add"
                else
                    string<int>(min index (hooks.Length - 1))

            saveSettings (Some(group.key + ":" + row)) settings [ ConfigForms.hookSection group config hooks ] state
        | DetailAction.MoveHook(group, index, delta), SettingsDetail.Hook(expected, Some original) when
            group = expected && index = original
            ->
            let items = ConfigForms.hookList group config
            let destination = index + delta

            if destination >= 0 && destination < items.Length then
                let updated = items |> List.removeAt index |> List.insertAt destination items[index]

                saveSettings
                    (Some(group.key + ":" + string<int> destination))
                    settings
                    [ ConfigForms.hookSection group config updated ]
                    state
            else
                state, []
        | _ -> state, []

    let update action (panel: ClientPanel) (state: ClientSnapshot) =
        match action, panel.state, state.conversationDefaults with
        | DetailAction.Open _,
          (PanelPage.Settings _ | PanelPage.ModelPicker _ | PanelPage.SettingsDetail {
                                                                                         detail = SettingsDetail.Collection _
                                                                                     }),
          _ when ClientRequests.savingDefaults state -> PanelRouter.attention ClientRequests.saveInProgress state
        | DetailAction.Open detail, (PanelPage.Settings _ | PanelPage.ModelPicker _), _ -> openDetail detail state
        | DetailAction.Open detail,
          PanelPage.SettingsDetail {
                                       detail = SettingsDetail.Collection collection
                                   },
          _ ->
            if (PanelRouter.activeRequest state panel).IsSome then
                state, []
            else
                match detail, collection with
                | (SettingsDetail.Provider _ | SettingsDetail.AddProvider _), SettingsCollection.Providers
                | SettingsDetail.Mount _, SettingsCollection.Mcp
                | SettingsDetail.Hook _, SettingsCollection.Hooks -> openDetail detail state
                | _ -> state, []
        | DetailAction.SetSessionPermission mode, PanelPage.Settings _, _ ->
            SettingsActions.sessionPermission (Some panel.scope) mode state.conversationDefaults state
        | DetailAction.ToggleRawPrompt, PanelPage.Settings _, _ when (conversation state).session.IsNone ->
            SettingsActions.actStepSetting (FormField.SettingsRow SettingsRowId.SessionRawPrompt) 1 state
        | DetailAction.SetSessionProfile name,
          PanelPage.SettingsDetail {
                                       detail = SettingsDetail.SessionProfile _
                                   },
          _ when (PanelRouter.activeRequest state panel).IsNone ->
            submitSetup
                (fun setup ->
                    { setup with
                        profile = name
                        profilePermissionMode =
                            if setup.profile = name then
                                setup.profilePermissionMode
                            else
                                None
                    })
                state
        | _, _, _ when (PanelRouter.activeRequest state panel).IsSome -> state, []
        | _, PanelPage.SettingsDetail { baseVersion = Some version }, Some settings when version <> settings.version ->
            PanelRouter.attention "Configuration changed. Reopen this form before saving." state
        | DetailAction.ChatGptSignIn,
          PanelPage.SettingsDetail {
                                       detail = (SettingsDetail.Provider _ | SettingsDetail.AddProvider _) as detail
                                       baseVersion = version
                                   },
          Some settings when version = Some settings.version ->
            let read = DetailForms.read panel

            if not state.connected then
                PanelRouter.attention "Reconnect to manage ChatGPT sign-in." state
            elif ConfigForms.providerKind read <> Galatea.App.Common.ProviderKind.ChatGpt then
                state, []
            else
                match ConfigForms.savedChatGpt detail settings read with
                | Some name ->
                    querySettings
                        (Some panel.scope)
                        (RequestContext.VerifyChatGptProvider name)
                        (credentialSettingsRequest state)
                        state
                | None ->
                    match ConfigForms.sections detail settings.config read with
                    | Error reason -> PanelRouter.attention reason state
                    | Ok sections ->
                        saveTo
                            (DetailSaveDestination.ChatGptSignIn(read ConfigForms.providerNameField))
                            settings
                            sections
                            state
        | DetailAction.Save, _, _ -> save panel state
        | DetailAction.ClearModel,
          PanelPage.SettingsDetail {
                                       detail = SettingsDetail.Model classifier
                                       baseVersion = version
                                   },
          Some settings when version = Some settings.version ->
            saveSettings None settings [ ConfigForms.modelSection classifier None ] state
        | _,
          PanelPage.SettingsDetail {
                                       detail = detail
                                       baseVersion = version
                                   },
          Some settings when version = Some settings.version -> editEntry action detail settings state
        | _ -> state, []
