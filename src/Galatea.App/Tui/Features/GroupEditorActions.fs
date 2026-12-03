namespace Galatea.Tui

open Galatea.Protocol

module internal GroupEditorActions =
    open ClientRequests

    let private notice text =
        PanelRouter.notify (PanelNotice.Attention text)

    let private edit editor (panel: ClientPanel) =
        { panel with
            state = PanelPage.GroupEditor(ChannelDetail.Edit editor) }

    let private update editor = PanelRouter.update (edit editor)

    let private seed (state: ClientSnapshot) =
        let editor = GroupEditorModel.Empty GroupEditorMode.Create

        let fields =
            [ GroupField.Group ChannelField.TargetDirectory, (ClientState.conversation state).workdir ]

        PanelRouter.openPanel (PanelPage.GroupEditor(ChannelDetail.Edit(GroupEditorModel.seed fields editor))) state, []

    let private currentMembers (editor: GroupEditorModel) =
        match editor.mode with
        | GroupEditorMode.Create -> []
        | GroupEditorMode.Manage group ->
            group.members
            |> List.filter (fun member_ ->
                editor.members.TryFind member_.session_id
                <> Some(GroupMemberEdit.Remove member_.session_id))


    let private submit operation state =
        match GroupRequest.validate operation with
        | Ok request -> ClientChannels.manage request state
        | Error reason -> notice reason state

    let private save (editor: GroupEditorModel) panel (state: ClientSnapshot) =
        let additions =
            (editor.drafts
             |> List.map (fun i -> GroupForms.groupMember i panel ||> GroupPreset.withWorkdir))
            @ (editor.existing
               |> List.map (fun sid -> GroupMemberSpec.ExistingSession(sid, None, false)))

        let title, archived = GroupForms.channelValues panel

        match editor.mode with
        | GroupEditorMode.Create -> submit (GroupRequest.Create(title, additions)) state
        | GroupEditorMode.Manage group when
            title = group.title
            && archived = group.archived
            && additions.IsEmpty
            && editor.members.IsEmpty
            && editor.coordinatorChange.IsNone
            ->
            PanelRouter.notify (PanelNotice.Info "No changes to save.") state
        | GroupEditorMode.Manage group ->
            let changed previous value =
                if previous = value then None else Some value

            let changes =
                { title = changed group.title title
                  archived = changed group.archived archived
                  clear_coordinator = editor.coordinatorChange = Some None
                  additions = additions
                  members =
                    [ yield! Map.values editor.members
                      for sid in editor.coordinatorChange |> Option.flatten |> Option.toList do
                          yield GroupMemberEdit.SetCoordinator sid ] }

            submit (GroupRequest.Edit(group.group_id, changes)) state

    let private inlineSelected index (editor: GroupEditorModel) =
        editor.selection = Some(GroupEditorSelection.Inline index)

    let private presetRequest operation state =
        match GroupPresetRequest.validate operation with
        | Error reason -> notice reason state
        | Ok operation ->
            let id, next = requestId state
            ClientState.sendRequest RequestContext.Default (Request.GroupPreset(id, operation)) next

    let private savePreset (editor: GroupEditorModel) panel state =
        let title, _ = GroupForms.channelValues panel

        if not editor.existing.IsEmpty then
            notice "A preset requires inline member definitions. Remove existing Session references to save." state
        else
            let members =
                editor.drafts
                |> List.map (fun index -> GroupForms.groupMember index panel |> fst)

            presetRequest
                (GroupPresetRequest.Save
                    { name = (GroupForms.read panel (GroupField.Group ChannelField.PresetName)).Trim()
                      title = title
                      members = members })
                state

    let private actEditor action (editor: GroupEditorModel) panel state =
        match action, editor.mode with
        | ChannelAction.ListPresets, _ -> presetRequest GroupPresetRequest.List state
        | ChannelAction.GetPreset name, _ -> presetRequest (GroupPresetRequest.Get name) state
        | ChannelAction.SavePreset, GroupEditorMode.Manage group ->
            let name = (GroupForms.read panel (GroupField.Group ChannelField.PresetName)).Trim()
            presetRequest (GroupPresetRequest.SaveGroup(name, group.group_id)) state
        | ChannelAction.SavePreset, GroupEditorMode.Create -> savePreset editor panel state
        | ChannelAction.ChooseTargetDirectory, _ when editor.selectedPreset.IsSome ->
            PanelPickers.openSetting (FormField.Group(GroupField.Group ChannelField.TargetDirectory)) state
        | ChannelAction.UsePreset, _ ->
            match editor.selectedPreset with
            | Some preset ->
                submit
                    (GroupRequest.CreateFromPreset(
                        preset.name,
                        (GroupForms.read panel (GroupField.Group ChannelField.TargetDirectory)).Trim()
                    ))
                    state
            | None -> state, []
        | ChannelAction.DeletePreset, _ ->
            match editor.selectedPreset with
            | Some preset when editor.confirmPresetDelete -> presetRequest (GroupPresetRequest.Delete preset.name) state
            | Some _ ->
                update
                    { editor with
                        confirmPresetDelete = true }
                    state,
                []
            | None -> state, []
        | ChannelAction.Save, _ -> save editor panel state
        | ChannelAction.Add, _ ->

            let index = editor.nextDraft

            let fields =
                GroupForms.groupMemberSeed index "" "" (ClientState.conversation state).workdir

            let next =
                { editor with
                    drafts = editor.drafts @ [ index ]
                    nextDraft = index + 1
                    selection = Some(GroupEditorSelection.Inline index)
                    profiles = None }

            update (GroupEditorModel.seed fields next) state, []
        | ChannelAction.SelectInline index, _ when List.contains index editor.drafts ->
            let selection =
                if inlineSelected index editor then
                    None
                else
                    Some(GroupEditorSelection.Inline index)

            update
                { editor with
                    selection = selection
                    profiles = None }
                state,
            []
        | ChannelAction.ChooseDirectory index, _ when inlineSelected index editor ->
            PanelPickers.openSetting (FormField.Group(GroupField.Member(index, ChannelMemberField.Workdir))) state
        | ChannelAction.LoadProfiles index, _ when inlineSelected index editor ->
            match editor.profiles with
            | Some _ -> update { editor with profiles = None } state, []
            | None -> ClientState.listProfiles state
        | ChannelAction.PrefillProfile(index, profile), _ when
            inlineSelected index editor
            && (editor.profiles |> Option.exists (List.contains profile))
            ->
            let id, next = requestId state

            ClientState.sendRequest
                (RequestContext.GroupProfile index)
                (Request.Profile(id, ProfileRequest.Get profile))
                next
        | ChannelAction.RemoveDraftMember index, _ when List.contains index editor.drafts ->
            let next =
                { editor with
                    drafts = List.filter ((<>) index) editor.drafts }

            let next =
                if inlineSelected index editor then
                    { next with
                        selection = None
                        profiles = None }
                else
                    next

            let removeFields (panel: ClientPanel) =
                let editors =
                    editor.fields
                    |> Map.filter (fun field _ ->
                        match field with
                        | GroupField.Member(id, _) -> id <> index
                        | _ -> true)

                edit { next with fields = editors } panel

            PanelRouter.update removeFields state, []
        | ChannelAction.PickExisting None, _ when editor.selection = Some GroupEditorSelection.ExistingSessions ->
            update { editor with selection = None } state, []
        | ChannelAction.PickExisting cursor, _ when cursor.IsNone || editor.nextSession = cursor ->
            update
                { editor with
                    selection = Some GroupEditorSelection.ExistingSessions }
                state
            |> fun next ->
                if next.connected then
                    ClientState.requestGroupCandidates cursor next
                else
                    next, []
        | ChannelAction.ToggleExisting sid, _ ->
            let memberExists =
                currentMembers editor |> List.exists (fun member_ -> member_.session_id = sid)

            let existing =
                if List.contains sid editor.existing then
                    List.filter ((<>) sid) editor.existing
                elif
                    not memberExists
                    && (editor.candidates |> List.exists (fun entry -> entry.snapshot.session = sid))
                then
                    editor.existing @ [ sid ]
                else
                    editor.existing

            update { editor with existing = existing } state, []
        | ChannelAction.SelectMember id, GroupEditorMode.Manage group when
            group.members |> List.exists (fun m -> m.session_id = id)
            ->
            update
                { editor with
                    selection = Some(GroupEditorSelection.Member id) }
                state,
            []
        | ChannelAction.ConfirmDelete, GroupEditorMode.Manage group ->
            PanelRouter.openPanel
                (PanelPage.GroupEditor(ChannelDetail.ConfirmDelete(group.group_id, group.title)))
                state,
            []
        | ChannelAction.ToggleCoordinator id, GroupEditorMode.Manage group ->
            let current =
                defaultArg
                    editor.coordinatorChange
                    (group.members |> List.tryFind _.is_coordinator |> Option.map _.session_id)

            let selected = if current = Some id then None else Some id

            update
                { editor with
                    coordinatorChange = Some selected }
                state,
            []
        | (ChannelAction.RemoveMember id | ChannelAction.ToggleMuted id), GroupEditorMode.Manage group ->
            match group.members |> List.tryFind (fun member_ -> member_.session_id = id) with
            | Some member_ ->
                let change staged =
                    match action, staged with
                    | ChannelAction.RemoveMember _, Some(GroupMemberEdit.Remove _) -> None
                    | ChannelAction.RemoveMember _, _ -> Some(GroupMemberEdit.Remove id)
                    | _, None -> Some(GroupMemberEdit.SetMuted(id, not member_.muted))
                    | _ -> None

                update
                    { editor with
                        members = Map.change id change editor.members
                        coordinatorChange =
                            if
                                action = ChannelAction.RemoveMember id
                                && editor.coordinatorChange = Some(Some id)
                            then
                                None
                            else
                                editor.coordinatorChange }
                    state,
                []
            | None -> state, []
        | _ -> state, []

    let act action (state: ClientSnapshot) =
        match action, state.panel with
        | ChannelAction.ListPresets, Some { state = PanelPage.Hub _ } ->
            let next, _ = seed state
            presetRequest GroupPresetRequest.List next
        | ChannelAction.CreateGroup, Some { state = PanelPage.Hub _ } -> seed state
        | ChannelAction.Open cid, Some { state = PanelPage.Hub _ } when
            state.groupSummaries |> List.exists (fun group -> group.group_id = cid)
            ->
            ClientChannels.openChannel cid state
        | _,
          Some({ state = PanelPage.GroupEditor(ChannelDetail.Edit editor)
                 request = None } as panel) -> actEditor action editor panel state
        | ChannelAction.Save,
          Some { state = PanelPage.GroupEditor(ChannelDetail.ConfirmDelete(cid, _))
                 request = None } -> submit (GroupRequest.Delete cid) state
        | ChannelAction.Manage cid, None ->
            match state.activeChannel with
            | Some view when view.snapshot.group_id = cid -> ClientChannels.manageGroup view state
            | _ -> state, []
        | _ -> state, []
