namespace Galatea.Tui

open Galatea.Terminal

module internal FocusResolver =
    let key (candidate: PanelFocusRequest) = candidate.scope.key candidate.local

    let resolve (candidates: PanelFocusRequest list) (targets: FocusTarget list) =
        candidates
        |> List.tryPick (fun candidate ->
            let key = key candidate

            targets
            |> List.tryFind (fun target -> target.Region = FocusRegion.Panel.key && target.Key = key))

module internal PanelFocus =
    let private localKeys (state: ClientSnapshot) (panel: ClientPanel) =

        let entry field = PanelKeys.entry panel.name field

        let button name = PanelKeys.button panel.name name

        match panel.state with
        | PanelPage.Setup wizard -> [ SetupWizard.focusKey state.setupData wizard ]
        | PanelPage.Hub { confirmation = Some _ } -> [ HubModel.cancelKey ]
        | PanelPage.Hub _ -> [ PanelList.Hub.terminalKey ]
        | PanelPage.GroupEditor(GroupDetail.Edit _) ->
            [ entry (FormField.Group(GroupField.Group GroupHeaderField.Title)) ]
        | PanelPage.GroupEditor(GroupDetail.ConfirmDelete _) -> [ button "detail:cancel-delete" ]
        | PanelPage.Question question ->
            let target =
                match question with
                | QuestionModel.Group _ ->
                    QuestionActions.currentQuestion state
                    |> Option.map (fun (sid, _, q) -> PanelList.GroupQuestionOptions(sid, q.id), q)
                | QuestionModel.Private(question, _) -> question |> Option.map (fun q -> PanelList.QuestionOptions, q)

            match target with
            | Some(_, q) when q.options.IsEmpty -> [ QuestionModel.answerKey q.id ]
            | Some(slot, q) -> [ slot.terminalKey; QuestionModel.answerKey q.id ]
            | _ -> [ "scroll" ]
        | PanelPage.Settings _ -> [ PanelList.SettingsFields.terminalKey ]
        | PanelPage.SettingsDetail local ->
            match local.detail with
            | SettingsDetail.SessionProfile _
            | SettingsDetail.Collection _ -> [ PanelList.ConfigCollection.terminalKey ]
            | detail ->
                ConfigForms.fieldsFor state.conversationDefaults (DetailForms.read panel) detail
                |> List.tryHead
                |> Option.map (fun field ->
                    match field.input with
                    | DetailInput.Choices _ -> button (("detail:choice:" + field.id.key))
                    | _ -> entry (FormField.Detail field.id))
                |> Option.toList
        | PanelPage.BackdropDim _ -> [ entry FormField.BackdropDim ]
        | PanelPage.ModelPicker { customModel = Some _ } ->
            [ entry FormField.CustomModel; PanelList.Models.terminalKey ]
        | PanelPage.ModelPicker _ -> [ PanelList.Models.terminalKey ]
        | PanelPage.ChoicePicker _ -> [ PanelList.Choices.terminalKey ]
        | PanelPage.PathPicker _ -> [ PathPicker.listKey.terminalKey; PathPicker.filterKey ]
        | PanelPage.Profiles _ -> [ PanelList.Profiles.terminalKey ]
        | PanelPage.ProfileDetail local ->
            match local.mode with
            | ProfileDetail.New -> [ entry (FormField.Detail(ConfigFieldId.Profile ProfileField.Name)) ]
            | ProfileDetail.Edit _ -> [ entry (FormField.Detail(ConfigFieldId.Profile ProfileField.DisplayName)) ]
            | ProfileDetail.ConfirmDelete _ -> [ button "detail:cancel-delete" ]
            | ProfileDetail.Loading _ -> []
        | PanelPage.Tools _ -> [ PanelList.Capabilities.terminalKey; entry FormField.CapabilityQuery ]
        | PanelPage.Status _ -> StatusPanelState.focusCandidates
        | PanelPage.Rename _ -> Dialogs.Rename.focusCandidates
        | PanelPage.Close -> Dialogs.Close.focusCandidates
        | PanelPage.Leave -> Dialogs.Leave.focusCandidates
        | PanelPage.Btw _ -> Dialogs.Btw.focusCandidates
        | PanelPage.Context _ -> ContextPanelState.focusCandidates
        | PanelPage.Call _ -> CallPanelState.focusCandidates
        | PanelPage.Item item -> ItemPanelState.focusCandidates item
        | PanelPage.Alerts -> AlertsPanelState.focusCandidates
        | PanelPage.Rewind _ -> RewindState.focusCandidates
        | PanelPage.Search _ -> SearchState.focusCandidates
        | PanelPage.GroupEditor _ -> []

    let private candidates state (panel: ClientPanel) =
        localKeys state panel
        |> List.map (fun local ->
            {
                scope = panel.keyScope
                local = local
            })

    let initial state panel =
        candidates state panel |> List.tryHead |> Option.map FocusResolver.key

    let resolve state panel (targets: FocusTarget list) =
        FocusResolver.resolve (candidates state panel) targets
