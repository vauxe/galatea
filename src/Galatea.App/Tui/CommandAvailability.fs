namespace Galatea.Tui

open Galatea.Protocol

/// Explain local prerequisites without hiding commands or predicting backend admission.
module CommandAvailability =
    let messageReason (state: ClientSnapshot) =
        ClientState.messageReason state.selected state

    let reason (state: ClientSnapshot) action =
        let view = ClientState.conversation state

        match action with
        | ClientAction.Quit
        | ClientAction.NewSession _
        | ClientAction.OpenSettings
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
        | ClientAction.OpenPanel name when
            List.contains
                name
                [ PanelKind.Pause
                  PanelKind.Resume
                  PanelKind.Cancel
                  PanelKind.Close
                  PanelKind.Goal
                  PanelKind.Budget
                  PanelKind.Rewind
                  PanelKind.Compact ]
            && view.session.IsNone
            ->
            Some "Send the first message to create this Session."
        | ClientAction.OpenPanel name when
            List.contains
                name
                [ PanelKind.Pause
                  PanelKind.Resume
                  PanelKind.Cancel
                  PanelKind.Close
                  PanelKind.Compact ]
            && (ClientState.selectedSession state
                |> Option.exists (fun session -> session.state = SessionRunState.Ended))
            ->
            Some "This Session has ended."
        | _ when not state.connected -> Some "Reconnect to the backend first."
        | ClientAction.OpenPanel PanelKind.Resume when
            ClientState.selectedSession state
            |> Option.exists (fun session ->
                session.state <> SessionRunState.Paused
                && session.state <> SessionRunState.Stopped
                && session.state <> SessionRunState.Blocked)
            ->
            Some "This Session is not paused."
        | _ -> None
