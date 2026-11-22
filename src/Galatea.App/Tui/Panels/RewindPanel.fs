namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal RewindPanel =
    let rewindScrub (state: ClientSnapshot) : (string * Set<string>) option =
        match state.panel with
        | Some panel when panel.name = PanelKind.Rewind ->
            let selectedInput =
                match ClientState.pendingRewind state with
                | Some(_, draft) -> Some draft.input
                | None ->
                    panel.listSelections.TryFind
                        { panel = PanelKind.Rewind
                          slot = PanelListSlot.Main }
                    |> Option.orElseWith (fun () ->
                        ClientState.rewindCandidates state
                        |> List.tryHead
                        |> Option.bind (fun item -> item.record |> Option.map _.value))

            match selectedInput with
            | None -> None
            | Some inputId ->
                let ordered = ConversationItems.ordered (ClientState.conversation state)

                ordered
                |> List.tryFindIndex (fun item -> (item.record |> Option.map _.value) = Some inputId)
                |> Option.map (fun targetIdx ->
                    let targetId = ordered[targetIdx].id

                    let ghosted = ordered |> List.skip (targetIdx + 1) |> List.map _.id |> Set.ofList

                    targetId, ghosted)
        | _ -> None

    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let view = ClientState.conversation state
        let button = renderButton frame
        let list = renderList frame
        let display = renderDisplay frame

        let pending = ClientState.pendingRewind state

        let candidates =
            match pending with
            | Some(_, draft) -> [ draft.input, draft.text ]
            | None ->
                ClientState.rewindCandidates state
                |> List.choose (fun item -> item.record |> Option.map (fun record -> record.value, item.text))

        let selected =
            panel.listSelections.TryFind
                { panel = PanelKind.Rewind
                  slot = PanelListSlot.Main }

        let selectedIndex =
            candidates
            |> List.tryFindIndex (fun (input, _) -> Some input = selected)
            |> Option.defaultValue 0

        let selectedCandidate =
            if selectedIndex >= 0 && selectedIndex < candidates.Length then
                Some candidates[selectedIndex]
            else
                candidates |> List.tryHead

        let laterTurns = max 0 selectedIndex

        let blastHeadline =
            if pending.IsSome then
                "Confirm pending rewind"
            else
                sprintf "Rewind · %d subsequent turn(s) will rewind; workspace files are not reverted" laterTurns

        let blastDetail =
            if pending.IsSome then
                "Enter confirm · Esc keep pending"
            else
                "Enter rewind & edit · ↓ fork before prompt"

        [ if frame.height <= 11 then
              yield (text blastHeadline)
          else
              yield (renderBlastRadiusBanner frame blastHeadline blastDetail)

          yield (renderSectionHeader frame "Select a prompt")

          let forkBeforeSelected () =
              match selectedCandidate with
              | Some(input, _) when pending.IsNone ->
                  renderDispatchMany frame [ ClientAction.ForkBeforePrompt input; ClientAction.ClosePanel ]
              | _ -> ()

          yield
              (list (
                  candidates
                  |> List.mapi (fun index (input, text) ->
                      let marker = if index = selectedIndex then "◉ " else "○ "

                      input, marker + text.Replace("\n", " "), fun () -> dispatch (ClientAction.RewindPrompt input))
              ))

          let actionsRow =
              [ if pending.IsNone && selectedCandidate.IsSome then
                    yield button PanelButton.ForkBeforePrompt "Fork before prompt" forkBeforeSelected
                match view.cursor with
                | Some cursor when pending.IsNone ->
                    yield
                        button PanelButton.LoadOlderTurns "Load older turns" (fun () ->
                            dispatch (ClientAction.LoadHistory(Some cursor, None)))
                | _ -> () ]

          if not actionsRow.IsEmpty then
              yield (buttons actionsRow)

          for (_, text) in selectedCandidate |> Option.toList do
              yield (display ReaderSlot.Help "Selected prompt" text) ]
