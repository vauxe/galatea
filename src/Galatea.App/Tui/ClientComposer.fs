namespace Galatea.Tui

open Galatea.Protocol

open Galatea.Terminal

/// Snapshot queries shared by input routing, frame composition, and reader preparation.
module ClientComposer =
    let key (state: ClientSnapshot) =
        EditorKey.composer state.selected (ClientState.conversation state).shellMode

    let editor (state: ClientSnapshot) =
        state.interaction.editors.TryFind(key state)
        |> Option.defaultWith (fun () -> TextEditor())

    let focused state =
        let origin = ClientNavigation.origin state

        origin.region = FocusRegion.Composer
        && (origin.key.IsNone || origin.composerControl = Some ComposerControl.Editor)

    let tabCompletes (state: ClientSnapshot) =
        let preferences = state.interaction.preferences

        not (
            ClientPreferences.usesChord
                { preferences with
                    bindings = preferences.bindings.Remove KeyActionId.PanelNextControl }
                "Tab"
        )

    let executionActive state =
        let conversation = ClientState.conversation state

        if conversation.shellMode then
            conversation.shellRunning.IsSome || conversation.shellPending
        else
            ClientState.hasPendingCancel state.selected state
            || ClientState.selectedSession state
               |> Option.exists (fun session -> session.running_calls > 0)

    let completionVisible state =
        let current = editor state

        let completion =
            state.interaction.completions.TryFind(key state)
            |> Option.defaultWith (fun () -> CommandCompletion())

        state.panel
        |> Option.forall (fun panel -> TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name)
        && not (ClientState.conversation state).shellMode
        && (completion.Update(current.Text, current.Cursor, [])).Visible
        && focused state

    let canOpenSessions state =
        let current = editor state
        let conversation = ClientState.conversation state

        current.Length = 0
        && not current.HasSelection
        && conversation.references.IsEmpty
        && not conversation.shellMode
        && not (completionVisible state)
        && state.panel.IsNone
        && not (ClientPreferences.usesChord state.interaction.preferences "Left")

    let jumpVisible state =
        let conversation = ClientState.conversation state

        (not conversation.items.IsEmpty || not conversation.toolDetails.IsEmpty)
        && (state.interaction.readers.TryFind(ReaderKey.Conversation state.selected)
            |> Option.exists (fun reader -> not reader.Follow))

    let referenceCandidates state =
        let model = ClientState.panelModel state

        state.panel
        |> Option.filter (fun panel ->
            panel.name = PanelKind.Reference
            && panel.request.IsNone
            && (panel.searchSource
                |> Option.exists (fun (query, _) -> query = model.referenceQuery)))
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
