namespace Galatea.Tui

open Galatea.Protocol
open Galatea.App.Common.ResultWorkflow

module internal GroupEditorActions =
    open ClientRequests

    let private edit editor (panel: ClientPanel) =
        { panel with
            state = PanelPage.GroupEditor(GroupDetail.Edit editor)
        }

    let private update editor = PanelRouter.update (edit editor)

    let private seed (state: ClientSnapshot) =
        let editor = GroupEditorModel.Empty(GroupEditorMode.Create GroupCreation.Empty)

        let fields =
            [
                GroupField.Group GroupHeaderField.TargetDirectory,
                ((ClientState.conversation state).Workdir(state.sessions))
            ]

        PanelRouter.openPanel (PanelPage.GroupEditor(GroupDetail.Edit(GroupEditorModel.seed fields editor))) state

    let private currentMembers (editor: GroupEditorModel) =
        match editor.mode with
        | GroupEditorMode.Create _ -> []
        | GroupEditorMode.Manage managing ->
            managing.snapshot.members
            |> List.filter (fun member_ ->
                managing.memberEdits.TryFind member_.session_id
                <> Some(GroupMemberEdit.Remove member_.session_id))


    let private checkForm codec rules value =
        Galatea.App.Common.JsonCodec.checkValue codec value |> Result.bind rules

    let private submit operation state =
        match checkForm ProtocolCodecs.groupRequest GroupRequest.validate operation with
        | Ok request -> ClientGroups.manage request state
        | Error reason -> PanelRouter.attention reason state

    let private save (editor: GroupEditorModel) panel (state: ClientSnapshot) =
        match traverse (fun i -> GroupForms.groupMember i panel ||> GroupPreset.withWorkdir) editor.drafts with
        | Error reason -> PanelRouter.attention reason state
        | Ok drafts ->
            let additions =
                drafts
                @ (editor.existing
                   |> List.map (fun sid -> GroupMemberSpec.ExistingSession(sid, None, false)))

            let title, archived = GroupForms.groupValues panel

            match editor.mode with
            | GroupEditorMode.Create _ -> submit (GroupRequest.Create(title, additions)) state
            | GroupEditorMode.Manage managing when
                title = managing.snapshot.title
                && archived = managing.snapshot.archived
                && additions.IsEmpty
                && managing.memberEdits.IsEmpty
                && managing.coordinatorChange = Change.Keep
                ->
                PanelRouter.notify (PanelNotice.Info "No changes to save.") state
            | GroupEditorMode.Manage managing ->
                let group = managing.snapshot

                let changed previous value =
                    if previous = value then None else Some value

                let changes =
                    {
                        title = changed group.title title
                        archived = changed group.archived archived
                        coordinator =
                            match managing.coordinatorChange with
                            | Change.Keep -> GroupCoordinatorChange.Keep
                            | Change.Clear -> GroupCoordinatorChange.Clear
                            | Change.Set id -> GroupCoordinatorChange.Set id
                        additions = additions
                        members = Map.values managing.memberEdits |> Seq.toList
                    }

                submit (GroupRequest.Edit(group.group_id, changes)) state

    let private inlineSelected index (editor: GroupEditorModel) =
        editor.selection = Some(GroupEditorSelection.Inline index)

    let private presetRequest operation state =
        match checkForm ProtocolCodecs.groupPresetRequest GroupPresetRequest.validate operation with
        | Error reason -> PanelRouter.attention reason state
        | Ok operation ->
            let id, next = requestId state
            ClientState.sendPanelRequest RequestContext.Default (Request.GroupPreset(id, operation)) next

    let private namedPreset make name state =
        match ProfileName.tryCreate name with
        | Ok name -> presetRequest (make name) state
        | Error reason -> PanelRouter.attention ("Preset name " + reason) state

    let private savePreset (editor: GroupEditorModel) panel state =
        let title, _ = GroupForms.groupValues panel

        if not editor.existing.IsEmpty then
            PanelRouter.attention
                "A preset requires inline member definitions. Remove existing Session references to save."
                state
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
        | GroupAction.ListPresets, GroupEditorMode.Create _ -> presetRequest GroupPresetRequest.List state
        | GroupAction.GetPreset name, GroupEditorMode.Create _ -> namedPreset GroupPresetRequest.Get name state
        | GroupAction.SavePreset, GroupEditorMode.Manage managing ->
            let name =
                (GroupForms.read panel (GroupField.Group GroupHeaderField.PresetName)).Trim()

            namedPreset (fun name -> GroupPresetRequest.SaveGroup(name, managing.snapshot.group_id)) name state
        | GroupAction.SavePreset, GroupEditorMode.Create _ -> savePreset editor panel state
        | GroupAction.ChooseTargetDirectory, GroupEditorMode.Create creation when creation.selectedPreset.IsSome ->
            PanelPickers.openSetting (FormField.Group(GroupField.Group GroupHeaderField.TargetDirectory)) state
        | GroupAction.UsePreset, GroupEditorMode.Create creation ->
            match creation.selectedPreset with
            | Some preset ->
                let path =
                    (GroupForms.read panel (GroupField.Group GroupHeaderField.TargetDirectory)).Trim()

                match AbsolutePath.tryCreate path with
                | Ok workdir -> submit (GroupRequest.CreateFromPreset(ProfileName.create preset.name, workdir)) state
                | Error reason -> PanelRouter.attention ("Working directory " + reason) state
            | None -> state, []
        | GroupAction.DeletePreset, GroupEditorMode.Create creation ->
            match creation.selectedPreset with
            | Some preset when creation.confirmPresetDelete -> namedPreset GroupPresetRequest.Delete preset.name state
            | Some _ ->
                update
                    { editor with
                        mode =
                            GroupEditorMode.Create
                                { creation with
                                    confirmPresetDelete = true
                                }
                    }
                    state,
                []
            | None -> state, []
        | GroupAction.Save, _ -> save editor panel state
        | GroupAction.Add, _ ->

            let index = editor.nextDraft

            let fields =
                GroupForms.groupMemberSeed index "" "" ((ClientState.conversation state).Workdir(state.sessions))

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

            ClientState.sendPanelRequest
                (RequestContext.GroupProfile index)
                (Request.Profile(id, ProfileRequest.Get(ProfileName.create profile)))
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
        | GroupAction.PickExisting cursor, _ when cursor.IsNone || editor.candidates.Next = cursor ->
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
                    && (editor.candidates.Entries
                        |> List.exists (fun entry -> entry.snapshot.session = sid))
                then
                    editor.existing @ [ sid ]
                else
                    editor.existing

            update { editor with existing = existing } state, []
        | GroupAction.SelectMember id, GroupEditorMode.Manage managing when
            managing.snapshot.members |> List.exists (fun m -> m.session_id = id)
            ->
            update
                { editor with
                    selection = Some(GroupEditorSelection.Member id)
                }
                state,
            []
        | GroupAction.ConfirmDelete, GroupEditorMode.Manage managing ->
            let group = managing.snapshot

            PanelRouter.openPanel (PanelPage.GroupEditor(GroupDetail.ConfirmDelete(group.group_id, group.title))) state,
            []
        | GroupAction.ToggleCoordinator id, GroupEditorMode.Manage managing ->
            let current =
                Change.apply
                    (managing.snapshot.members
                     |> List.tryFind _.is_coordinator
                     |> Option.map _.session_id)
                    managing.coordinatorChange

            let selected = if current = Some id then Change.Clear else Change.Set id

            update
                { editor with
                    mode =
                        GroupEditorMode.Manage
                            { managing with
                                coordinatorChange = selected
                            }
                }
                state,
            []
        | (GroupAction.RemoveMember id | GroupAction.ToggleMuted id), GroupEditorMode.Manage managing ->
            match
                managing.snapshot.members
                |> List.tryFind (fun member_ -> member_.session_id = id)
            with
            | Some member_ ->
                let change staged =
                    match action, staged with
                    | GroupAction.RemoveMember _, Some(GroupMemberEdit.Remove _) -> None
                    | GroupAction.RemoveMember _, _ -> Some(GroupMemberEdit.Remove id)
                    | _, None -> Some(GroupMemberEdit.SetMuted(id, not member_.muted))
                    | _ -> None

                update
                    { editor with
                        mode =
                            GroupEditorMode.Manage
                                { managing with
                                    memberEdits = Map.change id change managing.memberEdits
                                    coordinatorChange =
                                        if
                                            action = GroupAction.RemoveMember id
                                            && managing.coordinatorChange = Change.Set id
                                        then
                                            Change.Keep
                                        else
                                            managing.coordinatorChange
                                }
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
               } as panel) when (PanelRouter.activeRequest state panel).IsNone -> actEditor action editor panel state
        | GroupAction.Save,
          Some({
                   state = PanelPage.GroupEditor(GroupDetail.ConfirmDelete(cid, _))
               } as panel) when (PanelRouter.activeRequest state panel).IsNone -> submit (GroupRequest.Delete cid) state
        | GroupAction.Manage cid, None ->
            match state.activeGroup with
            | Some view when view.snapshot.group_id = cid -> ClientGroups.manageGroup view state
            | _ -> state, []
        | _ -> state, []
