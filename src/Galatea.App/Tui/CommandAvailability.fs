namespace Galatea.Tui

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
        | ClientAction.OpenPanel "help"
        | ClientAction.OpenPanel "status"
        | ClientAction.OpenPanel "notice" -> None
        | ClientAction.CopyLatest ->
            if
                view.items
                |> Map.exists (fun _ item -> item.kind = "assistant" && item.state = "complete")
            then
                None
            else
                Some "There is no completed reply to copy."
        | ClientAction.OpenPanel name when
            List.contains name [ "pause"; "resume"; "cancel"; "close"; "goal"; "budget"; "compact" ]
            && view.session.IsNone
            ->
            Some "Send the first message to create this Session."
        | ClientAction.OpenPanel name when
            List.contains name [ "pause"; "resume"; "cancel"; "close"; "compact" ]
            && (ClientState.selectedSession state
                |> Option.exists (fun session -> session.state = "ended"))
            ->
            Some "This Session has ended."
        | _ when not state.connected -> Some "Reconnect to the backend first."
        | ClientAction.OpenPanel "resume" when
            ClientState.selectedSession state
            |> Option.exists (fun session ->
                session.state <> "paused"
                && session.state <> "stopped"
                && session.state <> "blocked")
            ->
            Some "This Session is not paused."
        | _ -> None
