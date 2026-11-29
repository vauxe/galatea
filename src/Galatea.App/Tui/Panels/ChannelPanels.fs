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

        let ready = frame.panel.request.IsNone

        let manage cid () =
            dispatch frame (ChannelAction.Manage cid)

        let more cursor () =
            dispatch frame (ChannelAction.ListMore cursor)

        let controls =
            renderActions
                frame
                [ yield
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
                  if ready then
                      for channel in
                          Option.toList (
                              selectedListItem
                                  frame
                                  PanelListSlot.Main
                                  (fun (channel: ChannelSnapshot) -> channel.channel_id)
                                  channels
                          ) do
                          yield renderButton frame PanelButton.ManageChannel "Manage" (manage channel.channel_id)

                      for cursor in Option.toList browser.next do
                          yield renderButton frame PanelButton.MoreResults "More" (more cursor) ]

        let listFrame =
            { frame with
                height =
                    max
                        1
                        (frame.height
                         - (controls.footer |> List.sumBy (fun value -> UiMeasure.height value frame.width))) }

        PanelContent.build {

            yield
                renderList
                    listFrame
                    [ for channel in channels do
                          let suffix = if channel.archived then " · archived" else ""

                          channel.channel_id,
                          channel.title + " · " + ClientChannelDetails.modeText channel + suffix,
                          fun () -> dispatch frame (ChannelAction.Open channel.channel_id) ]
                |> Ui.bind (fun bindings ->
                    bindListFilter frame PanelField.ChannelFilter bindings

                    if ready then
                        bindings.Bind(
                            "M",
                            fun () ->
                                bindings.SelectedListIndex()
                                |> Option.bind (fun index -> List.tryItem index channels)
                                |> Option.iter (fun channel -> manage channel.channel_id ())
                        )

                        for cursor in Option.toList browser.next do
                            bindings.Bind("L", more cursor)

                    bindings.Bind("G", fun () -> dispatch frame (ChannelAction.Create ChannelKind.Group))
                    bindings.Bind("D", fun () -> dispatch frame (ChannelAction.Create ChannelKind.Dm)))

            yield controls

            yield
                renderMenuHint
                    frame
                    ("↑↓ select · Enter open · m manage · g group · d DM · / filter"
                     + (if ready && browser.next.IsSome then " · l more" else ""))
        }

    let private fieldView frame =
        DetailPanels.detailFieldView frame (fun _ -> dispatch frame ChannelAction.ChooseDirectory) (fun () ->
            dispatch frame ChannelAction.Save)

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
            let indexed = List.indexed members

            let controls (index, member_) =
                [ if
                      kind = ChannelKind.Group
                      && (coordinator = Some index
                          || (ClientChannelDetails.draftHandle frame.state member_).IsSome)
                  then
                      yield "C", PanelButton.Coordinator, "Coord", ChannelAction.ToggleDraftCoordinator(index, member_)
                  yield "X", PanelButton.RemoveMember, "Remove", ChannelAction.RemoveDraftMember(index, member_) ]

            let canAdd = ClientChannelDetails.hasRoom kind members.Length

            let selected =
                selectedListItem frame PanelListSlot.Main (fst >> string<int>) indexed

            PanelContent.build {

                yield! DetailForms.channelFields false |> List.map (fieldView frame)

                yield
                    renderList
                        frame
                        [ for index, member_ in indexed ->
                              string<int> index,
                              memberLabel member_ + (if coordinator = Some index then " · [coord]" else ""),
                              ignore ]
                    |> Ui.bind (fun bindings ->
                        for key in [ "C"; "X" ] do
                            bindings.Bind(
                                key,
                                fun () ->
                                    bindings.SelectedListIndex()
                                    |> Option.bind (fun index -> List.tryItem index indexed)
                                    |> Option.iter (fun member_ ->
                                        for chord, _, _, action in controls member_ do
                                            if chord = key then
                                                dispatch frame action)
                            )

                        if canAdd then
                            bindings.Bind("A", fun () -> dispatch frame ChannelAction.Add))

                yield
                    renderActions
                        frame
                        [ if frame.panel.request.IsNone then
                              for member_ in Option.toList selected do
                                  for _, control, label, action in controls member_ do
                                      yield command frame control label action

                              if canAdd then
                                  yield command frame PanelButton.AddMember "Add member…" ChannelAction.Add

                              yield command frame PanelButton.Save "Create channel" ChannelAction.Save ]

                yield renderMenuHint frame "↑↓ member · c coord · x remove · a add · Ctrl+S create"
            }
        | ChannelDetail.Manage baseline ->
            let cid = baseline.channel_id

            PanelContent.build {

                match frame.state.channels.TryFind cid with
                | Some channel ->
                    let snapshot = channel.snapshot
                    let ready = frame.panel.request.IsNone
                    let canAdd = ClientChannelDetails.hasRoom snapshot.kind snapshot.members.Length

                    let controls (member_: ChannelMember) =
                        let target = member_.actor_id, member_.handle

                        [ if ClientChannelDetails.canSetCoordinator snapshot member_ then
                              yield "C", PanelButton.Coordinator, "Coord", ChannelAction.ToggleCoordinator target
                          if ClientChannelDetails.canMute snapshot member_ then
                              yield
                                  "M",
                                  PanelButton.MuteMember,
                                  (if member_.muted then "Unmute" else "Mute"),
                                  ChannelAction.ToggleMuted target
                          if ClientChannelDetails.canTrigger snapshot member_ then
                              yield "T", PanelButton.TriggerMember, "Trigger", ChannelAction.TriggerMember target
                          if ClientChannelDetails.canRemove snapshot member_ then
                              yield "X", PanelButton.RemoveMember, "Remove", ChannelAction.RemoveMember target ]

                    let bar =
                        renderActions
                            frame
                            [ for member_ in
                                  Option.toList (
                                      selectedListItem
                                          frame
                                          PanelListSlot.Main
                                          (fun (member_: ChannelMember) -> member_.handle)
                                          snapshot.members
                                  ) do
                                  if
                                      member_.actor_kind = ChannelActorKind.Session
                                      && (frame.state.activeChannel
                                          |> Option.exists (fun view -> view.snapshot.channel_id = cid))
                                  then
                                      yield
                                          renderButton
                                              frame
                                              (PanelButton.OpenMemberSession member_.actor_id)
                                              "Open Session"
                                              (fun () ->
                                                  renderDispatch
                                                      frame
                                                      (ClientAction.OpenChannelSession member_.actor_id))

                                  if ready then
                                      for _, control, label, action in controls member_ do
                                          yield command frame control label action
                              if ready then
                                  yield command frame PanelButton.Save "Save" ChannelAction.Save
                                  yield command frame PanelButton.OpenChannel "Open channel" (ChannelAction.Open cid)

                                  if canAdd then
                                      yield command frame PanelButton.AddMember "Add member…" ChannelAction.Add

                                  yield
                                      command
                                          frame
                                          PanelButton.Delete
                                          "Delete channel…"
                                          (ChannelAction.ConfirmDelete cid) ]

                    let memberFrame =
                        { frame with
                            height =
                                max
                                    7
                                    (frame.height
                                     - (bar.footer |> List.sumBy (fun value -> UiMeasure.height value frame.width))
                                     + 3) }

                    yield
                        renderList
                            memberFrame
                            [ for member_ in snapshot.members -> member_.handle, memberText snapshot member_, ignore ]
                        |> Ui.bind (fun bindings ->
                            if ready then
                                for key in [ "C"; "M"; "T"; "X" ] do
                                    bindings.Bind(
                                        key,
                                        fun () ->
                                            bindings.SelectedListIndex()
                                            |> Option.bind (fun index -> List.tryItem index snapshot.members)
                                            |> Option.iter (fun member_ ->
                                                for chord, _, _, action in controls member_ do
                                                    if chord = key then
                                                        dispatch frame action)
                                    )

                                if canAdd then
                                    bindings.Bind("A", fun () -> dispatch frame ChannelAction.Add))

                    yield! DetailForms.channelFields true |> List.map (fieldView frame)
                    yield bar
                | None -> yield mutedNote frame "This channel was deleted."

                yield renderMenuHint frame "↑↓ member · c coord · m mute · t trigger · x remove · a add · Ctrl+S save"
            }
        | ChannelDetail.Add(Some cid, _) when not (frame.state.channels.ContainsKey cid) ->
            PanelContent.elements [ mutedNote frame "This channel was deleted." ]
        | ChannelDetail.Add(_, source) -> add frame source |> PanelContent.elements
        | ChannelDetail.ConfirmDelete cid ->
            PanelContent.build {
                match frame.state.channels.TryFind cid with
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
                | None -> yield mutedNote frame "This channel was deleted."
            }
