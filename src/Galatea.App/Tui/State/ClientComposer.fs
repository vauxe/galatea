namespace Galatea.Tui

open Galatea.Protocol

open Galatea.Terminal

/// Snapshot queries shared by input routing, frame composition, and reader preparation.
module ClientComposer =
    let jumpVisible state =
        let conversation = ClientState.conversation state

        not conversation.items.IsEmpty
        && (state.interaction.readers.TryFind(ReaderKey.Conversation state.selected)
            |> Option.exists (fun reader -> not reader.Follow))

    /// Paths found for the query the reference popup currently shows.
    let referenceCandidates (state: ClientSnapshot) =
        state.panel
        |> Option.bind _.referenceSearch
        |> Option.bind _.paths
        |> Option.defaultValue []

    let referenceSelected state =
        let candidates = referenceCandidates state

        let selected =
            (ClientState.listSelections state).TryFind
                { panel = PanelKind.Reference
                  slot = PanelListSlot.Completion }

        candidates
        |> List.tryFind (fun path -> Some path = selected)
        |> Option.orElse (List.tryHead candidates)

    let acceptReference state =
        match state.panel with
        | Some { state = PanelState.Reference _
                 scope = scope } ->
            referenceSelected state
            |> Option.map (fun path -> ClientAction.PanelGesture(scope, [ ClientAction.CompleteReference path ]))
        | _ -> None

    let layout columns rows state =
        let conversation = ClientState.conversation state
        let current = ClientState.composerEditor state
        // The editor prompt occupies two cells. Use exactly the same width as UiLayout.
        let draftRows = (EditorLayout.rows current.Text (max 1 (columns - 2)) true).Length
        // Focus changes must not move the editor in short windows.
        let supporting =
            state.notice.IsSome
            || not state.connected
            || current.Length > 0
            || state.panel.IsSome
            || ClientState.hasQuestions state
            || conversation.shellMode
            || ClientState.executionActive state
            || (current.Length > 0 && (CommandAvailability.messageReason state).IsSome)

        TerminalLayout.calculate rows draftRows supporting conversation.shellMode (jumpVisible state)

    let avatarLayout columns lines (state: ClientSnapshot) =
        match state.interaction.avatar with
        | None -> AvatarLayout.Hidden
        | Some avatar ->
            let conversationRows =
                layout columns lines state |> TerminalLayout.minimumConversationRows lines

            let dialogOpen =
                avatar.stage = AvatarStage.Full true
                || (ClientState.composerEditor state).Length > 0
                || (ClientState.conversation state).shellMode
                || ClientState.hasQuestions state

            TerminalLayout.avatarStageLayoutForModeWithDialog
                avatar.stage.mode
                columns
                lines
                conversationRows
                true
                (ClientState.omniPaletteVisible state)
                (state.panel |> Option.map _.name)
                dialogOpen
