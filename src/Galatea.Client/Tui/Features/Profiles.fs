namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

open FormWidgets

module internal Profiles =
    let private action frame value =
        send frame (PanelMsg.Profiles(ListInput.Invoke value))

    let private command frame key label value =
        renderButton frame key label (fun () -> action frame value)

    let listPresentation (frame: PanelRenderFrame) width (local: ProfilesModel) =
        let names = ClientState.filteredProfiles frame.panel local.names

        let empty =
            if frame.panel.request.IsSome then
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
                (if frame.panel.request.IsSome || not frame.state.connected then
                     None
                 else
                     Some($"{local.names.Length} items"))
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
                    (ListInput.Select >> PanelMsg.Profiles >> send frame)
                    frame.height
                    (Some empty)
                    [
                        for name in names -> name, name, fun () -> action frame (DetailAction.OpenProfile name)
                    ]
                |> Ui.bind (bindListFilter frame FormField.ProfileFilter)
        }
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.FilterBar header) hint shortcuts

    let private profile frame detail =
        match detail with
        | ProfileDetail.Loading _ ->
            PanelContent.build {
                if frame.panel.notice.IsNone then
                    yield mutedNote frame "Loading profile…"
            }
        | ProfileDetail.ConfirmDelete _ when frame.panel.request.IsSome ->
            PanelContent.build { yield mutedNote frame "Deleting…" }
        | ProfileDetail.ConfirmDelete name ->
            PanelContent.build {
                renderBlastRadiusBanner frame ("Delete " + name + "?") ""

                buttons
                    [
                        renderButton frame "detail:cancel-delete" "Cancel" (fun () ->
                            renderDispatch frame ClientAction.Escape)
                        command frame "detail:confirm-delete" "Delete profile" DetailAction.DeleteProfile
                    ]

                renderMenuHint frame "Tab switch · Enter confirm focused"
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
            | ProfileDetail.Edit(name, _) -> name

        let shortcuts bindings =
            match detail with
            | ProfileDetail.New
            | ProfileDetail.Edit _ -> TerminalKeys.bind bindings "Ctrl+S" (fun () -> action frame DetailAction.Save)
            | _ -> ()

        profile frame detail
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.Title(title, "")) "" shortcuts
