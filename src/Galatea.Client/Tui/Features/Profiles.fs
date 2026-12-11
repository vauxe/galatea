namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

open FormWidgets

module internal Profiles =
    let private action frame value =
        renderDispatch frame (ClientAction.Detail value)

    let private command frame key label value =
        renderButton frame key label (fun () -> action frame value)

    let listPresentation (frame: PanelRenderFrame) width (local: ProfilesModel) =
        let names = ClientState.filteredProfiles frame.panel local.names

        let empty =
            if frame.request.IsSome then
                "Loading profiles…"
            elif frame.panel.notice.IsSome then
                ""
            elif not frame.state.connected then
                "Reconnect to load profiles."
            elif ClientEditors.pageText frame.panel FormField.ProfileFilter "" = "" then
                "No profiles saved yet."
            else
                "No matching profiles."

        let header =
            renderFilterHeading
                { frame with width = width }
                "Profiles"
                (if frame.request.IsSome then Some "Loading…"
                 elif not frame.state.connected then None
                 else Some($"{local.names.Length} items"))
                (Some(names.Length, local.names.Length))
                FormField.ProfileFilter
                "/ filter"
                (fun () -> renderDispatch frame (ClientAction.FocusPanelList PanelList.Profiles))
                PanelList.Profiles

        let shortcuts (bindings: Bindings) =
            bindings.Bind("N", fun () -> action frame DetailAction.NewProfile)
            bindings.Bind("/", fun () -> renderDispatch frame (ClientAction.FocusPanelFilter FormField.ProfileFilter))

            for name in
                local.selected
                |> Option.filter (fun name -> List.contains name names)
                |> Option.orElseWith (fun () -> List.tryHead names)
                |> Option.toList do
                bindings.Bind("S", fun () -> action frame (DetailAction.StartProfileNamed(name, false)))
                bindings.Bind("W", fun () -> action frame (DetailAction.StartProfileNamed(name, true)))
                bindings.Bind("D", fun () -> action frame (DetailAction.ConfirmProfileDeleteNamed name))

        let hint =
            if names.IsEmpty then
                "n new"
            else
                "↑↓ · Enter edit · n new · s start · w folder · d del"

        PanelContent.build {

            yield
                renderList
                    frame
                    PanelList.Profiles
                    local.selected
                    (PanelMsg.SelectRow >> send frame)
                    frame.height
                    (Some empty)
                    [
                        for name in names -> name, name, fun () -> action frame (DetailAction.OpenProfile name)
                    ]
                |> Ui.bind (bindListFilter frame FormField.ProfileFilter)
        }
        |> PanelWidgets.present (PanelHeader.FilterBar header) hint shortcuts

    let private profile frame detail =
        match detail with
        | ProfileDetail.Loading _ ->
            PanelContent.build {
                if frame.panel.notice.IsNone then
                    yield mutedNote frame "Loading profile…"
            }
        | ProfileDetail.ConfirmDelete _ when frame.request.IsSome ->
            PanelContent.build { yield mutedNote frame "Deleting…" }
        | ProfileDetail.ConfirmDelete name ->
            PanelContent.build {
                blastRadiusBanner frame.palette ("Delete " + name + "?")

                PanelControls.confirmationButtons
                    (buttonKey frame.panel)
                    ("detail:cancel-delete", "Cancel", fun () -> renderDispatch frame ClientAction.Escape)
                    ("detail:confirm-delete", "Delete profile", fun () -> action frame DetailAction.DeleteProfile)

                menuHint "Tab switch · Enter confirm focused"
            }
        | (ProfileDetail.New | ProfileDetail.Edit _) ->
            let isNew = detail = ProfileDetail.New

            let actions =
                [
                    if not isNew then
                        command frame "detail:start" "Start Session" (DetailAction.StartProfile false)
                        command frame "detail:start-directory" "Choose directory…" (DetailAction.StartProfile true)
                        command frame "detail:delete" "Delete" DetailAction.ConfirmProfileDelete
                ]

            ConfigFormView.form
                frame
                (DetailForms.toolsVisible ConfigFieldId.ProfileTools (DetailForms.read frame.panel))
                (DetailForms.profileFields isNew)
                actions

    let detailPresentation frame detail =
        let title =
            match detail with
            | ProfileDetail.New -> "New profile"
            | ProfileDetail.ConfirmDelete _ -> "Delete profile"
            | ProfileDetail.Loading name
            | ProfileDetail.Edit(name, _, _) -> name

        let shortcuts bindings =
            match detail with
            | ProfileDetail.New
            | ProfileDetail.Edit _ -> TerminalKeys.bind bindings "Ctrl+S" (fun () -> action frame DetailAction.Save)
            | _ -> ()

        profile frame detail
        |> PanelWidgets.present (PanelHeader.Title(title, "")) "" shortcuts

module internal ProfileActions =
    open ClientState

    let private profile request =
        submitPanelRequest (fun id -> Request.Profile(id, request))

    let private saveProfile original panel state =
        match DetailForms.profile original (DetailForms.read panel) with
        | Error reason -> PanelRouter.attention reason state
        | Ok value ->
            let exists =
                PanelRouter.exists
                    (fun page ->
                        match page.state with
                        | PanelPage.Profiles { names = names } -> List.contains value.name names
                        | _ -> false)
                    state

            if original.IsNone && exists then
                PanelRouter.attention "That profile name is already in use." state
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
        | DetailAction.Save,
          PanelPage.ProfileDetail {
                                      mode = ProfileDetail.Edit(name, _, _)
                                  } -> saveProfile (Some name) panel state
        | DetailAction.OpenProfile name, PanelPage.Profiles { names = names } when List.contains name names ->
            PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Loading name))) state
            |> requestProfile RequestContext.Default name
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
        | DetailAction.ConfirmProfileDelete,
          PanelPage.ProfileDetail {
                                      mode = ProfileDetail.Edit(name, _, _)
                                  } ->
            PanelRouter.openPanel (PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.ConfirmDelete name))) state,
            []
        | DetailAction.DeleteProfile,
          PanelPage.ProfileDetail {
                                      mode = ProfileDetail.ConfirmDelete name
                                  } -> profile (ProfileRequest.Delete(ProfileName.create name)) state
        | DetailAction.StartProfile browse,
          PanelPage.ProfileDetail {
                                      mode = ProfileDetail.Edit(name, _, _)
                                  } ->
            if browse then
                PanelPickers.openSetting (FormField.ProfileDirectory name) state
            else
                startProfile name ((conversation state).Workdir(state.sessions)) state
        | _ -> state, []
