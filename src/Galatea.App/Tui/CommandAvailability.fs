namespace Galatea.Tui

open Galatea.Protocol

/// Explain local prerequisites without hiding commands or predicting backend admission.
module CommandAvailability =
    let messageReason (state: ClientSnapshot) =
        ClientState.messageReason state.selected state

    let reason (state: ClientSnapshot) action =
        let view = ClientState.conversation state

        let controlsSession =
            List.contains
                action
                [ ClientAction.PauseAgent
                  ClientAction.ResumeAgent
                  ClientAction.StopAgent
                  ClientAction.CompactContext
                  ClientAction.OpenPanel PanelKind.Close ]

        let needsSession =
            controlsSession
            || List.contains
                action
                [ ClientAction.OpenPanel PanelKind.Goal
                  ClientAction.OpenPanel PanelKind.Budget
                  ClientAction.OpenPanel PanelKind.Rewind ]

        match action with
        | ClientAction.Quit
        | ClientAction.NewSession _
        | ClientAction.OpenPanel PanelKind.Settings
        | ClientAction.SetShellMode _
        | ClientAction.OpenPanel PanelKind.Help
        | ClientAction.OpenPanel PanelKind.Status
        | ClientAction.OpenPanel PanelKind.Notice -> None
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
                Some "There is no unanswered question or unconfirmed answer in this Session."
        | _ when needsSession && view.session.IsNone -> Some "Send the first message to create this Session."
        | _ when
            controlsSession
            && (ClientState.selectedSession state
                |> Option.exists (fun session -> session.state = SessionRunState.Ended))
            ->
            Some "This Session has ended."
        | _ when not state.connected -> Some "Reconnect to the backend first."
        | ClientAction.ResumeAgent when
            ClientState.selectedSession state
            |> Option.exists (fun session ->
                session.state <> SessionRunState.Paused
                && session.state <> SessionRunState.Stopped
                && session.state <> SessionRunState.Blocked)
            ->
            Some "This Session is not paused."
        | _ -> None
