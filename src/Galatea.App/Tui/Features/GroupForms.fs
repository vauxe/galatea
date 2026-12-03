namespace Galatea.Tui

open Galatea.Protocol

module internal GroupForms =
    open DetailForms

    let private cf = GroupField.Group
    let private mf = GroupField.Member

    let channelFields managing =
        [ text (cf ChannelField.Title) "Title"
          if managing then
              toggle (cf ChannelField.Archived) "Archived" ]

    let channelSeed (snapshot: GroupSnapshot) =
        [ cf ChannelField.Title, snapshot.title
          cf ChannelField.Archived, boolText snapshot.archived ]

    let read panel id =
        ClientEditors.pageText panel (FormField.Group id) ""

    let channelValues panel =
        (read panel (cf ChannelField.Title)).Trim(), read panel (cf ChannelField.Archived) = "true"

    let groupMemberSeed index handle role workdir =
        [ mf (index, ChannelMemberField.Handle), handle
          mf (index, ChannelMemberField.RolePrompt), role
          mf (index, ChannelMemberField.Workspace), "dir_rw"
          mf (index, ChannelMemberField.Coordinator), "false"
          mf (index, ChannelMemberField.Workdir), workdir ]

    let memberLabel role (workspace: GroupWorkspace) =
        (if role then " · Coordinator" else "")
        + " · "
        + workspace.key.Replace('_', ' ')

    let groupProfile index (profile: Profile) =
        [ mf (index, ChannelMemberField.RolePrompt), profile.system_prompt ]

    let groupMember index panel : GroupPresetMember * string option =
        let value key = read panel (mf (index, key))

        let workspace =
            match value ChannelMemberField.Workspace with
            | "none" -> GroupWorkspace.None
            | "dir_ro" -> GroupWorkspace.DirRo
            | "worktree" -> GroupWorkspace.Worktree
            | _ -> GroupWorkspace.DirRw

        { handle = (value ChannelMemberField.Handle).Trim()
          role_prompt = value ChannelMemberField.RolePrompt |> optional
          profile = value ChannelMemberField.Profile |> optional
          is_coordinator = value ChannelMemberField.Coordinator = "true"
          workspace = workspace
          provider = value ChannelMemberField.Provider |> optional
          model = value ChannelMemberField.Model |> optional
          reasoning_effort = value ChannelMemberField.Effort |> optional },
        (if workspace = GroupWorkspace.None then
             None
         else
             (value ChannelMemberField.Workdir).Trim() |> optional)
