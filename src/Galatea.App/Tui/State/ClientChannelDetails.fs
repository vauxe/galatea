namespace Galatea.Tui

open Galatea.Protocol

module internal ClientChannelDetails =
    open ClientRequests

    let private notice text state =
        ClientPanels.update (fun panel -> { panel with notice = Some text }) state, []

    let hasRoom kind count =
        count < (if kind = ChannelKind.Dm then
                     2
                 else
                     ChannelLimits.maximumMembers)

    let canTrigger (snapshot: ChannelSnapshot) (member_: ChannelMember) =
        not snapshot.archived
        && (snapshot.kind <> ChannelKind.Dm || snapshot.members.Length = 2)
        && member_.actor_kind = ChannelActorKind.Session
        && not member_.muted
        && member_.state <> Some SessionRunState.Closed

    let modeText (channel: ChannelSnapshot) =
        match channel.kind, channel.coordinator with
        | ChannelKind.Group, Some handle -> "group · coordinator @" + handle
        | ChannelKind.Group, None -> "group · peer"
        | ChannelKind.Dm, _ -> channel.kind.key

    let isCoordinator (snapshot: ChannelSnapshot) (member_: ChannelMember) =
        snapshot.coordinator
        |> Option.exists (fun handle ->
            System.String.Equals(handle, member_.handle, System.StringComparison.OrdinalIgnoreCase))

    let canSetCoordinator (snapshot: ChannelSnapshot) (member_: ChannelMember) =
        snapshot.kind = ChannelKind.Group
        && member_.actor_kind = ChannelActorKind.Session
        && (isCoordinator snapshot member_
            || (not member_.muted && member_.state <> Some SessionRunState.Closed))

    let canMute snapshot (member_: ChannelMember) =
        member_.actor_kind = ChannelActorKind.Session
        && not (isCoordinator snapshot member_)

    let canRemove snapshot member_ = not (isCoordinator snapshot member_)

    let draftHandle (state: ClientSnapshot) =
        function
        | ChannelMemberSpec.Human _ -> None
        | ChannelMemberSpec.Profile(profile, _, handle, _, _, _) -> Some(defaultArg handle profile)
        | ChannelMemberSpec.Session(sid, handle) ->
            state.sessions.TryFind sid
            |> Option.filter (fun session -> session.parent.IsNone && session.state <> SessionRunState.Closed)
            |> Option.map (fun session ->
                defaultArg handle (CollaborationChecks.sessionHandle session.profile (Some session.selector) sid))

    let private openDetail detail fields state =
        ClientPanels.openPanel (PanelState.ChannelDetail detail) state
        |> ClientPanels.update (DetailForms.seedValues fields)

    let private add cid (state: ClientSnapshot) =
        openDetail
            (ChannelDetail.Add(cid, ChannelAddSource.Human))
            (DetailForms.channelMemberSeed ChannelMemberSource.Human (ClientState.conversation state).workdir)
            state

    let private addDraftMember spec (state: ClientSnapshot) =
        let next = ClientPanels.pop state

        ClientPanels.update
            (fun panel ->
                match panel.state with
                | PanelState.ChannelDetail(ChannelDetail.Create(kind, members, coordinator)) when
                    hasRoom kind members.Length
                    ->
                    { panel with
                        state = PanelState.ChannelDetail(ChannelDetail.Create(kind, members @ [ spec ], coordinator)) }
                | _ -> panel)
            next,
        []

    let private save detail panel state =
        match detail with
        | ChannelDetail.Create(kind, members, coordinator) ->
            let selected =
                coordinator
                |> Option.bind (fun index -> List.tryItem index members |> Option.bind (draftHandle state))

            let defaultTtl = ChannelLimits.initialTtl coordinator.IsSome

            match DetailForms.channelValues (Some defaultTtl) panel with
            | Error reason -> notice reason state
            | Ok _ when kind = ChannelKind.Dm && members.Length <> 2 -> notice "A DM requires two members." state
            | Ok _ when coordinator.IsSome && selected.IsNone -> notice "Choose an open Session as coordinator." state
            | Ok(title, ttl, _) ->
                ClientChannels.manage (ChannelRequest.Create(kind, title, ttl, members, selected)) state
        | ChannelDetail.Manage baseline when not (state.channels.ContainsKey baseline.channel_id) ->
            notice "This channel was deleted." state
        | ChannelDetail.Manage baseline ->
            match DetailForms.channelValues None panel with
            | Error reason -> notice reason state
            | Ok(title, ttl, archived) ->
                let changed prior value =
                    if prior = value then None else Some value

                let title = changed baseline.title title
                let ttl = changed baseline.ttl_budget ttl
                let archived = changed baseline.archived archived

                if title.IsNone && ttl.IsNone && archived.IsNone then
                    state, []
                else
                    ClientChannels.manage (ChannelRequest.Update(baseline.channel_id, title, ttl, archived, None)) state
        | ChannelDetail.Add(Some cid, source) ->
            match state.channels.TryFind cid with
            | None -> notice "This channel was deleted." state
            | Some channel when not (hasRoom channel.snapshot.kind channel.snapshot.members.Length) ->
                notice "This channel is full." state
            | Some _ ->
                match DetailForms.channelMember source.kind panel state.sessions with
                | Error reason -> notice reason state
                | Ok spec -> ClientChannels.manage (ChannelRequest.AddMember(cid, spec)) state
        | ChannelDetail.Add(None, source) ->
            match DetailForms.channelMember source.kind panel state.sessions with
            | Error reason -> notice reason state
            | Ok spec -> addDraftMember spec state
        | ChannelDetail.ConfirmDelete cid ->
            if state.channels.ContainsKey cid then
                ClientChannels.manage (ChannelRequest.Delete cid) state
            else
                ClientChannels.closeDeletedDetail cid state, []

    let private withMember cid sid handle (state: ClientSnapshot) action =
        let request =
            state.channels.TryFind cid
            |> Option.bind (fun view ->
                view.snapshot.members
                |> List.tryFind (fun member_ -> member_.actor_id = sid && member_.handle = handle)
                |> Option.bind (action view.snapshot))

        match request with
        | Some request -> ClientChannels.manage request state
        | None -> state, []

    let private manage cid (state: ClientSnapshot) =
        match state.channels.TryFind cid with
        | Some view ->
            openDetail (ChannelDetail.Manage view.snapshot) (DetailForms.channelSeed (Some view.snapshot)) state
            |> ClientChannels.manage (ChannelRequest.Get cid)
        | None -> state, []

    let act action (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelState.Channels browser } as panel) ->
            match action with
            | ChannelAction.Create kind ->
                openDetail (ChannelDetail.Create(kind, [], None)) (DetailForms.channelSeed None) state, []
            | _ when panel.request.IsSome -> state, []
            | ChannelAction.ListMore cursor when browser.next = Some cursor -> ClientChannels.list (Some cursor) state
            | ChannelAction.Open cid when List.contains cid browser.ids -> ClientChannels.openChannel cid state
            | ChannelAction.Manage cid when List.contains cid browser.ids -> manage cid state
            | _ -> state, []
        | Some({ state = PanelState.ChannelDetail detail
                 request = None } as panel) ->
            match action, detail with
            | ChannelAction.Save, _ -> save detail panel state
            | ChannelAction.Open cid, ChannelDetail.Manage current when cid = current.channel_id ->
                ClientChannels.openChannel cid state
            | ChannelAction.Add, ChannelDetail.Create(kind, members, _) when hasRoom kind members.Length ->
                add None state, []
            | ChannelAction.Add, ChannelDetail.Manage baseline ->
                let cid = baseline.channel_id

                match state.channels.TryFind cid with
                | Some view when hasRoom view.snapshot.kind view.snapshot.members.Length -> add (Some cid) state, []
                | Some _ -> notice "This channel is full." state
                | None -> notice "This channel was deleted." state
            | ChannelAction.RemoveDraftMember(index, expected), ChannelDetail.Create(kind, members, coordinator) when
                List.tryItem index members = Some expected
                ->
                let coordinator =
                    coordinator
                    |> Option.bind (fun current ->
                        if current = index then
                            None
                        else
                            Some(if current > index then current - 1 else current))

                ClientPanels.update
                    (fun panel ->
                        { panel with
                            state =
                                PanelState.ChannelDetail(
                                    ChannelDetail.Create(kind, List.removeAt index members, coordinator)
                                ) })
                    state,
                []
            | ChannelAction.ToggleDraftCoordinator(index, expected),
              ChannelDetail.Create(ChannelKind.Group, members, coordinator) when
                List.tryItem index members = Some expected
                && (coordinator = Some index || (draftHandle state expected).IsSome)
                ->
                let next = if coordinator = Some index then None else Some index

                ClientPanels.update
                    (fun panel ->
                        { panel with
                            state = PanelState.ChannelDetail(ChannelDetail.Create(ChannelKind.Group, members, next)) })
                    state,
                []
            | ChannelAction.MemberSource source, ChannelDetail.Add(cid, current) when source <> current.kind ->
                let fields =
                    DetailForms.channelMemberSeed source (ClientState.conversation state).workdir

                let handleField = DetailFieldId.ChannelMember ChannelMemberField.Handle
                let handle = DetailForms.read panel handleField

                let addSource =
                    match source with
                    | ChannelMemberSource.Human -> ChannelAddSource.Human
                    | ChannelMemberSource.Session -> ChannelAddSource.Session
                    | ChannelMemberSource.Profile -> ChannelAddSource.Profile []

                let next =
                    ClientPanels.update
                        (fun panel ->
                            { panel with
                                state = PanelState.ChannelDetail(ChannelDetail.Add(cid, addSource))
                                notice = None }
                            |> DetailForms.seedValues fields)
                        state
                    |> ClientPanelUpdate.update
                        PanelOwner.Active
                        (PanelAction.SetFieldText(PanelField.Detail handleField, handle))

                if source = ChannelMemberSource.Profile then
                    ClientState.listProfiles next
                else
                    next, []
            | ChannelAction.ChooseDirectory, ChannelDetail.Add(_, ChannelAddSource.Profile _) ->
                ClientPathPicker.openSetting
                    (PanelField.Detail(DetailFieldId.ChannelMember ChannelMemberField.Workdir))
                    state
            | ChannelAction.ConfirmDelete cid, ChannelDetail.Manage current when
                cid = current.channel_id && state.channels.ContainsKey cid
                ->
                openDetail (ChannelDetail.ConfirmDelete cid) [] state, []
            | ChannelAction.ToggleCoordinator(sid, handle), ChannelDetail.Manage baseline ->
                let cid = baseline.channel_id

                withMember cid sid handle state (fun snapshot m ->
                    if canSetCoordinator snapshot m then
                        let next = if isCoordinator snapshot m then None else Some handle
                        Some(ChannelRequest.Update(cid, None, None, None, Some next))
                    else
                        None)
            | ChannelAction.RemoveMember(sid, handle), ChannelDetail.Manage baseline ->
                withMember baseline.channel_id sid handle state (fun snapshot m ->
                    if canRemove snapshot m then
                        Some(ChannelRequest.RemoveMember(baseline.channel_id, handle))
                    else
                        None)
            | ChannelAction.ToggleMuted(sid, handle), ChannelDetail.Manage baseline ->
                let cid = baseline.channel_id

                withMember cid sid handle state (fun snapshot m ->
                    if canMute snapshot m then
                        Some(ChannelRequest.SetMuted(cid, handle, not m.muted))
                    else
                        None)
            | ChannelAction.TriggerMember(sid, handle), ChannelDetail.Manage baseline ->
                let cid = baseline.channel_id

                withMember cid sid handle state (fun snapshot m ->
                    if canTrigger snapshot m then
                        Some(ChannelRequest.Trigger(cid, handle))
                    else
                        None)
            | _ -> state, []
        | _ ->
            match action, state.activeChannel with
            | ChannelAction.Manage cid, Some view when view.snapshot.channel_id = cid -> manage cid state
            | _ -> state, []
