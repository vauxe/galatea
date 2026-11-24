namespace Galatea.Tui

type ClientCommand =
    { name: string
      purpose: string
      action: ClientAction }

module ClientCommands =
    let root =
        [ { name = "clear"
            purpose = "Start a new chat"
            action = ClientAction.NewSession "" }
          { name = "resume"
            purpose = "Resume a previous chat"
            action = ClientAction.OpenPanel PanelKind.Sessions }
          { name = "model"
            purpose = "Switch model & effort"
            action = ClientAction.OpenModelSettings }
          { name = "config"
            purpose = "Edit settings"
            action = ClientAction.OpenPanel PanelKind.Settings }
          { name = "profiles"
            purpose = "Manage session profiles"
            action = ClientAction.OpenPanel PanelKind.Profiles }
          { name = "channels"
            purpose = "Manage group chats and DMs"
            action = ClientAction.OpenPanel PanelKind.Channels }
          { name = "tools"
            purpose = "Manage allowed tools"
            action = ClientAction.OpenPanel PanelKind.Tools }
          { name = "avatar"
            purpose = "Configure 3D character"
            action = ClientAction.OpenAvatarSettings AvatarSettingField.Model }
          { name = "status"
            purpose = "Show session & model info"
            action = ClientAction.OpenPanel PanelKind.Status }
          { name = "compact"
            purpose = "Summarize chat to free context"
            action = ClientAction.CompactContext }
          { name = "rewind"
            purpose = "Jump back to an earlier prompt"
            action = ClientAction.OpenPanel PanelKind.Rewind }
          { name = "cd"
            purpose = "Change working directory"
            action = ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir) }
          { name = "copy"
            purpose = "Copy last reply"
            action = ClientAction.CopyLatest }
          { name = "search"
            purpose = "Find text in this chat"
            action = ClientAction.OpenPanel PanelKind.Search }
          { name = "exit"
            purpose = "Exit Galatea"
            action = ClientAction.Quit } ]

    let secondary =
        [ { name = "back"
            purpose = "Return to the channel"
            action = ClientAction.ReturnToChannel }
          { name = "rename"
            purpose = "Edit the session title"
            action = ClientAction.OpenPanel PanelKind.Rename }
          { name = "fork"
            purpose = "Branch into a new chat"
            action = ClientAction.ForkConversation }
          { name = "warnings"
            purpose = "Review alerts"
            action = ClientAction.OpenPanel PanelKind.Notice }
          { name = "stop"
            purpose = "Stop the current reply"
            action = ClientAction.StopAgent }
          { name = "close"
            purpose = "End this chat"
            action = ClientAction.OpenPanel PanelKind.Close }
          { name = "help"
            purpose = "Show keyboard shortcuts"
            action = ClientAction.OpenPanel PanelKind.Help }
          { name = "stop-host"
            purpose = "Stop work in all chats"
            action = ClientAction.QuitAgent }
          { name = "answer"
            purpose = "Answer a question or approval"
            action = ClientAction.OpenPanel PanelKind.Question }
          { name = "permission-mode"
            purpose = "Cycle the permission mode"
            action = ClientAction.CyclePermissionMode } ]

    let registry = root @ secondary
