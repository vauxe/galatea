namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal ChannelPanels =
    let private dispatch frame action =
        renderDispatch frame (ClientAction.Channel action)

    let private command frame key label action =
        renderButton frame key label (fun () -> dispatch frame action)

    let browser (frame: PanelRenderFrame) (browser: ChannelBrowser) =
        let channels =
            browser.ids
            |> List.choose (fun id -> frame.state.channels.TryFind id |> Option.map _.snapshot)
            |> ClientState.filteredChannels frame.panel

        [ yield
              renderList
                  frame
                  [ for channel in channels do
                        let suffix = if channel.archived then " · archived" else ""

                        channel.channel_id,
                        channel.title + " · " + ClientChannelDetails.modeText channel + suffix,
                        fun () -> dispatch frame (ChannelAction.Open channel.channel_id) ]
              |> Ui.bind (fun bindings ->
                  bindListFilter frame PanelField.ChannelFilter bindings

                  bindings.Bind(
                      "M",
                      fun () ->
                          bindings.SelectedListIndex()
                          |> Option.bind (fun index -> List.tryItem index channels)
                          |> Option.iter (fun channel -> dispatch frame (ChannelAction.Manage channel.channel_id))
                  )

                  bindings.Bind("G", fun () -> dispatch frame (ChannelAction.Create ChannelKind.Group))
                  bindings.Bind("D", fun () -> dispatch frame (ChannelAction.Create ChannelKind.Dm))

                  for cursor in Option.toList browser.next do
                      bindings.Bind("L", fun () -> dispatch frame (ChannelAction.ListMore cursor)))
          yield
              buttons
                  [ command
                        frame
                        (PanelButton.NewChannel ChannelKind.Group)
                        "New group"
                        (ChannelAction.Create ChannelKind.Group)
                    command frame (PanelButton.NewChannel ChannelKind.Dm) "New DM" (ChannelAction.Create ChannelKind.Dm) ]
          yield
              renderMenuHint
                  frame
                  ("↑↓ select · Enter open · m manage · g group · d DM · / filter · Esc close"
                   + (if browser.next.IsSome then " · l more" else "")) ]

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

    let memberText snapshot (member_: ChannelMember) =
        "@"
        + member_.handle
        + (member_.state
           |> Option.map (fun state -> " · " + state.key)
           |> Option.defaultValue "")
        + (if ClientChannelDetails.isCoordinator snapshot member_ then
               " · [coord]"
           else
               "")
        + (if member_.muted then " · muted" else "")
        + (if member_.question.IsSome then " · !" else "")

    let detail (frame: PanelRenderFrame) detail =
        match detail with
        | ChannelDetail.Create(kind, members, coordinator) ->
            [ yield! DetailForms.channelFields false |> List.map (fieldView frame)
              yield
                  renderList
                      frame
                      [ for index, member_ in List.indexed members ->
                            string<int> index,
                            memberLabel member_ + (if coordinator = Some index then " · [coord]" else ""),
                            ignore ]
                  |> Ui.bind (fun bindings ->
                      let selected action () =
                          bindings.SelectedListIndex()
                          |> Option.bind (fun index ->
                              List.tryItem index members |> Option.map (fun member_ -> index, member_))
                          |> Option.iter (action >> dispatch frame)

                      bindings.Bind("C", selected ChannelAction.ToggleDraftCoordinator)
                      bindings.Bind("X", selected ChannelAction.RemoveDraftMember)

                      if ClientChannelDetails.hasRoom kind members.Length then
                          bindings.Bind("A", fun () -> dispatch frame ChannelAction.Add))
              yield
                  buttons
                      [ if ClientChannelDetails.hasRoom kind members.Length then
                            yield command frame PanelButton.AddMember "Add member…" ChannelAction.Add
                        yield command frame PanelButton.Save "Create channel" ChannelAction.Save ]
                  |> Ui.key (frame.panel.name.key + ":actions")
              yield renderMenuHint frame "↑↓ member · c coord · x remove · a add · Ctrl+S create · Esc back" ]
        | ChannelDetail.Manage baseline ->
            let cid = baseline.channel_id

            [ match frame.state.channels.TryFind cid with
              | Some channel ->
                  yield
                      renderList
                          frame
                          [ for member_ in channel.snapshot.members ->
                                member_.handle, memberText channel.snapshot member_, ignore ]
                      |> Ui.bind (fun bindings ->
                          let selected action () =
                              bindings.SelectedListIndex()
                              |> Option.bind (fun index -> List.tryItem index channel.snapshot.members)
                              |> Option.iter (fun member_ ->
                                  dispatch frame (action (member_.actor_id, member_.handle)))

                          bindings.Bind("C", selected ChannelAction.ToggleCoordinator)
                          bindings.Bind("M", selected ChannelAction.ToggleMuted)
                          bindings.Bind("T", selected ChannelAction.TriggerMember)
                          bindings.Bind("X", selected ChannelAction.RemoveMember)

                          if ClientChannelDetails.hasRoom channel.snapshot.kind channel.snapshot.members.Length then
                              bindings.Bind("A", fun () -> dispatch frame ChannelAction.Add))

                  yield
                      Ui.vertical
                          [ yield! DetailForms.channelFields true |> List.map (fieldView frame)
                            yield
                                buttons
                                    [ yield command frame PanelButton.Save "Save" ChannelAction.Save
                                      yield
                                          command frame PanelButton.OpenChannel "Open channel" (ChannelAction.Open cid)
                                      if
                                          ClientChannelDetails.hasRoom
                                              channel.snapshot.kind
                                              channel.snapshot.members.Length
                                      then
                                          yield command frame PanelButton.AddMember "Add member…" ChannelAction.Add
                                      yield
                                          command
                                              frame
                                              PanelButton.Delete
                                              "Delete channel…"
                                              (ChannelAction.ConfirmDelete cid) ] ]
                      |> Ui.key (frame.panel.name.key + ":actions")
              | None -> yield mutedNote frame "This channel was deleted."
              yield
                  renderMenuHint
                      frame
                      "↑↓ member · c coord · m mute · t trigger · x remove · a add · Ctrl+S save · Esc back" ]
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
