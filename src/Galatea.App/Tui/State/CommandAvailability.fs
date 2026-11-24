namespace Galatea.Tui

open Galatea.Protocol

/// Explain local prerequisites without hiding commands or predicting backend admission.
module CommandAvailability =
    let messageReason (state: ClientSnapshot) =
        ClientDrafts.messageReason state.selected state

    let reason (state: ClientSnapshot) action =
        let view = ClientState.conversation state

        let controlsSession =
            List.contains
                action
                [ ClientAction.StopAgent
                  ClientAction.CompactContext
                  ClientAction.CyclePermissionMode
                  ClientAction.OpenPanel PanelKind.Close ]

        let needsSession =
            controlsSession || action = ClientAction.OpenPanel PanelKind.Rewind

        match action with
        | ClientAction.Quit
        | ClientAction.NewSession _
        | ClientAction.OpenPanel PanelKind.Settings
        | ClientAction.OpenAvatarSettings _
        | ClientAction.SetShellMode _
        | ClientAction.OpenPanel PanelKind.Help
        | ClientAction.OpenPanel PanelKind.Status
        | ClientAction.OpenPanel PanelKind.Notice -> None
        | ClientAction.CyclePermissionMode when view.session.IsNone -> None
        | ClientAction.BrowseSetting(PanelField.Session SettingField.Workdir) when view.session.IsNone -> None
        | ClientAction.ForkConversation when view.session.IsNone -> Some "Send a message before creating a fork."
        | ClientAction.CopyLatest ->
            if
                view.items
                |> Map.exists (fun _ item -> item.kind = ItemKind.Assistant && item.state = ItemState.Complete)
            then
                None
            else
                Some "There is no completed reply to copy."
        | ClientAction.OpenPanel PanelKind.Question ->
            if ClientState.hasQuestions state then
                None
            else
                Some "No question needs your attention."
        | _ when needsSession && view.session.IsNone -> Some "Send a message to start this chat."
        | _ when
            controlsSession
            && (ClientState.selectedSession state
                |> Option.exists (fun session -> session.state = SessionRunState.Closed))
            ->
            Some "This Session has ended."
        | _ when not state.connected -> Some "Reconnect first."
        | _ -> None
