namespace Galatea.Tui

open Galatea.Protocol

open Galatea.Terminal

/// Snapshot queries shared by input routing, frame composition, and reader preparation.
module ClientComposer =
    let referenceMembers (state: ClientSnapshot) =
        match state.activeChannel, state.panel |> Option.bind _.referenceSearch with
        | Some view, Some search ->
            [ yield!
                  view.snapshot.members
                  |> List.filter ClientChannels.eligible
                  |> List.map _.handle
              if view.snapshot.mode = RoomMode.Mention then
                  yield "all" ]
            |> List.distinct
            |> List.filter (fun handle -> handle.StartsWith(search.query, System.StringComparison.OrdinalIgnoreCase))
        | _ -> []

    let referencePaths (state: ClientSnapshot) =
        state.panel
        |> Option.bind _.referenceSearch
        |> Option.bind _.paths
        |> Option.defaultValue []
        |> List.map (fun path ->
            match state.activeChannel with
            | Some room when
                path.Equals("all", System.StringComparison.OrdinalIgnoreCase)
                || (room.snapshot.members
                    |> List.exists (fun member_ ->
                        member_.handle.Equals(path, System.StringComparison.OrdinalIgnoreCase)))
                ->
                "./" + path
            | _ -> path)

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

    let internal controls columns (state: ClientSnapshot) =
        let shell = ClientState.shellMode state
        let view = ClientState.conversation state

        let hasText =
            not (System.String.IsNullOrWhiteSpace (ClientState.composerEditor state).Text)

        [ if
              columns >= 40
              && state.panel.IsNone
              && not (ClientState.omniPaletteVisible state)
              && not state.interaction.exiting
          then
              let sendable =
                  if shell then
                      hasText
                      && view.shellRunning.IsNone
                      && (view.session.IsNone || (ClientState.selectedSession state).IsSome)
                  else
                      (hasText || (state.activeChannel.IsNone && not view.attachments.IsEmpty))
                      && (CommandAvailability.messageReason state).IsNone

              if sendable then
                  yield (if shell then "Run" else "Send"), ClientAction.ComposerEnter

                  if state.activeChannel.IsSome && state.interaction.historySearch.IsNone then
                      yield "Send note", ClientAction.PostRoomNote

              if state.activeChannel.IsNone && ClientState.executionActive state then
                  if shell && view.shellRunning.IsSome && not view.shellPending then
                      yield "Stop", ClientAction.HandleInterrupt
                  elif
                      not shell
                      && state.connected
                      && not (ClientState.hasPendingCancel state.selected state)
                  then
                      yield "Stop", ClientAction.StopAgent ]

    let todos (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Session _ ->
            ClientState.selectedSession state
            |> Option.bind _.todos
            |> Option.defaultValue []
        | ActiveSurface.Channel _ -> []

    let todoVisible (state: ClientSnapshot) =
        state.panel.IsNone
        && not (ClientState.shellMode state)
        && state.interaction.historySearch.IsNone
        && not (ClientState.omniPaletteVisible state)
        && (CommandSuggestions.slash state).IsNone

    let layout columns rows state =
        let current = ClientState.composerEditor state

        let buttons =
            controls columns state
            |> List.sumBy (fun (label, _) -> TextWidth.measure label + 2)

        let draftRows =
            (EditorLayout.rows current.Text (max 1 (columns - buttons - 2)) true).Length

        let extraRows = max 0 (rows - 7)

        let attachmentRows = min (min 4 extraRows) (List.length (attachments columns state))

        let shortcutRows =
            if state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help) then
                min (TerminalLayout.shortcutRows rows) (extraRows - attachmentRows)
            else
                0

        let layout =
            TerminalLayout.calculate (rows - attachmentRows - shortcutRows) draftRows

        let todoRows =
            match todos state with
            | _ :: _ as items when layout.composerGapRows > 0 && todoVisible state ->
                let wanted =
                    if state.interaction.todoExpanded then
                        min 8 (items.Length + 1)
                    else
                        1

                min wanted (max 0 (layout.workRows - 4))
            | _ -> 0

        { layout with
            workRows = layout.workRows - todoRows
            todoRows = todoRows
            shortcutRows = shortcutRows
            attachmentRows = attachmentRows
            minimumRows = layout.minimumRows + attachmentRows }
