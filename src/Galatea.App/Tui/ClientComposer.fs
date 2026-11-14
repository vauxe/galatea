namespace Galatea.Tui

open Galatea.Protocol

open Galatea.Terminal

/// Snapshot queries shared by input routing, frame composition, and reader preparation.
module ClientComposer =
    let key (state: ClientSnapshot) = ClientDispatch.composerKey state

    let editor (state: ClientSnapshot) = ClientDispatch.composerEditor state

    let focused state = ClientDispatch.composerFocused state

    let executionActive state = ClientDispatch.executionActive state

    let completionVisible state = ClientDispatch.completionVisible state

    let canOpenSessions state =
        let current = editor state
        let conversation = ClientState.conversation state

        current.Length = 0
        && not current.HasSelection
        && conversation.references.IsEmpty
        && not conversation.shellMode
        && not (completionVisible state)
        && state.panel.IsNone

    let jumpVisible state =
        let conversation = ClientState.conversation state

        (not conversation.items.IsEmpty || not conversation.toolDetails.IsEmpty)
        && (state.interaction.readers.TryFind(ReaderKey.Conversation state.selected)
            |> Option.exists (fun reader -> not reader.Follow))

    let referenceCandidates (state: ClientSnapshot) =
        state.panel
        |> Option.filter (fun panel ->
            panel.name = PanelKind.Reference
            && panel.request.IsNone
            && (panel.searchSource
                |> Option.exists (fun (query, _) -> query = ClientState.panelText PanelField.ReferenceQuery "" state)))
        |> Option.bind _.data
        |> Option.bind ClientPanelData.workspace
        |> Option.bind (function
            | WorkspaceReply.Search page -> Some page.hits
            | _ -> None)
        |> Option.defaultValue []
        |> List.distinctBy _.path

    let referenceSelected state =
        let candidates = referenceCandidates state

        let selected =
            (ClientState.pageState state).listSelections.TryFind
                { panel = PanelKind.Reference
                  slot = PanelListSlot.Completion }

        candidates
        |> List.tryFind (fun item -> Some item.path = selected)
        |> Option.orElse (List.tryHead candidates)

    /// Resolve keyboard selection only within its originating page, then retain that page on the queued action.
    let acceptReference page state =
        if ClientPanels.isActive page state then
            referenceSelected state
            |> Option.map (fun item ->
                ClientAction.FromPage(
                    page,
                    [ ClientState.workspace (WorkspaceAction.CaptureFile(item.path, 0L, None, None)) state ]
                ))
        else
            None


    let layout columns rows state =
        let conversation = ClientState.conversation state
        let current = editor state
        // The editor prompt occupies two cells. Use exactly the same width as UiLayout.
        let draftRows = (EditorLayout.rows current.Text (max 1 (columns - 2)) true).Length
        // Focus changes must not move the editor in short windows.
        let supporting =
            state.notice.IsSome
            || not state.connected
            || current.Length > 0
            || not conversation.references.IsEmpty
            || state.panel.IsSome
            || state.workView = ClientWorkView.Settings
            || conversation.shellMode
            || executionActive state
            || ((current.Length > 0 || not conversation.references.IsEmpty)
                && (CommandAvailability.messageReason state).IsSome)

        TerminalLayout.calculate
            columns
            rows
            draftRows
            supporting
            (not conversation.references.IsEmpty)
            conversation.shellMode
            (jumpVisible state)
