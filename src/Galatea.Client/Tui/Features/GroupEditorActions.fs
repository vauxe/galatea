namespace Galatea.Tui

open Galatea.Protocol

module internal GroupEditorActions =
    open ClientRequests

    let private notice text =
        PanelRouter.notify (PanelNotice.Attention text)

    let private edit editor (panel: ClientPanel) =
        { panel with
            state = PanelPage.GroupEditor(GroupDetail.Edit editor)
        }

    let private update editor = PanelRouter.update (edit editor)

    let private seed (state: ClientSnapshot) =
        let editor = GroupEditorModel.Empty GroupEditorMode.Create

        let fields =
            [
                GroupField.Group GroupHeaderField.TargetDirectory, (ClientState.conversation state).workdir
            ]

        PanelRouter.openPanel (PanelPage.GroupEditor(GroupDetail.Edit(GroupEditorModel.seed fields editor))) state

    let private currentMembers (editor: GroupEditorModel) =
        match editor.mode with
        | GroupEditorMode.Create -> []
        | GroupEditorMode.Manage group ->
            group.members
            |> List.filter (fun member_ ->
                editor.members.TryFind member_.session_id
                <> Some(GroupMemberEdit.Remove member_.session_id))


    let private checkForm codec rules value =
        Galatea.App.Common.JsonCodec.checkValue codec value |> Result.bind rules

    let private submit operation state =
        match checkForm ProtocolCodecs.groupRequest GroupRequest.validate operation with
        | Ok request -> ClientGroups.manage request state
        | Error reason -> notice reason state

    let private save (editor: GroupEditorModel) panel (state: ClientSnapshot) =
        let additions =
            (editor.drafts
             |> List.map (fun i -> GroupForms.groupMember i panel ||> GroupPreset.withWorkdir))
            @ (editor.existing
               |> List.map (fun sid -> GroupMemberSpec.ExistingSession(sid, None, false)))

        let title, archived = GroupForms.groupValues panel

        match editor.mode with
        | GroupEditorMode.Create -> submit (GroupRequest.Create(title, additions)) state
        | GroupEditorMode.Manage group when
            title = group.title
            && archived = group.archived
            && additions.IsEmpty
            && editor.members.IsEmpty
            && editor.coordinatorChange = Change.Keep
            ->
            PanelRouter.notify (PanelNotice.Info "No changes to save.") state
        | GroupEditorMode.Manage group ->
            let changed previous value =
                if previous = value then None else Some value

            let changes =
                {
                    title = changed group.title title
                    archived = changed group.archived archived
                    clear_coordinator = editor.coordinatorChange = Change.Clear
                    additions = additions
                    members =
                        [
                            yield! Map.values editor.members
                            match editor.coordinatorChange with
                            | Change.Set sid -> yield GroupMemberEdit.SetCoordinator sid
                            | _ -> ()
                        ]
                }

            submit (GroupRequest.Edit(group.group_id, changes)) state

    let private inlineSelected index (editor: GroupEditorModel) =
        editor.selection = Some(GroupEditorSelection.Inline index)

    let private presetRequest operation state =
        match checkForm ProtocolCodecs.groupPresetRequest GroupPresetRequest.validate operation with
        | Error reason -> notice reason state
        | Ok operation ->
            let id, next = requestId state
            ClientState.sendRequest RequestContext.Default (Request.GroupPreset(id, operation)) next

    let private savePreset (editor: GroupEditorModel) panel state =
        let title, _ = GroupForms.groupValues panel

        if not editor.existing.IsEmpty then
            notice "A preset requires inline member definitions. Remove existing Session references to save." state
        else
            let members =
                editor.drafts
                |> List.map (fun index -> GroupForms.groupMember index panel |> fst)

            presetRequest
                (GroupPresetRequest.Save
                    {
                        name = (GroupForms.read panel (GroupField.Group GroupHeaderField.PresetName)).Trim()
                        title = title
                        members = members
                    })
                state

    let private actEditor action (editor: GroupEditorModel) panel state =
        match action, editor.mode with
        | GroupAction.ListPresets, _ -> presetRequest GroupPresetRequest.List state
        | GroupAction.GetPreset name, _ -> presetRequest (GroupPresetRequest.Get name) state
        | GroupAction.SavePreset, GroupEditorMode.Manage group ->
            let name =
                (GroupForms.read panel (GroupField.Group GroupHeaderField.PresetName)).Trim()

            presetRequest (GroupPresetRequest.SaveGroup(name, group.group_id)) state
        | GroupAction.SavePreset, GroupEditorMode.Create -> savePreset editor panel state
        | GroupAction.ChooseTargetDirectory, _ when editor.selectedPreset.IsSome ->
            PanelPickers.openSetting (FormField.Group(GroupField.Group GroupHeaderField.TargetDirectory)) state
        | GroupAction.UsePreset, _ ->
            match editor.selectedPreset with
            | Some preset ->
                submit
                    (GroupRequest.CreateFromPreset(
                        preset.name,
                        (GroupForms.read panel (GroupField.Group GroupHeaderField.TargetDirectory)).Trim()
                    ))
                    state
            | None -> state, []
        | GroupAction.DeletePreset, _ ->
            match editor.selectedPreset with
            | Some preset when editor.confirmPresetDelete -> presetRequest (GroupPresetRequest.Delete preset.name) state
            | Some _ ->
                update
                    { editor with
                        confirmPresetDelete = true
                    }
                    state,
                []
            | None -> state, []
        | GroupAction.Save, _ -> save editor panel state
        | GroupAction.Add, _ ->

            let index = editor.nextDraft

            let fields =
                GroupForms.groupMemberSeed index "" "" (ClientState.conversation state).workdir

            let next =
                { editor with
                    drafts = editor.drafts @ [ index ]
                    nextDraft = index + 1
                    selection = Some(GroupEditorSelection.Inline index)
                    profiles = None
                }

            update (GroupEditorModel.seed fields next) state, []
        | GroupAction.SelectInline index, _ when List.contains index editor.drafts ->
            let selection =
                if inlineSelected index editor then
                    None
                else
                    Some(GroupEditorSelection.Inline index)

            update
                { editor with
                    selection = selection
                    profiles = None
                }
                state,
            []
        | GroupAction.ChooseDirectory index, _ when inlineSelected index editor ->
            PanelPickers.openSetting (FormField.Group(GroupField.Member(index, GroupMemberField.Workdir))) state
        | GroupAction.LoadProfiles index, _ when inlineSelected index editor ->
            match editor.profiles with
            | Some _ -> update { editor with profiles = None } state, []
            | None -> ClientState.listProfiles state
        | GroupAction.PrefillProfile(index, profile), _ when
            inlineSelected index editor
            && (editor.profiles |> Option.exists (List.contains profile))
            ->
            let id, next = requestId state

            ClientState.sendRequest
                (RequestContext.GroupProfile index)
                (Request.Profile(id, ProfileRequest.Get profile))
                next
        | GroupAction.RemoveDraftMember index, _ when List.contains index editor.drafts ->
            let next =
                { editor with
                    drafts = List.filter ((<>) index) editor.drafts
                }

            let next =
                if inlineSelected index editor then
                    { next with
                        selection = None
                        profiles = None
                    }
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
        | GroupAction.PickExisting None, _ when editor.selection = Some GroupEditorSelection.ExistingSessions ->
            update { editor with selection = None } state, []
        | GroupAction.PickExisting cursor, _ when cursor.IsNone || editor.nextSession = cursor ->
            update
                { editor with
                    selection = Some GroupEditorSelection.ExistingSessions
                }
                state
            |> fun next ->
                if next.connected then
                    ClientState.requestGroupCandidates cursor next
                else
                    next, []
        | GroupAction.ToggleExisting sid, _ ->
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
        | GroupAction.SelectMember id, GroupEditorMode.Manage group when
            group.members |> List.exists (fun m -> m.session_id = id)
            ->
            update
                { editor with
                    selection = Some(GroupEditorSelection.Member id)
                }
                state,
            []
        | GroupAction.ConfirmDelete, GroupEditorMode.Manage group ->
            PanelRouter.openPanel (PanelPage.GroupEditor(GroupDetail.ConfirmDelete(group.group_id, group.title))) state,
            []
        | GroupAction.ToggleCoordinator id, GroupEditorMode.Manage group ->
            let current =
                Change.apply
                    (group.members |> List.tryFind _.is_coordinator |> Option.map _.session_id)
                    editor.coordinatorChange

            let selected = if current = Some id then Change.Clear else Change.Set id

            update
                { editor with
                    coordinatorChange = selected
                }
                state,
            []
        | (GroupAction.RemoveMember id | GroupAction.ToggleMuted id), GroupEditorMode.Manage group ->
            match group.members |> List.tryFind (fun member_ -> member_.session_id = id) with
            | Some member_ ->
                let change staged =
                    match action, staged with
                    | GroupAction.RemoveMember _, Some(GroupMemberEdit.Remove _) -> None
                    | GroupAction.RemoveMember _, _ -> Some(GroupMemberEdit.Remove id)
                    | _, None -> Some(GroupMemberEdit.SetMuted(id, not member_.muted))
                    | _ -> None

                update
                    { editor with
                        members = Map.change id change editor.members
                        coordinatorChange =
                            if action = GroupAction.RemoveMember id && editor.coordinatorChange = Change.Set id then
                                Change.Keep
                            else
                                editor.coordinatorChange
                    }
                    state,
                []
            | None -> state, []
        | _ -> state, []

    let act action (state: ClientSnapshot) =
        match action, state.panel with
        | GroupAction.ListPresets, Some { state = PanelPage.Hub _ } ->
            presetRequest GroupPresetRequest.List (seed state)
        | GroupAction.CreateGroup, Some { state = PanelPage.Hub _ } -> seed state, []
        | GroupAction.Open cid, Some { state = PanelPage.Hub _ } when
            state.groupDirectory.TryFind cid |> Option.bind _.summary |> Option.isSome
            ->
            ClientGroups.openGroup cid state
        | _,
          Some({
                   state = PanelPage.GroupEditor(GroupDetail.Edit editor)
                   request = None
               } as panel) -> actEditor action editor panel state
        | GroupAction.Save,
          Some {
                   state = PanelPage.GroupEditor(GroupDetail.ConfirmDelete(cid, _))
                   request = None
               } -> submit (GroupRequest.Delete cid) state
        | GroupAction.Manage cid, None ->
            match state.activeGroup with
            | Some view when view.snapshot.group_id = cid -> ClientGroups.manageGroup view state
            | _ -> state, []
        | _ -> state, []
