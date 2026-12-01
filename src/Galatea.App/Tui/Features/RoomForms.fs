namespace Galatea.Tui

open Galatea.Protocol

module internal RoomForms =
    open DetailForms

    let private cf = RoomField.Room
    let private mf = RoomField.Member

    let channelFields managing =
        [ text (cf ChannelField.Title) "Title"
          choice (cf ChannelField.Mode) "Mode" [ "mention", "Mention"; "banter", "Banter" ]
          if managing then
              toggle (cf ChannelField.Archived) "Archived" ]

    let channelSeed (snapshot: RoomSnapshot) =
        [ cf ChannelField.Title, snapshot.title
          cf ChannelField.Mode, snapshot.mode.key
          cf ChannelField.Archived, boolText snapshot.archived ]

    let read panel id =
        ClientEditors.pageText panel (FormField.Room id) ""

    let channelValues panel =
        RoomMode.parse (read panel (cf ChannelField.Mode))
        |> Result.map (fun mode ->
            (read panel (cf ChannelField.Title)).Trim(), mode, read panel (cf ChannelField.Archived) = "true")

    let roomMemberSeed index handle role chatOnly workdir =
        [ mf (index, ChannelMemberField.Handle), handle
          mf (index, ChannelMemberField.RolePrompt), role
          mf (index, ChannelMemberField.ChatOnly), boolText chatOnly
          mf (index, ChannelMemberField.Workdir), if chatOnly then "" else workdir ]

    let roomProfile index (profile: Profile) =
        [ mf (index, ChannelMemberField.RolePrompt), profile.system_prompt ]

    let roomMember index panel =
        let value key = read panel (mf (index, key))
        let chatOnly = value ChannelMemberField.ChatOnly = "true"

        RoomMemberSpec.InlineAgent
            { handle = (value ChannelMemberField.Handle).Trim()
              role_prompt = value ChannelMemberField.RolePrompt |> optional
              profile = None
              chat_only = chatOnly
              workdir =
                if chatOnly then
                    None
                else
                    (value ChannelMemberField.Workdir).Trim() |> optional
              provider = None
              model = None
              reasoning_effort = None }
