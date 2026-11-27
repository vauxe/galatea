namespace Galatea.Tui

open Galatea.Protocol

open Galatea.Terminal

/// Snapshot queries shared by input routing, frame composition, and reader preparation.
module ClientComposer =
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
        let current = ClientState.composerEditor state
        let draftRows = (EditorLayout.rows current.Text (max 1 (columns - 2)) true).Length
        let extraRows = max 0 (rows - 7)

        let attachmentRows = min (min 4 extraRows) (List.length (attachments columns state))

        let shortcutRows =
            if state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help) then
                min (TerminalLayout.shortcutRows columns rows) (extraRows - attachmentRows)
            else
                0

        let layout =
            TerminalLayout.calculate (rows - attachmentRows - shortcutRows) draftRows

        { layout with
            shortcutRows = shortcutRows
            attachmentRows = attachmentRows
            minimumRows = layout.minimumRows + attachmentRows }
