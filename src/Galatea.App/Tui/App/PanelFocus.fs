namespace Galatea.Tui

open Galatea.Terminal

module internal PanelFocus =
    let private localKeys (state: ClientSnapshot) (panel: ClientPanel) =
        let list slot = PanelKeys.list panel.name slot

        let entry field = PanelKeys.entry panel.name field

        let button name = PanelKeys.button panel.name name

        match panel.state with
        | PanelPage.Workspace { deletion = Some _ } -> [ WorkspaceModel.cancelKey ]
        | PanelPage.Workspace _ -> [ list "" ]
        | PanelPage.RoomEditor(ChannelDetail.Edit _) -> [ entry (FormField.Room(RoomField.Room ChannelField.Title)) ]
        | PanelPage.RoomEditor(ChannelDetail.ConfirmDelete _) -> [ button "detail:cancel-delete" ]
        | PanelPage.Question question ->
            let target =
                match question with
                | QuestionModel.Room _ ->
                    QuestionActions.currentQuestion state
                    |> Option.map (fun (sid, _, q) -> ("answer:" + sid + ":" + q.id), q)
                | QuestionModel.Private question -> question |> Option.map (fun q -> "", q)

            match target with
            | Some(_, q) when q.options.IsEmpty -> [ QuestionModel.answerKey q.id ]
            | Some(slot, q) -> [ list slot; QuestionModel.answerKey q.id ]
            | _ -> [ "scroll" ]
        | PanelPage.Settings _ -> [ list "settings-fields" ]
        | PanelPage.SettingsDetail local ->
            match local.detail with
            | SettingsDetail.SessionProfile _
            | SettingsDetail.Collection _ -> [ list "" ]
            | detail ->
                ConfigForms.fieldsFor local.settings (DetailForms.read panel) detail
                |> List.tryHead
                |> Option.map (fun field ->
                    match field.input with
                    | DetailInput.Choices _ -> button (("detail:choice:" + field.id.key))
                    | _ -> entry (FormField.Detail field.id))
                |> Option.toList
        | PanelPage.BackdropDim _ -> [ entry FormField.BackdropDim ]
        | PanelPage.QuickSetup _ -> [ button ("detail:choice:provider:kind") ]
        | PanelPage.ModelPicker { customModel = Some _ } -> [ entry FormField.CustomModel; list "" ]
        | PanelPage.ModelPicker _
        | PanelPage.ChoicePicker _ -> [ list "" ]
        | PanelPage.PathPicker _ -> [ PathPicker.listKey.terminalKey; PathPicker.filterKey ]
        | PanelPage.Profiles _ -> [ list ""; button "detail:new" ]
        | PanelPage.ProfileDetail local ->
            match local.mode with
            | ProfileDetail.New -> [ entry (FormField.Detail(ConfigFieldId.Profile ProfileField.Name)) ]
            | ProfileDetail.Edit _ -> [ entry (FormField.Detail(ConfigFieldId.Profile ProfileField.DisplayName)) ]
            | ProfileDetail.ConfirmDelete _ -> [ button "detail:cancel-delete" ]
            | ProfileDetail.Loading _ -> []
        | PanelPage.Tools _ -> [ list "capabilities"; entry FormField.CapabilityQuery ]
        | _ -> PanelRouter.focusCandidates panel |> List.map _.local

    let private candidates state (panel: ClientPanel) =
        localKeys state panel
        |> List.map (fun local ->
            { scope = panel.keyScope
              local = local })

    let initial state panel =
        candidates state panel |> List.tryHead |> Option.map FocusResolver.key

    let resolve state panel (targets: FocusTarget list) =
        FocusResolver.resolve (candidates state panel) targets
