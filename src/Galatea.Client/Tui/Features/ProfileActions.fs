namespace Galatea.Tui

open Galatea.Protocol

module internal ProfileActions =
    open ClientState

    let private notice text =
        PanelRouter.notify (PanelNotice.Attention text)

    let private send make (state: ClientSnapshot) =
        if state.connected then
            let id, next = ClientRequests.requestId state
            sendPanelRequest RequestContext.Default (make id) next
        else
            notice "Reconnect to send." state

    let private profile request =
        send (fun id -> Request.Profile(id, request))

    let private saveProfile original panel state =
        match DetailForms.profile original (DetailForms.read panel) with
        | Error reason -> notice reason state
        | Ok value ->
            let exists =
                PanelRouter.exists
                    (fun page ->
                        match page.state with
                        | PanelPage.Profiles { names = names } -> List.contains value.name names
                        | _ -> false)
                    state

            if original.IsNone && exists then
                notice "That profile name is already in use." state
            else
                profile (ProfileRequest.Save value) state

    let update action (panel: ClientPanel) state =
        match action, panel.state with
        | DetailAction.NewProfile, PanelPage.Profiles _ ->
            PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create ProfileDetail.New)) state
            |> PanelRouter.update (DetailForms.seedValues (DetailForms.profileValues None)),
            []
        | _ when (PanelRouter.activeRequest state panel).IsSome -> state, []
        | DetailAction.Save, PanelPage.ProfileDetail { mode = ProfileDetail.New } -> saveProfile None panel state
        | DetailAction.Save, PanelPage.ProfileDetail { mode = ProfileDetail.Edit(name, _) } ->
            saveProfile (Some name) panel state
        | DetailAction.OpenProfile name, PanelPage.Profiles { names = names } when List.contains name names ->
            PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Loading name))) state
            |> profile (ProfileRequest.Get(ProfileName.create name))
        | DetailAction.StartProfileNamed(name, browse), PanelPage.Profiles { names = names } when
            List.contains name names
            ->
            if browse then
                PanelPickers.openSetting (FormField.ProfileDirectory name) state
            else
                startProfile name ((conversation state).Workdir(state.sessions)) state
        | DetailAction.ConfirmProfileDeleteNamed name, PanelPage.Profiles { names = names } when
            List.contains name names
            ->
            PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.ConfirmDelete name))) state,
            []
        | DetailAction.ConfirmProfileDelete, PanelPage.ProfileDetail { mode = ProfileDetail.Edit(name, _) } ->
            PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.ConfirmDelete name))) state,
            []
        | DetailAction.DeleteProfile,
          PanelPage.ProfileDetail {
                                      mode = ProfileDetail.ConfirmDelete name
                                  } -> profile (ProfileRequest.Delete(ProfileName.create name)) state
        | DetailAction.StartProfile browse, PanelPage.ProfileDetail { mode = ProfileDetail.Edit(name, _) } ->
            if browse then
                PanelPickers.openSetting (FormField.ProfileDirectory name) state
            else
                startProfile name ((conversation state).Workdir(state.sessions)) state
        | _ -> state, []
