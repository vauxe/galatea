namespace Galatea.Tui

open Galatea.Protocol

open Galatea.Terminal

/// Snapshot queries shared by input routing, frame composition, and reader preparation.
module ClientComposer =
    let jumpVisible (state: ClientSnapshot) =
        (match state.activeChannel with
         | Some view -> not view.messages.IsEmpty || not view.streams.IsEmpty
         | None -> not (ClientState.conversation state).items.IsEmpty)
        && (state.interaction.readers.TryFind state.readerKey
            |> Option.exists (fun reader -> not reader.Follow))

    let referencePaths (state: ClientSnapshot) =
        state.panel
        |> Option.bind _.referenceSearch
        |> Option.bind _.paths
        |> Option.defaultValue []

    let referenceMembers (state: ClientSnapshot) =
        match state.activeChannel, state.panel |> Option.bind _.referenceSearch with
        | Some view, Some search ->
            [ if view.snapshot.kind = ChannelKind.Group then
                  yield "all"
              yield! List.map (fun (member_: ChannelMember) -> member_.handle) view.snapshot.members ]
            |> List.distinct
            |> List.filter (fun handle -> handle.StartsWith(search.query, System.StringComparison.OrdinalIgnoreCase))
        | _ -> []

    let referenceCandidates state =
        List.distinct (referenceMembers state @ referencePaths state)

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

    let private attachmentColumns columns = max 1 (columns / 22)

    let attachments columns (state: ClientSnapshot) =
        if state.activeChannel.IsSome || ClientState.shellMode state then
            []
        else
            (ClientState.conversation state).attachments
            |> List.chunkBySize (attachmentColumns columns)

    let layout columns rows state =
        let shell = ClientState.shellMode state
        let current = ClientState.composerEditor state
        // The editor prompt occupies two cells. Use exactly the same width as UiLayout.
        let draftRows = (EditorLayout.rows current.Text (max 1 (columns - 2)) true).Length
        // Focus changes must not move the editor in short windows.
        let supporting =
            state.activeChannel.IsSome
            || state.channelReturn.IsSome
            || state.notice.IsSome
            || not state.connected
            || current.Length > 0
            || not (ClientState.conversation state).attachments.IsEmpty
            || state.panel.IsSome
            || ClientState.hasQuestions state
            || shell
            || ClientState.executionActive state
            || (current.Length > 0 && (CommandAvailability.messageReason state).IsSome)

        let attachmentRows =
            min (max 1 (min 4 (rows - 6))) (List.length (attachments columns state))

        let layout =
            TerminalLayout.calculate (rows - attachmentRows) draftRows supporting shell (jumpVisible state)

        { layout with
            attachmentRows = attachmentRows
            minimumRows = layout.minimumRows + attachmentRows }
