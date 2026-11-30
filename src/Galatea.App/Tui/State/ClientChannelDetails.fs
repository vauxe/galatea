namespace Galatea.Tui

open Galatea.Protocol

module internal ClientChannelDetails =
    open ClientRequests

    let private notice text state =
        ClientPanels.update (fun panel -> { panel with notice = Some text }) state, []

    let private edit editor (panel: ClientPanel) =
        { panel with
            state = PanelState.ChannelDetail(ChannelDetail.Edit editor) }

    let private update editor = ClientPanels.update (edit editor)

    let private seed template (state: ClientSnapshot) =
        let workdir = (ClientState.conversation state).workdir

        let title, mode, members =
            match template with
            | RoomTemplate.Roleplay ->
                "Roleplay Lounge",
                RoomMode.Banter,
                [ "alice", "You are Alice, a curious storyteller who builds on other characters' ideas."
                  "bob", "You are Bob, a dry-witted skeptic who asks playful questions." ]
            | RoomTemplate.Roundtable ->
                "Tech Roundtable",
                RoomMode.Mention,
                [ "architect", "Propose practical designs grounded in the current codebase."
                  "reviewer", "Review proposals for correctness and surface concrete risks." ]
            | RoomTemplate.Blank -> "", RoomMode.Mention, []

        let indexed = List.indexed members

        let editor =
            { RoomEditor.Empty RoomEditorMode.Create with
                drafts = List.map fst indexed
                nextDraft = members.Length }

        let fields =
            [ DetailFieldId.Channel ChannelField.Title, title
              DetailFieldId.Channel ChannelField.Mode, mode.key ]
            @ (indexed
               |> List.collect (fun (index, (handle, role)) ->
                   DetailForms.roomMemberSeed index handle role (mode = RoomMode.Banter) workdir))

        ClientPanels.openPanel (PanelState.ChannelDetail(ChannelDetail.Edit editor)) state
        |> ClientPanels.update (DetailForms.seedValues fields),
        []

    let private currentMembers (editor: RoomEditor) =
        match editor.mode with
        | RoomEditorMode.Create -> []
        | RoomEditorMode.Manage room ->
            room.members
            |> List.filter (fun member_ ->
                editor.members.TryFind member_.member_id
                <> Some(RoomMemberEdit.Remove member_.member_id))

    let canAdd editor =
        (currentMembers editor).Length + editor.drafts.Length + editor.existing.Length < RoomLimits.maximumMembers

    let private submit operation state =
        match RoomRequest.validate operation with
        | Ok request -> ClientChannels.manage request state
        | Error reason -> notice reason state

    let private save (editor: RoomEditor) panel (state: ClientSnapshot) =
        let additions =
            (editor.drafts |> List.map (fun i -> DetailForms.roomMember i panel))
            @ (editor.existing
               |> List.map (fun sid -> RoomMemberSpec.ExistingSession(sid, None)))

        match DetailForms.channelValues panel with
        | Error reason -> notice reason state
        | Ok(title, mode, archived) ->
            match editor.mode with
            | RoomEditorMode.Create -> submit (RoomRequest.Create(title, mode, additions)) state
            | RoomEditorMode.Manage room when
                (title, mode, archived) = (room.title, room.mode, room.archived)
                && additions.IsEmpty
                && editor.members.IsEmpty
                ->
                state, []
            | RoomEditorMode.Manage room ->
                let changed previous value =
                    if previous = value then None else Some value

                let changes =
                    { title = changed room.title title
                      mode = changed room.mode mode
                      archived = changed room.archived archived
                      additions = additions
                      members = editor.members |> Map.values |> Seq.toList }

                submit (RoomRequest.Edit(room.room_id, changes)) state

    let private candidates cursor state =
        let id, next = requestId state

        let query =
            { SessionsQuery.empty with
                cursor = cursor }

        ClientState.sendRequest (RequestContext.RoomCandidates cursor.IsSome) (Request.Sessions(id, query)) next

    let private inlineSelected index (editor: RoomEditor) =
        editor.selection = Some(RoomEditorSelection.Inline index)

    let private actEditor action (editor: RoomEditor) panel state =
        match action, editor.mode with
        | ChannelAction.Save, _ -> save editor panel state
        | ChannelAction.Add, _ when canAdd editor ->
            let chatOnly =
                DetailForms.read panel (DetailFieldId.Channel ChannelField.Mode) = "banter"

            let index = editor.nextDraft

            let fields =
                DetailForms.roomMemberSeed index "" "" chatOnly (ClientState.conversation state).workdir

            let next =
                { editor with
                    drafts = editor.drafts @ [ index ]
                    nextDraft = index + 1
                    selection = Some(RoomEditorSelection.Inline index)
                    profiles = None }

            ClientPanels.update (edit next >> DetailForms.mergeValues fields) state, []
        | ChannelAction.SelectInline index, _ when List.contains index editor.drafts ->
            let selection =
                if inlineSelected index editor then
                    None
                else
                    Some(RoomEditorSelection.Inline index)

            update
                { editor with
                    selection = selection
                    profiles = None }
                state,
            []
        | ChannelAction.ChooseDirectory index, _ when inlineSelected index editor ->
            ClientPathPicker.openSetting
                (PanelField.Detail(DetailFieldId.ChannelMember(index, ChannelMemberField.Workdir)))
                state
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
                (RequestContext.RoomProfile index)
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
                    panel.editors
                    |> Map.filter (fun field _ ->
                        match field with
                        | PanelField.Detail(DetailFieldId.ChannelMember(id, _)) -> id <> index
                        | _ -> true)

                edit next { panel with editors = editors }

            ClientPanels.update removeFields state, []
        | ChannelAction.PickExisting None, _ when editor.selection = Some RoomEditorSelection.ExistingSessions ->
            update { editor with selection = None } state, []
        | ChannelAction.PickExisting cursor, _ when cursor.IsNone || editor.nextSession = cursor ->
            update
                { editor with
                    selection = Some RoomEditorSelection.ExistingSessions }
                state
            |> candidates cursor
        | ChannelAction.ToggleExisting sid, _ ->
            let memberExists =
                currentMembers editor |> List.exists (fun member_ -> member_.session_id = sid)

            let existing =
                if List.contains sid editor.existing then
                    List.filter ((<>) sid) editor.existing
                elif
                    not memberExists
                    && canAdd editor
                    && (editor.candidates |> List.exists (fun entry -> entry.snapshot.session = sid))
                then
                    editor.existing @ [ sid ]
                else
                    editor.existing

            update { editor with existing = existing } state, []
        | ChannelAction.SelectMember id, RoomEditorMode.Manage room when
            room.members |> List.exists (fun m -> m.member_id = id)
            ->
            update
                { editor with
                    selection = Some(RoomEditorSelection.Member id) }
                state,
            []
        | ChannelAction.ConfirmDelete, RoomEditorMode.Manage room ->
            ClientPanels.openPanel
                (PanelState.ChannelDetail(ChannelDetail.ConfirmDelete(room.room_id, room.title)))
                state,
            []
        | (ChannelAction.RemoveMember id | ChannelAction.ToggleMuted id), RoomEditorMode.Manage room ->
            match room.members |> List.tryFind (fun member_ -> member_.member_id = id) with
            | Some member_ ->
                let change staged =
                    match action, staged with
                    | ChannelAction.RemoveMember _, Some(RoomMemberEdit.Remove _) -> None
                    | ChannelAction.RemoveMember _, _ -> Some(RoomMemberEdit.Remove id)
                    | _, None -> Some(RoomMemberEdit.SetMuted(id, not member_.muted))
                    | _ -> None

                update
                    { editor with
                        members = Map.change id change editor.members }
                    state,
                []
            | None -> state, []
        | _ -> state, []

    let act action (state: ClientSnapshot) =
        match action, state.panel with
        | ChannelAction.CreateTemplate template, Some { state = PanelState.Workspace _ } -> seed template state
        | ChannelAction.Open cid, Some { state = PanelState.Workspace _ } when
            state.roomSummaries |> List.exists (fun room -> room.room_id = cid)
            ->
            ClientChannels.openChannel cid state
        | _,
          Some({ state = PanelState.ChannelDetail(ChannelDetail.Edit editor)
                 request = None } as panel) -> actEditor action editor panel state
        | ChannelAction.Save,
          Some { state = PanelState.ChannelDetail(ChannelDetail.ConfirmDelete(cid, _))
                 request = None } -> submit (RoomRequest.Delete cid) state
        | ChannelAction.Manage cid, None ->
            match state.activeChannel with
            | Some view when view.snapshot.room_id = cid -> ClientChannels.manageRoom view state
            | _ -> state, []
        | _ -> state, []
