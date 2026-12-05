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

    let profiles frame (local: ProfilesModel) =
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

        PanelContent.build {

            yield
                renderList
                    frame
                    PanelList.Profiles
                    local.selected
                    (ListInput.Select >> PanelMsg.Profiles >> send frame)
                    (standardListHeight frame)
                    (Some empty)
                    [
                        for name in names -> name, name, fun () -> action frame (DetailAction.OpenProfile name)
                    ]
                |> Ui.bind (fun bindings ->
                    bindListFilter frame FormField.ProfileFilter bindings

                    let selected action () =
                        bindings.SelectedListIndex()
                        |> Option.bind (fun index -> List.tryItem index names)
                        |> Option.iter (action >> send frame)

                    bindings.Bind("N", fun () -> action frame DetailAction.NewProfile)

                    bindings.Bind(
                        "S",
                        selected (fun name ->
                            PanelMsg.Profiles(ListInput.Invoke(DetailAction.StartProfileNamed(name, false))))
                    )

                    bindings.Bind(
                        "W",
                        selected (fun name ->
                            PanelMsg.Profiles(ListInput.Invoke(DetailAction.StartProfileNamed(name, true))))
                    )

                    bindings.Bind(
                        "D",
                        selected (DetailAction.ConfirmProfileDeleteNamed >> ListInput.Invoke >> PanelMsg.Profiles)
                    ))

            yield buttons [ command frame "detail:new" "New profile" DetailAction.NewProfile ]
            yield renderMenuHint frame "↑↓ · Enter edit · n new · s start · w folder · d del · / filter · Esc close"
        }

    let profile frame detail =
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
                mutedNote frame ("Delete profile " + name + "?")

                buttons
                    [
                        command frame "detail:confirm-delete" "Delete profile" DetailAction.DeleteProfile
                        renderButton frame "detail:cancel-delete" "Cancel" (fun () ->
                            renderDispatch frame ClientAction.Escape)
                    ]

                renderMenuHint frame "Tab switch · Enter confirm focused · Esc cancel"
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

    let listPresentation (frame: PanelRenderFrame) width (local: ProfilesModel) =
        let names = local.names
        let shown = ClientState.filteredProfiles frame.panel names |> List.length

        let header =
            renderFilterHeading
                { frame with width = width }
                "Profiles"
                (if frame.panel.request.IsSome || not frame.state.connected then
                     None
                 else
                     Some($"{names.Length} items"))
                (Some(shown, names.Length))
                FormField.ProfileFilter
                "/ filter"
                (fun () -> renderDispatch frame (ClientAction.FocusPanelList PanelList.Profiles))
                PanelList.Profiles

        profiles frame local
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.FilterBar header) "↑↓ select · Enter open" ignore

    let detailPresentation frame detail =
        let title =
            match detail with
            | ProfileDetail.New -> "New profile"
            | ProfileDetail.Loading name
            | ProfileDetail.ConfirmDelete name
            | ProfileDetail.Edit(name, _) -> name

        let shortcuts bindings =
            match detail with
            | ProfileDetail.New
            | ProfileDetail.Edit _ -> TerminalKeys.bind bindings "Ctrl+S" (fun () -> action frame DetailAction.Save)
            | _ -> ()

        profile frame detail
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.Title(title, "")) "" shortcuts
