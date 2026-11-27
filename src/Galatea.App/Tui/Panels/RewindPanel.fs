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
                | None -> ClientState.rewindSelection panel state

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

        let selected = ClientState.rewindSelection panel state

        let selectedCandidate =
            candidates
            |> List.tryFind (fun (input, _) -> Some input = selected)
            |> Option.orElseWith (fun () -> List.tryHead candidates)

        let laterTurns =
            candidates
            |> List.tryFindIndex (fun (input, _) -> Some input = selected)
            |> Option.defaultValue 0

        let headline =
            if pending.IsSome then
                "Confirm pending rewind"
            else
                sprintf "Rewind · %d subsequent turn(s)" laterTurns

        let compact = frame.height <= 11

        let description =
            if pending.IsSome then
                "Enter confirms the pending request"
            elif candidates.IsEmpty then
                "Load earlier prompts to rewind"
            else
                "Restore a prior prompt to the composer"

        [ if compact then
              yield text headline
              yield mutedNote frame description
          else
              yield renderBlastRadiusBanner frame headline description
              yield renderSectionHeader frame "Select a prompt"

          yield
              (list (
                  candidates
                  |> List.map (fun (input, text) ->
                      let marker =
                          if (selectedCandidate |> Option.map fst) = Some input then
                              "◉ "
                          else
                              "○ "

                      input, marker + text.Replace("\n", " "), fun () -> dispatch (ClientAction.RewindPrompt input))
              ))

          let actionsRow =
              [ if pending.IsNone then
                    for (input, _) in Option.toList selectedCandidate do
                        yield
                            button PanelButton.RewindConversation "Rewind conversation" (fun () ->
                                dispatch (ClientAction.RewindPrompt input))

                        yield
                            button PanelButton.ForkBeforePrompt "Fork before prompt" (fun () ->
                                renderDispatchMany
                                    frame
                                    [ ClientAction.ForkBeforePrompt input; ClientAction.ClosePanel ])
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
