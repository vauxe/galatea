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
                | PanelState.ChannelDetail(ChannelDetail.Create(kind, members)) when hasRoom kind members.Length ->
                    { panel with
                        state = PanelState.ChannelDetail(ChannelDetail.Create(kind, members @ [ spec ])) }
                | _ -> panel)
            next,
        []

    let private save detail panel state =
        match detail with
        | ChannelDetail.Create(kind, members) ->
            match DetailForms.channelValues panel with
            | Error reason -> notice reason state
            | Ok _ when kind = ChannelKind.Dm && members.Length <> 2 -> notice "A DM requires two members." state
            | Ok(title, ttl, _) -> ClientChannels.manage (ChannelRequest.Create(kind, title, ttl, members)) state
        | ChannelDetail.Manage baseline when not (state.channels.ContainsKey baseline.channel_id) ->
            notice "This channel was deleted." state
        | ChannelDetail.Manage baseline ->
            match DetailForms.channelValues panel with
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
                    ClientChannels.manage (ChannelRequest.Update(baseline.channel_id, title, ttl, archived)) state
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

    let act action (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelState.Channels browser
                 request = None } ->
            match action with
            | ChannelAction.ListMore cursor when browser.next = Some cursor -> ClientChannels.list (Some cursor) state
            | ChannelAction.Open cid when List.contains cid browser.ids -> ClientChannels.openChannel cid state
            | ChannelAction.Manage cid when List.contains cid browser.ids ->
                match state.channels.TryFind cid with
                | Some view ->
                    openDetail (ChannelDetail.Manage view.snapshot) (DetailForms.channelSeed (Some view.snapshot)) state
                    |> ClientChannels.manage (ChannelRequest.Get cid)
                | None -> state, []
            | ChannelAction.Create kind ->
                openDetail (ChannelDetail.Create(kind, [])) (DetailForms.channelSeed None) state, []
            | _ -> state, []
        | Some({ state = PanelState.ChannelDetail detail
                 request = None } as panel) ->
            match action, detail with
            | ChannelAction.Save, _ -> save detail panel state
            | ChannelAction.Open cid, ChannelDetail.Manage current when cid = current.channel_id ->
                ClientChannels.openChannel cid state
            | ChannelAction.Add, ChannelDetail.Create(kind, members) when hasRoom kind members.Length ->
                add None state, []
            | ChannelAction.Add, ChannelDetail.Manage baseline ->
                let cid = baseline.channel_id

                match state.channels.TryFind cid with
                | Some view when hasRoom view.snapshot.kind view.snapshot.members.Length -> add (Some cid) state, []
                | Some _ -> notice "This channel is full." state
                | None -> notice "This channel was deleted." state
            | ChannelAction.RemoveDraftMember(index, expected), ChannelDetail.Create(kind, members) when
                List.tryItem index members = Some expected
                ->
                ClientPanels.update
                    (fun panel ->
                        { panel with
                            state = PanelState.ChannelDetail(ChannelDetail.Create(kind, List.removeAt index members)) })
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
            | ChannelAction.RemoveMember(sid, handle), ChannelDetail.Manage baseline ->
                withMember baseline.channel_id sid handle state (fun _ _ ->
                    Some(ChannelRequest.RemoveMember(baseline.channel_id, handle)))
            | ChannelAction.ToggleMuted(sid, handle), ChannelDetail.Manage baseline ->
                let cid = baseline.channel_id

                withMember cid sid handle state (fun _ m ->
                    if m.actor_kind = ChannelActorKind.Session then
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
        | _ -> state, []
