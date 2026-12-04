namespace Galatea.Tui

open Galatea.Protocol

module internal GroupForms =
    open DetailForms

    let private cf = GroupField.Group
    let private mf = GroupField.Member

    let groupFields managing =
        [
            text (cf GroupHeaderField.Title) "Title"
            if managing then
                toggle (cf GroupHeaderField.Archived) "Archived"
        ]

    let groupSeed (snapshot: GroupSnapshot) =
        [
            cf GroupHeaderField.Title, snapshot.title
            cf GroupHeaderField.Archived, boolText snapshot.archived
        ]

    let read panel id =
        ClientEditors.pageText panel (FormField.Group id) ""

    let groupValues panel =
        (read panel (cf GroupHeaderField.Title)).Trim(), read panel (cf GroupHeaderField.Archived) = "true"

    let groupMemberSeed index handle role workdir =
        [
            mf (index, GroupMemberField.Handle), handle
            mf (index, GroupMemberField.RolePrompt), role
            mf (index, GroupMemberField.Workspace), "dir_rw"
            mf (index, GroupMemberField.Coordinator), "false"
            mf (index, GroupMemberField.Workdir), workdir
        ]

    let memberLabel role (workspace: GroupWorkspace) =
        (if role then " · Coordinator" else "")
        + " · "
        + workspace.key.Replace('_', ' ')

    let groupProfile index (profile: Profile) =
        [ mf (index, GroupMemberField.RolePrompt), profile.system_prompt ]

    let groupMember index panel : GroupPresetMember * string option =
        let value key = read panel (mf (index, key))

        let workspace =
            match value GroupMemberField.Workspace with
            | "none" -> GroupWorkspace.None
            | "dir_ro" -> GroupWorkspace.DirRo
            | "worktree" -> GroupWorkspace.Worktree
            | _ -> GroupWorkspace.DirRw

        {
            handle = (value GroupMemberField.Handle).Trim()
            role_prompt = value GroupMemberField.RolePrompt |> optional
            profile = value GroupMemberField.Profile |> optional
            is_coordinator = value GroupMemberField.Coordinator = "true"
            workspace = workspace
            provider = value GroupMemberField.Provider |> optional
            model = value GroupMemberField.Model |> optional
            reasoning_effort =
                value GroupMemberField.Effort
                |> optional
                |> Option.map Change.Set
                |> Option.defaultValue Change.Keep
        },
        (if workspace = GroupWorkspace.None then
             None
         else
             (value GroupMemberField.Workdir).Trim() |> optional)
