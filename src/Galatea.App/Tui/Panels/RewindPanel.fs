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
        let list = renderList frame

        let pending = ClientState.pendingRewind state
        let busy = ClientState.rewindBusy state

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
            |> Option.orElseWith (fun () -> List.tryLast candidates)

        let fork input () =
            renderDispatchMany frame [ ClientAction.ForkBeforePrompt input; ClientAction.ClosePanel ]

        let older cursor () =
            dispatch (ClientAction.LoadHistory(Some cursor, None))

        let laterTurns =
            candidates
            |> List.tryFindIndex (fun (input, _) -> Some input = selected)
            |> Option.map (fun index -> candidates.Length - index - 1)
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

        PanelContent.build {

            if compact then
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
                |> Ui.bind (fun bindings ->
                    if not busy then
                        bindings.Bind(
                            "F",
                            fun () ->
                                bindings.SelectedListIndex()
                                |> Option.bind (fun index -> List.tryItem index candidates)
                                |> Option.iter (fun (input, _) -> fork input ())
                        )

                        for cursor in Option.toList view.cursor do
                            bindings.Bind("L", older cursor))

            if not busy && (selectedCandidate.IsSome || view.cursor.IsSome) then
                yield
                    renderActions
                        frame
                        [ for input, _ in Option.toList selectedCandidate do
                              yield renderButton frame PanelButton.Fork "Fork" (fork input)
                          for cursor in Option.toList view.cursor do
                              yield renderButton frame PanelButton.MoreResults "Older" (older cursor) ]

            yield
                renderMenuHint
                    frame
                    (if busy then
                         "Enter rewind · Esc cancel"
                     else
                         "↑↓ prompt · Enter rewind · f fork · Esc cancel"
                         + (if view.cursor.IsSome then " · l older" else ""))
        }
