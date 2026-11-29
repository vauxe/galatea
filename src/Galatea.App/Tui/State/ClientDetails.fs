namespace Galatea.Tui

open Galatea.Protocol

module internal ClientDetails =
    open ClientState

    let private notice text state =
        ClientPanels.update (fun panel -> { panel with notice = Some text }) state, []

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
            | Error reason -> notice reason state

    let private send make state =
        if state.connected then
            let id, next = ClientRequests.requestId state
            sendRequest RequestContext.Default (make id) next
        else
            notice "Reconnect to send." state

    let private profile request =
        send (fun id -> Request.Profile(id, request))

    let private openSettings detail settings state =
        let next =
            ClientPanels.openPanel (PanelState.SettingsDetail(detail, settings)) state

        let fields = ConfigForms.seedValues detail settings (conversation state).setup
        ClientPanels.update (DetailForms.seedValues fields) next

    let private openDetail detail (panel: ClientPanel) (state: ClientSnapshot) =
        match detail with
        | SettingsDetail.TokenBudget ->
            match selectedSession state with
            | Some session when session.root = session.session && session.state <> SessionRunState.Closed ->
                let text =
                    session.budget_limit |> Option.map string<int64> |> Option.defaultValue ""

                openSettings detail panel.settings state
                |> ClientPanels.update (DetailForms.seedValues [ DetailFieldId.TokenBudget, text ]),
                []
            | _ -> state, []
        | SettingsDetail.SessionProfile _
        | SettingsDetail.Instructions
        | SettingsDetail.SessionTools ->
            if (conversation state).session.IsSome then
                state, []
            else
                let next = openSettings detail None state

                match detail with
                | SettingsDetail.SessionProfile _ -> listProfiles next
                | _ -> next, []
        | _ ->
            match panel.settings with
            | Some settings ->
                match detail with
                | SettingsDetail.Mount(Some index) when
                    (ConfigForms.mounts settings.config |> List.tryItem index).IsNone
                    ->
                    state, []
                | SettingsDetail.Hook(group, Some index) when
                    (ConfigForms.hookList group settings.config |> List.tryItem index).IsNone
                    ->
                    state, []
                | _ -> openSettings detail (Some settings) state, []
            | None -> notice "Load configuration before editing defaults." state

    let private saveSettings destination snapshot sections state =
        if not state.connected then
            notice "Reconnect to save configuration." state
        else
            querySettings
                (RequestContext.DetailSettingsSave destination)
                (SettingsRequest.Update(snapshot.version, sections))
                state

    let private saveProfile original panel state =
        match DetailForms.profile original (DetailForms.read panel) with
        | Error reason -> notice reason state
        | Ok value ->
            let exists =
                ClientPanels.exists
                    (fun page ->
                        match page.state with
                        | PanelState.Profiles names -> List.contains value.name names
                        | _ -> false)
                    state

            if original.IsNone && exists then
                notice "That profile name is already in use." state
            else
                profile (ProfileRequest.Save value) state

    let private save (panel: ClientPanel) state =
        let read = DetailForms.read panel

        match panel.state with
        | PanelState.SettingsDetail(SettingsDetail.TokenBudget, _) ->
            let next, effects =
                ClientSettingsActions.submitBudget (read DetailFieldId.TokenBudget) state

            if effects.IsEmpty then
                next, effects
            else
                let closed, cleanup = closePanel next in closed, effects @ cleanup
        | PanelState.SettingsDetail(SettingsDetail.Instructions, _) ->
            let text = read DetailFieldId.Instructions

            submitSetup
                (fun setup ->
                    { setup with
                        instructions = if text = "" then None else Some text })
                state
        | PanelState.SettingsDetail(SettingsDetail.SessionTools, _) ->
            submitSetup
                (fun setup ->
                    { setup with
                        tools = DetailForms.tools DetailFieldId.SessionTools read })
                state
        | PanelState.SettingsDetail(detail, Some settings) ->
            match ConfigForms.sections detail settings.config read with
            | Ok sections -> saveSettings SettingsSaveDestination.Parent settings sections state
            | Error reason -> notice reason state
        | PanelState.ProfileDetail ProfileDetail.New -> saveProfile None panel state
        | PanelState.ProfileDetail(ProfileDetail.Edit name) -> saveProfile (Some name) panel state
        | _ -> state, []

    let private changeCollection action detail settings state =
        let config = settings.config

        let save section =
            saveSettings (SettingsSaveDestination.Collection None) settings [ section ] state

        match action, detail with
        | DetailAction.RemoveProvider name, SettingsCollection.Providers ->
            saveSettings
                (SettingsSaveDestination.Collection None)
                settings
                (ConfigForms.providerChanges config (Some name) None)
                state
        | DetailAction.RemoveMount index, SettingsCollection.Mcp ->
            let items = ConfigForms.mounts config

            if index >= 0 && index < items.Length then
                ConfigurationSection.Mcp(Some(List.removeAt index items)) |> save
            else
                state, []
        | DetailAction.RemoveHook(group, index), SettingsCollection.Hooks expected when group = expected ->
            let items = ConfigForms.hookList group config

            if index >= 0 && index < items.Length then
                items |> List.removeAt index |> ConfigForms.hookSection group config |> save
            else
                state, []
        | DetailAction.MoveHook(group, index, delta), SettingsCollection.Hooks expected when group = expected ->
            let items = ConfigForms.hookList group config
            let destination = index + delta

            if
                index >= 0
                && index < items.Length
                && destination >= 0
                && destination < items.Length
            then
                items
                |> List.removeAt index
                |> List.insertAt destination items[index]
                |> ConfigForms.hookSection group config
                |> fun section ->
                    saveSettings
                        (SettingsSaveDestination.Collection(Some(string<int> destination)))
                        settings
                        [ section ]
                        state
            else
                state, []
        | _ -> state, []

    let private setDeletion value =
        ClientPanels.update (ClientPanel.updateSessions (fun browser -> { browser with deletion = value }))

    let act action (state: ClientSnapshot) =
        match state.panel with
        | Some panel ->
            match action, panel.state with
            | DetailAction.Open detail, (PanelState.Settings _ | PanelState.SettingsDetail _ | PanelState.ModelPicker _) ->
                if ClientRequests.savingDefaults state then
                    state, []
                else
                    openDetail detail panel state
            | DetailAction.SetSessionPermission mode, PanelState.Settings _ ->
                ClientSettingsActions.setSessionPermission mode state
            | DetailAction.ToggleRawPrompt, PanelState.Settings _ when (conversation state).session.IsNone ->
                ClientSettingsActions.actStepSetting (PanelField.SettingsRow SettingsRowId.SessionRawPrompt) 1 state
            | DetailAction.SetSessionProfile name, PanelState.SettingsDetail(SettingsDetail.SessionProfile _, _) when
                panel.request.IsNone
                ->
                submitSetup (fun setup -> { setup with profile = name }) state
            | DetailAction.CancelSessionDelete, PanelState.Sessions _ when panel.request.IsNone ->
                setDeletion None state, []
            | DetailAction.NewProfile, PanelState.Profiles _ ->
                ClientPanels.openPanel (PanelState.ProfileDetail ProfileDetail.New) state
                |> ClientPanels.update (DetailForms.seedValues (DetailForms.profileValues None)),
                []
            | _ when panel.request.IsSome -> state, []
            | DetailAction.Save, _ -> save panel state
            | DetailAction.ClearModel, PanelState.SettingsDetail(SettingsDetail.Model classifier, Some settings) ->
                saveSettings SettingsSaveDestination.Parent settings [ ConfigForms.modelSection classifier None ] state
            | _, PanelState.SettingsDetail(SettingsDetail.Collection collection, Some settings) ->
                changeCollection action collection settings state
            | DetailAction.OpenProfile name, PanelState.Profiles names when List.contains name names ->
                ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.Loading name)) state
                |> profile (ProfileRequest.Get name)
            | DetailAction.StartProfileNamed(name, browse), PanelState.Profiles names when List.contains name names ->
                if browse then
                    ClientPathPicker.openSetting (PanelField.ProfileDirectory name) state
                else
                    startProfile name (conversation state).workdir state
            | DetailAction.ConfirmProfileDeleteNamed name, PanelState.Profiles names when List.contains name names ->
                ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.ConfirmDelete name)) state, []
            | DetailAction.ConfirmProfileDelete, PanelState.ProfileDetail(ProfileDetail.Edit name) ->
                ClientPanels.openPanel (PanelState.ProfileDetail(ProfileDetail.ConfirmDelete name)) state, []
            | DetailAction.DeleteProfile, PanelState.ProfileDetail(ProfileDetail.ConfirmDelete name) ->
                profile (ProfileRequest.Delete name) state
            | DetailAction.StartProfile browse, PanelState.ProfileDetail(ProfileDetail.Edit name) ->
                if browse then
                    ClientPathPicker.openSetting (PanelField.ProfileDirectory name) state
                else
                    startProfile name (conversation state).workdir state
            | DetailAction.ConfirmSessionDelete id, PanelState.Sessions _ ->
                let snapshot =
                    state.sessions.TryFind id
                    |> Option.orElseWith (fun () -> panel.sessionRows.TryFind id |> Option.map _.snapshot)

                match snapshot with
                | Some snapshot ->
                    let confirmation =
                        SessionDeletion.Confirm(id, snapshot.state <> SessionRunState.Closed)

                    setDeletion (Some confirmation) state, []
                | None -> state, []
            | DetailAction.DeleteSession, PanelState.Sessions browser ->
                match browser.deletion with
                | Some(SessionDeletion.Confirm(session, force)) ->
                    send (fun id -> Request.DeleteSession(id, session, force)) state
                | Some(SessionDeletion.ForceSubtree session) ->
                    send (fun id -> Request.DeleteSession(id, session, true)) state
                | None -> state, []
            | _ -> state, []
        | None -> state, []
