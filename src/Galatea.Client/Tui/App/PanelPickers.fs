namespace Galatea.Tui

module internal PathPickerLaunch =
    let tryCreate field =
        let folder = PathPickerKind.Folder
        let file extensions = PathPickerKind.File extensions

        let target label kind clearable =
            Some
                {
                    label = label
                    kind = kind
                    clearable = clearable
                }

        match field with
        | FormField.ProfileDirectory _ -> target "Session directory" folder false
        | FormField.Group(GroupField.Group GroupHeaderField.TargetDirectory) -> target "Target directory" folder false
        | FormField.Group(GroupField.Member(_, GroupMemberField.Workdir)) -> target "Working directory" folder false
        | FormField.Detail(ConfigFieldId.Provider ProviderField.AuthFile) -> target "Auth file" (file [ ".json" ]) true
        | FormField.Detail(ConfigFieldId.Mount MountField.TokenFile) -> target "Token file" (file []) true
        | FormField.Session SettingField.Workdir -> target SettingField.Workdir.label folder false
        | FormField.Avatar AvatarSettingField.Model -> target AvatarSettingField.Model.label (file [ ".pmx" ]) true
        | _ -> None


module internal PanelPickers =
    let private supportsDetail (state: ClientSnapshot) (panel: ClientPanel) =
        function
        | FormField.Detail field when (PanelRouter.activeRequest state panel).IsNone ->
            match panel.state with
            | PanelPage.SettingsDetail local ->
                ConfigForms.fieldsFor state.conversationDefaults (DetailForms.read panel) local.detail
                |> List.exists (fun item ->
                    item.id = field
                    && ConfigForms.visible local.detail (DetailForms.read panel) item.id)
            | _ -> false
        | FormField.Group(GroupField.Group GroupHeaderField.TargetDirectory) when
            (PanelRouter.activeRequest state panel).IsNone
            ->
            match panel.state with
            | PanelPage.GroupEditor(GroupDetail.Edit {
                                                         mode = GroupEditorMode.Create creation
                                                     }) -> creation.selectedPreset.IsSome
            | _ -> false
        | FormField.Group(GroupField.Member(index, GroupMemberField.Workdir)) when
            (PanelRouter.activeRequest state panel).IsNone
            ->
            match panel.state with
            | PanelPage.GroupEditor(GroupDetail.Edit local) -> GroupEditorModel.supportsWorkdir index local
            | _ -> false
        | _ -> false

    let private update picker =
        PanelRouter.update (fun panel ->
            { panel with
                state = PanelPage.PathPicker picker
            })

    let private request intent read picker state =
        let id, next = ClientRequests.requestId state
        update (PathPicker.beginRead id intent picker) next, [ ClientEffect.ReadPathPicker(id, read) ]

    let resume (picker: PathPickerState) state =
        request (PathTravel.Open None) picker.start picker state

    let openSetting field (state: ClientSnapshot) =
        let workdir = ((ClientState.conversation state).Workdir(state.sessions))

        let openPicker options current (state: ClientSnapshot) =
            let destination =
                match state.panel with
                | Some panel -> PathPickerDestination.PanelField(panel.scope, field)
                | None -> PathPickerDestination.FooterWorkdir

            let picker = PathPicker.init destination options current workdir
            let next = PanelRouter.openPanel (PanelPage.PathPicker picker) state

            let next =
                match field, next.coveredPanels with
                | FormField.Group _,
                  ({
                       state = PanelPage.GroupEditor(GroupDetail.Edit _)
                   } as editor,
                   _) :: rest ->
                    let focus =
                        {
                            key = Some(editor.ControlKey(PanelKeys.entry PanelKind.GroupEditor field))
                            region = FocusRegion.Panel
                        }

                    { next with
                        panelStack = PanelStack.create next.panel ((editor, focus) :: rest)
                    }
                | _ -> next

            resume picker next

        match state.panel, PathPickerLaunch.tryCreate field, field with
        | Some {
                   state = PanelPage.ProfileDetail { mode = ProfileDetail.Edit(name, _) }
               },
          Some target,
          FormField.ProfileDirectory profile when profile = name -> openPicker target workdir state
        | Some {
                   state = PanelPage.Profiles { names = names }
               },
          Some target,
          FormField.ProfileDirectory name when List.contains name names -> openPicker target workdir state
        | Some({
                   state = PanelPage.SettingsDetail _ | PanelPage.GroupEditor(GroupDetail.Edit _)
               } as origin),
          Some target,
          (FormField.Detail _ | FormField.Group _) when supportsDetail state origin field ->
            openPicker target (ClientEditors.pageText origin field "") state
        | None, Some target, FormField.Session SettingField.Workdir -> openPicker target workdir state
        | Some { state = PanelPage.Settings _ }, Some _, FormField.Avatar AvatarSettingField.Model when
            state.preferencesPending.IsSome
            ->
            ClientState.savingPreferences state
        | Some { state = PanelPage.Settings _ }, Some target, _ ->
            let setting =
                match field with
                | FormField.Session SettingField.Workdir -> Some workdir
                | FormField.Avatar AvatarSettingField.Model ->
                    Some(AvatarSettingFields.rawValue AvatarSettingField.Model state.preferences.avatar)
                | _ -> None

            match setting with
            | Some current ->
                state
                |> PanelRouter.update (PanelRouter.selectRow PanelMsg.Config field.key)
                |> openPicker target current
            | None -> state, []
        | _ -> state, []


    let private complete outcome (state: ClientSnapshot) =
        let rejected message =
            PanelRouter.update
                (fun panel ->
                    match panel.state with
                    | PanelPage.PathPicker picker ->
                        { panel with
                            state = PanelPage.PathPicker { picker with notice = Some message }
                        }
                    | _ -> panel)
                state,
            []

        let finish apply =
            let parent, cleanup = ClientState.closePanel state
            let next, effects = apply parent
            next, cleanup @ effects

        match state.panel with
        | Some({ state = PanelPage.PathPicker picker } as active) ->
            match outcome with
            | PathPickerOutcome.Cancelled -> finish (fun next -> next, [])
            | _ ->
                let value =
                    match outcome with
                    | PathPickerOutcome.Selected path -> path
                    | _ -> ""

                let applySetting field =
                    let parent, cleanup = ClientState.closePanel state
                    let next, effects = SettingsActions.applyPickedPath field value parent

                    let refusal =
                        next.feedback.actionOwner
                        |> Option.bind (fun owner ->
                            match next.feedback.conditions.TryFind owner with
                            | Some current when parent.feedback.conditions.TryFind owner <> Some current ->
                                Some current.text
                            | _ -> None)

                    match effects, refusal with
                    | [], Some text -> rejected text
                    | [], None when obj.ReferenceEquals(next, parent) ->
                        rejected "The setting cannot be updated right now."
                    | _ -> next, cleanup @ effects

                match picker.destination, state.coveredPanels with
                | PathPickerDestination.FooterWorkdir, [] when state.selected = active.owner ->
                    applySetting (FormField.Session SettingField.Workdir)
                | PathPickerDestination.PanelField(scope, field), (parent, _) :: _ when
                    parent.scope = scope
                    && parent.owner = active.owner
                    && parent.owner = state.selected
                    ->
                    let setDetail field =
                        if supportsDetail state parent field then
                            finish (fun next ->
                                ClientPanelUpdate.update (PanelAction.SetFieldText(field, value)) next, [])
                        else
                            rejected "The field is no longer available."

                    match parent.state, field with
                    | PanelPage.ProfileDetail { mode = ProfileDetail.Edit(name, _) }, FormField.ProfileDirectory profile when
                        name = profile
                        ->
                        finish (ClientState.startProfile profile value)
                    | PanelPage.Profiles { names = names }, FormField.ProfileDirectory profile when
                        List.contains profile names
                        ->
                        finish (ClientState.startProfile profile value)
                    | PanelPage.SettingsDetail _, FormField.Detail _
                    | PanelPage.GroupEditor(GroupDetail.Edit _), FormField.Group _ -> setDetail field
                    | PanelPage.Settings _, FormField.Avatar AvatarSettingField.Model when
                        state.preferencesPending.IsSome
                        ->
                        rejected "Model path not applied. Retry after the current save."
                    | PanelPage.Settings _, _ -> applySetting field
                    | _ -> rejected "The field is no longer available."
                | _ -> rejected "The original destination is no longer available."
        | _ -> state, []

    let private focus key (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    focusIntent =
                        FocusIntent.Return(
                            {
                                key = state.panel |> Option.map (fun panel -> panel.ControlKey key)
                                region = FocusRegion.Panel
                            },
                            false
                        )
                }
        }

    let execute command (state: ClientSnapshot) =
        match command, state.panel with
        | PathPickerCommand.Focus key, Some { state = PanelPage.PathPicker _ } -> focus key state, []
        | PathPickerCommand.Read(intent, read), Some { state = PanelPage.PathPicker picker } ->
            request intent read picker state
        | PathPickerCommand.Complete outcome, Some { state = PanelPage.PathPicker _ } -> complete outcome state
        | _ -> state, []

    let act action (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelPage.PathPicker picker } ->
            let next, command = PathPicker.update action picker
            execute command (update next state)
        | _ -> state, []

    let received id result (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelPage.PathPicker picker } ->
            let next, command = PathPicker.received id result picker
            let accepted = update next state

            let accepted =
                if
                    picker.reading.IsSome
                    && next.reading.IsNone
                    && next.notice.IsNone
                    && state.focusOrigin.key =
                        (state.panel |> Option.map (fun panel -> panel.ControlKey PathPicker.filterKey))
                    && next.filter.Text = ""
                    && not (PathPicker.tree "" next).IsEmpty
                    && (((PathPicker.tree "" picker).IsEmpty && picker.filter.Text = "")
                        || PathPicker.isPath (picker.filter.Text.Trim()))
                then
                    focus PathPicker.listKey.terminalKey accepted
                else
                    accepted

            execute command accepted
        | _ -> state, []
