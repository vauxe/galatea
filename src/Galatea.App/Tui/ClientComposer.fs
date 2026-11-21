namespace Galatea.Tui

open Galatea.Protocol

open Galatea.Terminal

/// Snapshot queries shared by input routing, frame composition, and reader preparation.
module ClientComposer =
    let jumpVisible state =
        let conversation = ClientState.conversation state

        (not conversation.items.IsEmpty || not conversation.toolDetails.IsEmpty)
        && (state.interaction.readers.TryFind(ReaderKey.Conversation state.selected)
            |> Option.exists (fun reader -> not reader.Follow))

    /// Paths found for the query the reference popup currently shows.
    let referenceCandidates (state: ClientSnapshot) =
        match state.panel |> Option.map _.state with
        | Some(PanelState.Reference(Some search)) when
            search.query = ClientState.panelText PanelField.ReferenceQuery "" state
            ->
            search.paths
        | _ -> []

    let referenceSelected state =
        let candidates = referenceCandidates state

        let selected =
            (ClientState.pageState state).listSelections.TryFind
                { panel = PanelKind.Reference
                  slot = PanelListSlot.Completion }

        candidates
        |> List.tryFind (fun path -> Some path = selected)
        |> Option.orElse (List.tryHead candidates)

    /// Resolve keyboard selection only within its originating page, then retain that page on the queued action.
    let acceptReference page state =
        if ClientPanels.isActive page state then
            referenceSelected state
            |> Option.map (fun path -> ClientAction.FromPage(page, [ ClientAction.CompleteReference path ]))
        else
            None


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
