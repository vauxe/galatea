namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal RoomEditorPanel =
    let private dispatch frame action =
        renderDispatch frame (ClientAction.Channel action)

    let private command frame key label action =
        renderButton frame key label (fun () -> dispatch frame action)

    let private fieldView frame =
        DetailPanels.detailFieldView
            frame
            (function
            | PanelField.Detail(DetailFieldId.ChannelMember(index, ChannelMemberField.Workdir)) ->
                dispatch frame (ChannelAction.ChooseDirectory index)
            | _ -> ())
            ignore

    let private inlineFields frame (editor: RoomEditor) index =
        let command = command frame
        let fieldView = fieldView frame

        let field value =
            DetailFieldId.ChannelMember(index, value)

        let chatOnly =
            DetailForms.read frame.panel (field ChannelMemberField.ChatOnly) = "true"

        [ yield fieldView (DetailForms.text (field ChannelMemberField.Handle) "Handle")
          yield fieldView (DetailForms.multiline (field ChannelMemberField.RolePrompt) "Role / Persona prompt")
          yield fieldView (DetailForms.toggle (field ChannelMemberField.ChatOnly) "Chat only")
          yield command PanelButton.RoomProfiles "Prefill from profile" (ChannelAction.LoadProfiles index)

          match editor.profiles with
          | Some [] -> yield mutedNote frame "No profiles saved."
          | Some names ->
              yield
                  buttons
                      [ for name in names ->
                            command (PanelButton.RoomProfile name) name (ChannelAction.PrefillProfile(index, name)) ]
          | None -> ()

          if not chatOnly then
              yield fieldView (DetailForms.path (field ChannelMemberField.Workdir) "Workdir")

          yield command (PanelButton.RemoveRoomDraft index) "Remove draft" (ChannelAction.RemoveDraftMember index) ]

    let private memberAttributes chatOnly muted =
        (if chatOnly then " · chat-only" else " · coding")
        + (if muted then " · muted" else "")

    let private liveMembers frame (editor: RoomEditor) (room: RoomSnapshot) =
        let command = command frame
        let button = renderButton frame

        [ for member_ in room.members do
              let id = member_.member_id

              let removed, muted =
                  match editor.members.TryFind id with
                  | Some(RoomMemberEdit.Remove _) -> true, member_.muted
                  | Some(RoomMemberEdit.SetMuted(_, muted)) -> false, muted
                  | None -> false, member_.muted

              let label =
                  "@"
                  + member_.handle
                  + memberAttributes member_.chat_only muted
                  + (if removed then " · marked for removal" else "")

              yield command (PanelButton.RoomMemberActions id) label (ChannelAction.SelectMember id)

              if editor.selection = Some(RoomEditorSelection.Member id) then
                  yield
                      buttons
                          [ button (PanelButton.OpenMemberSession member_.session_id) "Open private chat" (fun () ->
                                renderDispatch frame (ClientAction.OpenChannelSession member_.session_id))
                            if not removed then
                                command
                                    PanelButton.MuteMember
                                    (if muted then "Unmute" else "Mute")
                                    (ChannelAction.ToggleMuted id)
                            command
                                PanelButton.RemoveMember
                                (if removed then "Undo removal" else "Remove")
                                (ChannelAction.RemoveMember id) ] ]

    let private sessionLabel (frame: PanelRenderFrame) (editor: RoomEditor) id =
        frame.state.sessions.TryFind id
        |> Option.orElseWith (fun () ->
            editor.candidates
            |> List.tryFind (fun row -> row.snapshot.session = id)
            |> Option.map _.snapshot)
        |> Option.map SessionDisplay.snapshot
        |> Option.defaultValue id

    let private editorView (frame: PanelRenderFrame) (editor: RoomEditor) =
        let baseline =
            match editor.mode with
            | RoomEditorMode.Manage room -> Some room
            | RoomEditorMode.Create -> None

        PanelContent.build {
            yield! DetailForms.channelFields baseline.IsSome |> List.map (fieldView frame)
            yield renderSectionHeader frame "Members"

            for room in Option.toList baseline do
                yield! liveMembers frame editor room

            for index in editor.drafts do
                let value field =
                    DetailForms.read frame.panel (DetailFieldId.ChannelMember(index, field))

                let handle = value ChannelMemberField.Handle
                let chatOnly = value ChannelMemberField.ChatOnly = "true"

                let expanded = editor.selection = Some(RoomEditorSelection.Inline index)

                let label =
                    (if expanded then "▾ " else "▸ ")
                    + (if handle = "" then "New agent/character" else "@" + handle)
                    + memberAttributes chatOnly false

                yield command frame (PanelButton.EditRoomMember index) label (ChannelAction.SelectInline index)

                if expanded then
                    yield! inlineFields frame editor index

            let picking = editor.selection = Some RoomEditorSelection.ExistingSessions
            let command = command frame

            let session id label =
                command (PanelButton.ExistingRoomSession id) label (ChannelAction.ToggleExisting id)

            if not picking then
                for id in editor.existing do
                    yield session id ("✓ " + sessionLabel frame editor id + " · existing session")

            yield
                buttons
                    [ if ClientChannelDetails.canAdd editor then
                          command PanelButton.NewRoomAgent "+ New agent/character" ChannelAction.Add
                      command PanelButton.AddMember "+ Existing session" (ChannelAction.PickExisting None) ]

            if picking then
                if editor.candidates.IsEmpty then
                    let label =
                        if frame.panel.request.IsSome then
                            "Loading open sessions…"
                        else
                            "No open root sessions on this page."

                    yield mutedNote frame label

                for entry in editor.candidates do
                    let id = entry.snapshot.session
                    let marker = if List.contains id editor.existing then "✓ " else "○ "
                    yield session id (marker + SessionDisplay.listed entry)

                for cursor in Option.toList editor.nextSession do
                    yield command PanelButton.RoomSessionMore "More sessions…" (ChannelAction.PickExisting(Some cursor))

            if frame.panel.request.IsNone then
                let save = if baseline.IsSome then "Save" else "Create room"

                yield
                    renderActions
                        frame
                        [ command PanelButton.Save save ChannelAction.Save
                          if baseline.IsSome then
                              command PanelButton.Delete "Delete room…" ChannelAction.ConfirmDelete ]

            yield renderMenuHint frame "Tab field · Ctrl+S save · Esc back"
        }

    let view frame =
        function
        | ChannelDetail.Edit editor -> editorView frame editor
        | ChannelDetail.Loading _ ->
            PanelContent.build {
                if frame.panel.notice.IsNone then
                    yield mutedNote frame "Loading room…"
            }
        | ChannelDetail.ConfirmDelete(_, title) ->
            PanelContent.build {
                yield
                    mutedNote
                        frame
                        ("Delete "
                         + title
                         + " and its room history? Members’ private sessions are preserved.")

                yield
                    buttons
                        [ renderButton frame PanelButton.CancelDelete "Cancel" (renderClose frame)
                          command frame PanelButton.ConfirmDelete "Delete room" ChannelAction.Save ]
            }
