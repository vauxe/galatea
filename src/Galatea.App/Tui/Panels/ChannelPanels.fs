namespace Galatea.Tui

open Galatea.Protocol

open PanelControls

module internal ChannelPanels =
    let private dispatch frame action =
        renderDispatch frame (ClientAction.Channel action)

    let private command frame key label action =
        renderButton frame (PanelButton.Detail key) label (fun () -> dispatch frame action)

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
                        yield command frame "manage" "Manage" (ChannelAction.Manage channel.channel_id)
                    yield command frame "new-group" "New group" (ChannelAction.Create ChannelKind.Group)
                    yield command frame "new-dm" "New DM" (ChannelAction.Create ChannelKind.Dm)
                    for cursor in Option.toList browser.next do
                        yield command frame "more" "Load more" (ChannelAction.ListMore cursor) ] ]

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

    let private add frame source (profiles: string list) =
        [ yield
              buttons
                  [ for candidate, label in
                        [ ChannelMemberSource.Human, "Human"
                          ChannelMemberSource.Session, "Session"
                          ChannelMemberSource.Profile, "Profile" ] do
                        let label = if source = candidate then label + " ✓" else label

                        yield
                            command
                                frame
                                ("source-" + string<ChannelMemberSource> candidate)
                                label
                                (ChannelAction.MemberSource candidate) ]

          match source with
          | ChannelMemberSource.Session ->
              let selected = DetailForms.read frame.panel "session"

              yield
                  renderList
                      frame
                      [ for session in Map.values frame.state.sessions do
                            if session.parent.IsNone && session.state <> SessionRunState.Closed then
                                let badge = if selected = session.session then " · ✓" else ""

                                session.session,
                                SessionDisplay.snapshot session + badge,
                                fun () -> chooseField frame "session" session.session ]
          | ChannelMemberSource.Profile when not profiles.IsEmpty ->
              let selected = DetailForms.read frame.panel "profile"

              yield
                  renderList
                      frame
                      [ for name in profiles do
                            let badge = if selected = name then " · ✓" else ""
                            name, name + badge, fun () -> chooseField frame "profile" name ]
          | _ -> ()

          yield!
              DetailForms.channelMemberFields source (ClientState.conversation frame.state).workdir
              |> List.map (fieldView frame)
          yield command frame "save-member" "Add member" ChannelAction.Save ]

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
            [ yield! DetailForms.channelFields None |> List.map (fieldView frame)
              for index, member_ in List.indexed members do
                  yield
                      command
                          frame
                          ("remove-draft-" + string<int> index)
                          ("Remove " + memberLabel member_)
                          (ChannelAction.RemoveDraftMember(index, member_))
              yield
                  buttons
                      [ if ClientChannelDetails.hasRoom kind members.Length then
                            yield command frame "add-member" "Add member…" ChannelAction.Add
                        yield command frame "save" "Create channel" ChannelAction.Save ] ]
        | ChannelDetail.Manage baseline ->
            let cid = baseline.channel_id

            [ for channel in frame.state.channels.TryFind cid |> Option.toList do
                  yield! DetailForms.channelFields (Some channel.snapshot) |> List.map (fieldView frame)

                  yield
                      buttons
                          [ yield command frame "save" "Save" ChannelAction.Save
                            yield command frame "open" "Open channel" (ChannelAction.Open cid)
                            if ClientChannelDetails.hasRoom channel.snapshot.kind channel.snapshot.members.Length then
                                yield command frame "add-member" "Add member…" ChannelAction.Add ]

                  for member_ in channel.snapshot.members do
                      let sid, handle = member_.actor_id, member_.handle
                      yield mutedNote frame (memberText member_)

                      yield
                          buttons
                              [ if member_.actor_kind = ChannelActorKind.Session then
                                    let label = if member_.muted then "Unmute" else "Mute"

                                    yield
                                        command frame ("mute-" + handle) label (ChannelAction.ToggleMuted(sid, handle))

                                    if ClientChannelDetails.canTrigger channel.snapshot member_ then
                                        yield
                                            command
                                                frame
                                                ("trigger-" + handle)
                                                "Trigger"
                                                (ChannelAction.TriggerMember(sid, handle))
                                yield
                                    command
                                        frame
                                        ("remove-" + handle)
                                        "Remove"
                                        (ChannelAction.RemoveMember(sid, handle)) ]

                  yield command frame "delete" "Delete channel…" (ChannelAction.ConfirmDelete cid)
              if not (frame.state.channels.ContainsKey cid) then
                  yield mutedNote frame "This channel was deleted." ]
        | ChannelDetail.Add(Some cid, _, _) when not (frame.state.channels.ContainsKey cid) ->
            [ mutedNote frame "This channel was deleted." ]
        | ChannelDetail.Add(_, source, profiles) -> add frame source profiles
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
                          [ renderButton frame (PanelButton.Detail "cancel-delete") "Cancel" (renderClose frame)
                            command frame "confirm-delete" "Delete channel" ChannelAction.Save ]
              | None -> yield mutedNote frame "This channel was deleted." ]
