namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

module internal RoomEditor =
    let private dispatch frame action =
        renderDispatch frame (ClientAction.Channel action)

    let private command frame key label action =
        renderButton frame key label (fun () -> dispatch frame action)

    let private fieldView frame (field: FieldSpec<RoomField>) =
        let key = FormField.Room field.id

        let browse =
            function
            | FormField.Room(RoomField.Member(index, ChannelMemberField.Workdir)) ->
                dispatch frame (ChannelAction.ChooseDirectory index)
            | _ -> ()

        FormWidgets.fieldView
            false
            frame
            browse
            { key = key
              value = RoomForms.read frame.panel field.id
              placeholder = ""
              accept = ignore
              choose = fun _ value -> renderChangePage frame (PanelAction.SetFieldText(key, value)) }
            field

    let private inlineFields frame (editor: RoomEditorModel) index =
        let command = command frame
        let fieldView = fieldView frame

        let field value = RoomField.Member(index, value)

        let chatOnly =
            RoomForms.read frame.panel (field ChannelMemberField.ChatOnly) = "true"

        [ yield fieldView (DetailForms.text (field ChannelMemberField.Handle) "Handle")
          yield fieldView (DetailForms.multiline (field ChannelMemberField.RolePrompt) "Role / Persona prompt")
          yield fieldView (DetailForms.toggle (field ChannelMemberField.ChatOnly) "Chat only")
          yield command "room-profiles" "Prefill from profile" (ChannelAction.LoadProfiles index)

          match editor.profiles with
          | Some [] -> yield mutedNote frame "No profiles saved."
          | Some names ->
              yield
                  buttons
                      [ for name in names ->
                            command (("room-profile:" + name)) name (ChannelAction.PrefillProfile(index, name)) ]
          | None -> ()

          if not chatOnly then
              yield fieldView (DetailForms.path (field ChannelMemberField.Workdir) "Workdir")

          yield
              command
                  (("remove-room-draft:" + string<int> index))
                  "Remove draft"
                  (ChannelAction.RemoveDraftMember index) ]

    let private memberAttributes chatOnly muted =
        (if chatOnly then " · chat-only" else " · coding")
        + (if muted then " · muted" else "")

    let private liveMembers frame (editor: RoomEditorModel) (room: RoomSnapshot) =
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

              yield command (("room-member-actions:" + id)) label (ChannelAction.SelectMember id)

              if editor.selection = Some(RoomEditorSelection.Member id) then
                  yield
                      buttons
                          [ button (("detail:open-member-session:" + member_.session_id)) "Open private chat" (fun () ->
                                renderDispatch frame (ClientAction.OpenChannelSession member_.session_id))
                            if not removed then
                                command
                                    "member-mute"
                                    (if muted then "Unmute" else "Mute")
                                    (ChannelAction.ToggleMuted id)
                            command
                                "member-remove"
                                (if removed then "Undo removal" else "Remove")
                                (ChannelAction.RemoveMember id) ] ]

    let private sessionLabel (frame: PanelRenderFrame) (editor: RoomEditorModel) id =
        frame.state.sessions.TryFind id
        |> Option.orElseWith (fun () ->
            editor.candidates
            |> List.tryFind (fun row -> row.snapshot.session = id)
            |> Option.map _.snapshot)
        |> Option.map SessionDisplay.snapshot
        |> Option.defaultValue id

    let private editorView (frame: PanelRenderFrame) (editor: RoomEditorModel) =
        let baseline =
            match editor.mode with
            | RoomEditorMode.Manage room -> Some room
            | RoomEditorMode.Create -> None

        PanelContent.build {
            yield! RoomForms.channelFields baseline.IsSome |> List.map (fieldView frame)
            yield renderSectionHeader frame "Members"

            for room in Option.toList baseline do
                yield! liveMembers frame editor room

            for index in editor.drafts do
                let value field =
                    RoomForms.read frame.panel (RoomField.Member(index, field))

                let handle = value ChannelMemberField.Handle
                let chatOnly = value ChannelMemberField.ChatOnly = "true"

                let expanded = editor.selection = Some(RoomEditorSelection.Inline index)

                let label =
                    (if expanded then "▾ " else "▸ ")
                    + (if handle = "" then "New agent/character" else "@" + handle)
                    + memberAttributes chatOnly false

                yield command frame (("edit-room-member:" + string<int> index)) label (ChannelAction.SelectInline index)

                if expanded then
                    yield! inlineFields frame editor index

            let picking = editor.selection = Some RoomEditorSelection.ExistingSessions
            let command = command frame

            let session id label =
                command (("room-session:" + id)) label (ChannelAction.ToggleExisting id)

            if not picking then
                for id in editor.existing do
                    yield session id ("✓ " + sessionLabel frame editor id + " · existing session")

            yield
                buttons
                    [ if RoomEditorActions.canAdd editor then
                          command "new-room-agent" "+ New agent/character" ChannelAction.Add
                      command "detail:add-member" "+ Existing session" (ChannelAction.PickExisting None) ]

            if picking then
                if not frame.state.connected then
                    yield
                        Ui.spans
                            Wrap
                            [ [ Ui.span "Reconnect to load sessions." (TerminalTheme.foreground frame.palette.Attention) ] ]
                elif editor.candidates.IsEmpty then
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
                    yield command "room-session-more" "More sessions…" (ChannelAction.PickExisting(Some cursor))

            if frame.panel.request.IsNone then
                let save = if baseline.IsSome then "Save" else "Create room"

                yield
                    renderActions
                        frame
                        [ command "detail:save" save ChannelAction.Save
                          if baseline.IsSome then
                              command "detail:delete" "Delete room…" ChannelAction.ConfirmDelete ]

                yield renderMenuHint frame "Tab field · Ctrl+S save · Esc back"
        }

    let view frame =
        function
        | ChannelDetail.Edit _ when
            frame.panel.request
            |> Option.bind frame.state.pending.TryFind
            |> Option.exists (fun pending ->
                match pending.request with
                | Request.Room(_, (RoomRequest.Create _ | RoomRequest.Edit _)) -> true
                | _ -> false)
            ->
            PanelContent.build { yield mutedNote frame "Saving room…" }
        | ChannelDetail.ConfirmDelete _ when frame.panel.request.IsSome ->
            PanelContent.build { yield mutedNote frame "Deleting room…" }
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
                        [ renderButton frame "detail:cancel-delete" "Cancel" (renderClose frame)
                          command frame "detail:confirm-delete" "Delete room" ChannelAction.Save ]
            }

    let presentation frame detail =
        let title =
            match detail with
            | ChannelDetail.Edit { mode = RoomEditorMode.Create } -> "New room"
            | ChannelDetail.Edit _ -> "Manage room"
            | ChannelDetail.Loading _ -> "Open room"
            | ChannelDetail.ConfirmDelete _ -> "Delete room"

        let shortcuts bindings =
            match detail with
            | ChannelDetail.Edit _ -> TerminalKeys.bind bindings "Ctrl+S" (fun () -> dispatch frame ChannelAction.Save)
            | _ -> ()

        view frame detail
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.Title(title, "")) "" shortcuts
