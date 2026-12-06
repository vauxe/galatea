namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

module internal GroupEditor =
    let private dispatch frame action =
        renderDispatch frame (ClientAction.Group action)

    let private command frame key label action =
        renderButton frame key label (fun () -> dispatch frame action)

    let private fieldView frame (field: FieldSpec<GroupField>) =
        let key = FormField.Group field.id

        let browse =
            function
            | FormField.Group(GroupField.Group GroupHeaderField.TargetDirectory) ->
                dispatch frame GroupAction.ChooseTargetDirectory
            | FormField.Group(GroupField.Member(index, GroupMemberField.Workdir)) ->
                dispatch frame (GroupAction.ChooseDirectory index)
            | _ -> ()

        FormWidgets.fieldView
            false
            frame
            browse
            {
                key = key
                value = GroupForms.read frame.panel field.id
                placeholder = ""
                accept = ignore
                choose = fun _ value -> renderChangePage frame (PanelAction.SetFieldText(key, value))
            }
            field

    let private inlineFields frame (editor: GroupEditorModel) index =
        let command = command frame
        let fieldView = fieldView frame

        let field value = GroupField.Member(index, value)

        let chatOnly =
            GroupForms.read frame.panel (field GroupMemberField.Workspace) = "none"

        [
            yield fieldView (DetailForms.text (field GroupMemberField.Handle) "Handle")
            yield fieldView (DetailForms.multiline (field GroupMemberField.RolePrompt) "Role / Persona prompt")
            yield fieldView (DetailForms.toggle (field GroupMemberField.Coordinator) "Coordinator")
            yield
                fieldView (
                    DetailForms.choice
                        (field GroupMemberField.Workspace)
                        "Workspace"
                        [
                            "none", "None"
                            "dir_ro", "Directory (read-only)"
                            "dir_rw", "Directory (read/write)"
                            "worktree", "Managed worktree"
                        ]
                )
            yield fieldView (DetailForms.text (field GroupMemberField.Profile) "Profile")
            yield fieldView (DetailForms.text (field GroupMemberField.Provider) "Provider")
            yield fieldView (DetailForms.text (field GroupMemberField.Model) "Model")
            yield fieldView (DetailForms.text (field GroupMemberField.Effort) "Reasoning effort")
            yield command "group-profiles" "Prefill from profile" (GroupAction.LoadProfiles index)

            match editor.profiles with
            | Some [] -> yield mutedNote frame "No profiles saved."
            | Some names ->
                yield
                    buttons
                        [
                            for name in names ->
                                command (("group-profile:" + name)) name (GroupAction.PrefillProfile(index, name))
                        ]
            | None -> ()

            if not chatOnly then
                yield fieldView (DetailForms.path (field GroupMemberField.Workdir) "Workdir")

            yield
                command
                    (("remove-group-draft:" + string<int> index))
                    "Remove draft"
                    (GroupAction.RemoveDraftMember index)
        ]


    let private liveMembers frame (editor: GroupEditorModel) (managing: GroupManagement) =
        let group = managing.snapshot
        let command = command frame
        let button = renderButton frame

        [
            for member_ in group.members do
                let id = member_.session_id

                let removed, muted =
                    match managing.memberEdits.TryFind id with
                    | Some(GroupMemberEdit.Remove _) -> true, member_.muted
                    | Some(GroupMemberEdit.SetMuted(_, muted)) -> false, muted
                    | _ -> false, member_.muted

                let coordinator =
                    Change.apply
                        (group.members |> List.tryFind _.is_coordinator |> Option.map _.session_id)
                        managing.coordinatorChange
                        =
                        Some id

                let label =
                    "@"
                    + member_.handle
                    + GroupForms.memberLabel coordinator member_.workspace
                    + (if muted then " · muted" else "")
                    + (if removed then " · marked for removal" else "")

                yield command (("group-member-actions:" + id)) label (GroupAction.SelectMember id)

                if editor.selection = Some(GroupEditorSelection.Member id) then
                    yield
                        buttons
                            [
                                button
                                    (("detail:open-member-session:" + member_.session_id))
                                    "Inspect Session"
                                    (fun () -> renderDispatch frame (ClientAction.OpenGroupSession member_.session_id))
                                if not removed then
                                    command
                                        "member-coordinator"
                                        (if coordinator then
                                             "Clear coordinator"
                                         else
                                             "Make coordinator")
                                        (GroupAction.ToggleCoordinator id)

                                    command
                                        "member-mute"
                                        (if muted then "Unmute" else "Mute")
                                        (GroupAction.ToggleMuted id)
                                command
                                    "member-remove"
                                    (if removed then "Undo removal" else "Remove")
                                    (GroupAction.RemoveMember id)
                            ]
        ]

    let private sessionLabel (frame: PanelRenderFrame) (editor: GroupEditorModel) id =
        frame.state.sessions.detail id
        |> Option.map SessionSummary.ofDetail
        |> Option.orElseWith (fun () ->
            editor.candidates.Entries
            |> List.tryFind (fun row -> row.snapshot.session = id)
            |> Option.map _.snapshot)
        |> Option.map (fun s -> SessionDisplay.name s.title s.preview)
        |> Option.defaultValue id

    let private editorView (frame: PanelRenderFrame) (editor: GroupEditorModel) =
        let baseline =
            match editor.mode with
            | GroupEditorMode.Manage group -> Some group
            | GroupEditorMode.Create _ -> None

        PanelContent.build {
            yield! GroupForms.groupFields baseline.IsSome |> List.map (fieldView frame)
            yield renderSectionHeader frame "Members"

            for group in Option.toList baseline do
                yield! liveMembers frame editor group

            for index in editor.drafts do
                let value field =
                    GroupForms.read frame.panel (GroupField.Member(index, field))

                let handle = value GroupMemberField.Handle
                let memberSpec, _ = GroupForms.groupMember index frame.panel

                let expanded = editor.selection = Some(GroupEditorSelection.Inline index)

                let label =
                    (if expanded then "▾ " else "▸ ")
                    + (if handle = "" then "New agent/character" else "@" + handle)
                    + GroupForms.memberLabel memberSpec.is_coordinator memberSpec.workspace

                yield command frame (("edit-group-member:" + string<int> index)) label (GroupAction.SelectInline index)

                if expanded then
                    yield! inlineFields frame editor index

            let picking = editor.selection = Some GroupEditorSelection.ExistingSessions
            let command = command frame

            let session id label =
                command (("group-session:" + id)) label (GroupAction.ToggleExisting id)

            if not picking then
                for id in editor.existing do
                    yield session id ("✓ " + sessionLabel frame editor id + " · existing session")

            yield
                buttons
                    [
                        command "new-group-agent" "+ New agent/character" GroupAction.Add
                        command "detail:add-member" "+ Existing session" (GroupAction.PickExisting None)
                    ]

            if picking then
                if not frame.state.connected then
                    yield
                        Ui.spans
                            Wrap
                            [
                                [
                                    Ui.span
                                        "Reconnect to load sessions."
                                        (TerminalTheme.foreground frame.palette.Attention)
                                ]
                            ]
                elif editor.candidates.Entries.IsEmpty then
                    let label =
                        if frame.panel.request.IsSome then
                            "Loading open sessions…"
                        else
                            "No open root sessions on this page."

                    yield mutedNote frame label

                for entry in editor.candidates.Entries do
                    let id = entry.snapshot.session
                    let marker = if List.contains id editor.existing then "✓ " else "○ "
                    yield session id (marker + SessionDisplay.listed entry)

                for cursor in Option.toList editor.candidates.Next do
                    yield command "group-session-more" "More sessions…" (GroupAction.PickExisting(Some cursor))

            yield renderSectionHeader frame "Group presets"
            yield fieldView frame (DetailForms.text (GroupField.Group GroupHeaderField.PresetName) "Preset name")

            match editor.mode with
            | GroupEditorMode.Manage _ ->
                yield command "preset-save" "Save current Group as preset" GroupAction.SavePreset
            | GroupEditorMode.Create creation ->
                yield
                    buttons
                        [
                            command "preset-save" "Save as preset" GroupAction.SavePreset
                            command "preset-list" "Load presets" GroupAction.ListPresets
                        ]

                match creation.presets with
                | Some [] -> yield mutedNote frame "No saved presets."
                | Some names ->
                    yield
                        buttons
                            [
                                for name in names -> command ("preset:" + name) name (GroupAction.GetPreset name)
                            ]
                | None -> ()

                for preset in Option.toList creation.selectedPreset do
                    yield mutedNote frame preset.title

                    for member_ in preset.members do
                        yield
                            mutedNote
                                frame
                                ("@"
                                 + member_.handle
                                 + GroupForms.memberLabel member_.is_coordinator member_.workspace)

                    yield
                        fieldView
                            frame
                            (DetailForms.path (GroupField.Group GroupHeaderField.TargetDirectory) "Target directory")

                    yield
                        buttons
                            [
                                command "preset-use" "Create from preset" GroupAction.UsePreset
                                command
                                    "preset-delete"
                                    (if creation.confirmPresetDelete then
                                         "Confirm deletion"
                                     else
                                         "Delete preset…")
                                    GroupAction.DeletePreset
                            ]

            if frame.panel.request.IsNone then
                let save = if baseline.IsSome then "Save" else "Create group"

                yield
                    renderActions
                        frame
                        [
                            command "detail:save" save GroupAction.Save
                            if baseline.IsSome then
                                command "detail:delete" "Delete group…" GroupAction.ConfirmDelete
                        ]

                yield renderMenuHint frame "Tab field · Ctrl+S save · Esc back"
        }

    let view frame =
        function
        | GroupDetail.Edit _ when
            frame.panel.request
            |> Option.bind frame.state.pending.TryFind
            |> Option.exists (fun pending ->
                match pending.request with
                | Request.Group(_, (GroupRequest.Create _ | GroupRequest.CreateFromPreset _ | GroupRequest.Edit _)) ->
                    true
                | _ -> false)
            ->
            PanelContent.build { yield mutedNote frame "Saving group…" }
        | GroupDetail.ConfirmDelete _ when frame.panel.request.IsSome ->
            PanelContent.build { yield mutedNote frame "Deleting group…" }
        | GroupDetail.Edit editor -> editorView frame editor
        | GroupDetail.Loading _ ->
            PanelContent.build {
                if frame.panel.notice.IsNone then
                    yield mutedNote frame "Loading group…"
            }
        | GroupDetail.ConfirmDelete(id, title) ->
            let active =
                frame.state.groupView id
                |> Option.map (fun group ->
                    group.snapshot.members
                    |> List.filter (fun m ->
                        m.state <> Some SessionRunState.Closed
                        && (match frame.state.sessions.detail m.session_id with
                            | Some s ->
                                s.state <> SessionRunState.Closed
                                && (match s.workspace with
                                    | WorkspaceSnapshot.Worktree(_,
                                                                 _,
                                                                 _,
                                                                 _,
                                                                 SnapshotWorktreeState.Active,
                                                                 _,
                                                                 SnapshotAccess.ReadWrite) -> true
                                    | _ -> false)
                            | None -> m.workspace = GroupWorkspace.Worktree && m.worktree_id.IsSome))
                    |> List.length)
                |> Option.defaultValue 0

            let warning =
                if active = 0 then
                    ""
                else
                    $" {active} member session(s) have active worktrees and will remain open after deleting the group."

            PanelContent.build {
                yield
                    mutedNote
                        frame
                        ("Delete "
                         + title
                         + " and its group history? Members’ private sessions are preserved."
                         + warning)

                yield
                    buttons
                        [
                            renderButton frame "detail:cancel-delete" "Cancel" (renderClose frame)
                            command frame "detail:confirm-delete" "Delete group" GroupAction.Save
                        ]
            }

    let presentation frame detail =
        let title =
            match detail with
            | GroupDetail.Edit { mode = GroupEditorMode.Create _ } -> "New group"
            | GroupDetail.Edit _ -> "Manage group"
            | GroupDetail.Loading _ -> "Open group"
            | GroupDetail.ConfirmDelete _ -> "Delete group"

        let shortcuts bindings =
            match detail with
            | GroupDetail.Edit _ -> TerminalKeys.bind bindings "Ctrl+S" (fun () -> dispatch frame GroupAction.Save)
            | _ -> ()

        view frame detail
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.Title(title, "")) "" shortcuts
