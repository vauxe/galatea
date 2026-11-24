namespace Galatea.Tui

open Galatea.Protocol

open PanelControls

module internal ChannelPanels =
    let private dispatch frame action =
        renderDispatch frame (ClientAction.Channel action)

    let private command frame key label action =
        renderButton frame key label (fun () -> dispatch frame action)

    let browser (frame: PanelRenderFrame) (browser: ChannelBrowser) =
        let key =
            { panel = PanelKind.Channels
              slot = PanelListSlot.Main }

        let channels =
            browser.ids
            |> List.choose (fun id -> frame.state.channels.TryFind id |> Option.map _.snapshot)

        let selected =
            frame.panel.listSelections.TryFind key
            |> Option.bind (fun id -> channels |> List.tryFind (fun channel -> channel.channel_id = id))
            |> Option.orElseWith (fun () -> List.tryHead channels)

        [ yield
              renderList
                  frame
                  [ for channel in channels do
                        let suffix = if channel.archived then " · archived" else ""

                        channel.channel_id,
                        channel.title + " · " + channel.kind.key + suffix,
                        fun () -> dispatch frame (ChannelAction.Open channel.channel_id) ]
          yield
              buttons
                  [ for channel in Option.toList selected do
                        yield command frame PanelButton.ManageChannel "Manage" (ChannelAction.Manage channel.channel_id)
                    yield
                        command
                            frame
                            (PanelButton.NewChannel ChannelKind.Group)
                            "New group"
                            (ChannelAction.Create ChannelKind.Group)
                    yield
                        command
                            frame
                            (PanelButton.NewChannel ChannelKind.Dm)
                            "New DM"
                            (ChannelAction.Create ChannelKind.Dm)
                    for cursor in Option.toList browser.next do
                        yield command frame PanelButton.MoreChannels "Load more" (ChannelAction.ListMore cursor) ] ]

    let private fieldView frame =
        DetailPanels.fieldView frame (fun _ -> dispatch frame ChannelAction.ChooseDirectory)

    let private memberLabel =
        function
        | ChannelMemberSpec.Human handle -> "@" + handle + " · Human"
        | ChannelMemberSpec.Session(sid, handle) -> defaultArg (Option.map ((+) "@") handle) sid + " · Session"
        | ChannelMemberSpec.Profile(profile, _, handle, _, _, _) ->
            defaultArg (Option.map ((+) "@") handle) profile + " · Profile"

    let private chooseField frame name value =
        renderChangePage frame (PanelAction.SetFieldText(PanelField.Detail name, value))

    let private add frame (source: ChannelAddSource) =
        [ yield
              buttons
                  [ for candidate, label in
                        [ ChannelMemberSource.Human, "Human"
                          ChannelMemberSource.Session, "Session"
                          ChannelMemberSource.Profile, "Profile" ] do
                        let label = if source.kind = candidate then label + " ✓" else label

                        yield
                            command
                                frame
                                (PanelButton.MemberSource candidate)
                                label
                                (ChannelAction.MemberSource candidate) ]

          match source with
          | ChannelAddSource.Session ->
              let selected =
                  DetailForms.read frame.panel (DetailFieldId.ChannelMember ChannelMemberField.Session)

              yield
                  renderList
                      frame
                      [ for session in Map.values frame.state.sessions do
                            if session.parent.IsNone && session.state <> SessionRunState.Closed then
                                let badge = if selected = session.session then " · ✓" else ""

                                session.session,
                                SessionDisplay.snapshot session + badge,
                                fun () ->
                                    chooseField
                                        frame
                                        (DetailFieldId.ChannelMember ChannelMemberField.Session)
                                        session.session ]
          | ChannelAddSource.Profile profiles when not profiles.IsEmpty ->
              let selected =
                  DetailForms.read frame.panel (DetailFieldId.ChannelMember ChannelMemberField.Profile)

              yield
                  renderList
                      frame
                      [ for name in profiles do
                            let badge = if selected = name then " · ✓" else ""

                            name,
                            name + badge,
                            fun () -> chooseField frame (DetailFieldId.ChannelMember ChannelMemberField.Profile) name ]
          | _ -> ()

          yield! DetailForms.channelMemberFields source.kind |> List.map (fieldView frame)
          yield command frame PanelButton.SaveMember "Add member" ChannelAction.Save ]

    let memberText (member_: ChannelMember) =
        "@"
        + member_.handle
        + (member_.state
           |> Option.map (fun state -> " · " + state.key)
           |> Option.defaultValue "")
        + (if member_.muted then " · muted" else "")
        + (if member_.question.IsSome then " · !" else "")

    let detail (frame: PanelRenderFrame) detail =
        match detail with
        | ChannelDetail.Create(kind, members) ->
            [ yield! DetailForms.channelFields false |> List.map (fieldView frame)
              for index, member_ in List.indexed members do
                  yield
                      command
                          frame
                          (PanelButton.RemoveDraftMember index)
                          ("Remove " + memberLabel member_)
                          (ChannelAction.RemoveDraftMember(index, member_))
              yield
                  buttons
                      [ if ClientChannelDetails.hasRoom kind members.Length then
                            yield command frame PanelButton.AddMember "Add member…" ChannelAction.Add
                        yield command frame PanelButton.Save "Create channel" ChannelAction.Save ] ]
        | ChannelDetail.Manage baseline ->
            let cid = baseline.channel_id

            [ for channel in frame.state.channels.TryFind cid |> Option.toList do
                  yield! DetailForms.channelFields true |> List.map (fieldView frame)

                  yield
                      buttons
                          [ yield command frame PanelButton.Save "Save" ChannelAction.Save
                            yield command frame PanelButton.OpenChannel "Open channel" (ChannelAction.Open cid)
                            if ClientChannelDetails.hasRoom channel.snapshot.kind channel.snapshot.members.Length then
                                yield command frame PanelButton.AddMember "Add member…" ChannelAction.Add ]

                  for member_ in channel.snapshot.members do
                      let sid, handle = member_.actor_id, member_.handle
                      yield mutedNote frame (memberText member_)

                      yield
                          buttons
                              [ if member_.actor_kind = ChannelActorKind.Session then
                                    let label = if member_.muted then "Unmute" else "Mute"

                                    yield
                                        command
                                            frame
                                            (PanelButton.MemberOp(ChannelMemberOperation.Mute, handle))
                                            label
                                            (ChannelAction.ToggleMuted(sid, handle))

                                    if ClientChannelDetails.canTrigger channel.snapshot member_ then
                                        yield
                                            command
                                                frame
                                                (PanelButton.MemberOp(ChannelMemberOperation.Trigger, handle))
                                                "Trigger"
                                                (ChannelAction.TriggerMember(sid, handle))
                                yield
                                    command
                                        frame
                                        (PanelButton.MemberOp(ChannelMemberOperation.Remove, handle))
                                        "Remove"
                                        (ChannelAction.RemoveMember(sid, handle)) ]

                  yield command frame PanelButton.Delete "Delete channel…" (ChannelAction.ConfirmDelete cid)
              if not (frame.state.channels.ContainsKey cid) then
                  yield mutedNote frame "This channel was deleted." ]
        | ChannelDetail.Add(Some cid, _) when not (frame.state.channels.ContainsKey cid) ->
            [ mutedNote frame "This channel was deleted." ]
        | ChannelDetail.Add(_, source) -> add frame source
        | ChannelDetail.ConfirmDelete cid ->
            [ match frame.state.channels.TryFind cid with
              | Some channel ->
                  yield
                      mutedNote
                          frame
                          ("Delete "
                           + channel.snapshot.title
                           + " and its channel history? Members’ private Sessions are preserved.")

                  yield
                      buttons
                          [ renderButton frame PanelButton.CancelDelete "Cancel" (renderClose frame)
                            command frame PanelButton.ConfirmDelete "Delete channel" ChannelAction.Save ]
              | None -> yield mutedNote frame "This channel was deleted." ]
