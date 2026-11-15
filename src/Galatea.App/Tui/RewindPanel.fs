namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal RewindPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let view = ClientState.conversation state
        let button = renderButton frame
        let list = renderList frame
        let display = renderDisplay frame

        let pending = ClientState.pendingRewind state
        let simple = frame.ellipsis = "..."

        let candidates =
            match pending with
            | Some(_, draft) -> [ draft.input, draft.text ]
            | None ->
                ClientState.rewindCandidates state
                |> List.map (fun item -> item.record.Value.value, item.text)

        let selected =
            panel.view.listSelections.TryFind
                { panel = PanelKind.Rewind
                  slot = PanelListSlot.Main }

        let selectedIndex =
            candidates
            |> List.tryFindIndex (fun (input, _) -> Some input = selected)
            |> Option.defaultValue 0

        let laterTurns = max 0 (candidates.Length - 1 - selectedIndex)

        let blastHeadline =
            if pending.IsSome then
                "Confirm the pending prompt rewind"
            else
                sprintf "Blast radius: %d subsequent turn(s) will rewind" laterTurns

        let blastDetail =
            if pending.IsSome then
                "Enter continues; Esc keeps the pending rewind. Files and external resources are not reverted."
            else
                "Selected turn and later conversation turns rewind; files and external resources are not reverted."

        if frame.height |> Option.exists (fun h -> h <= 10) then
            rows.Add(text blastHeadline)
        else
            rows.Add(renderBlastRadiusBanner frame blastHeadline blastDetail)

        rows.Add(renderSectionHeader frame "Select a prompt")

        rows.Add(
            list (
                candidates
                |> List.mapi (fun index (input, text) ->
                    let marker =
                        if index = selectedIndex then
                            (if simple then "* " else "◉ ")
                        elif simple then
                            "o "
                        else
                            "○ "

                    input, marker + text.Replace("\n", " "), fun () -> dispatch (ClientAction.RewindPrompt input))
            )
        )

        match view.cursor with
        | Some cursor when pending.IsNone ->
            rows.Add(button "Load older turns" (fun () -> dispatch (ClientAction.LoadHistory(Some cursor, None))))
        | _ -> ()

        candidates
        |> List.tryFind (fun (input, _) ->
            Some input = selected
            || (selected.IsNone && not candidates.IsEmpty && input = fst candidates.Head))
        |> Option.iter (fun (_, text) -> rows.Add(display ReaderSlot.Help "Selected prompt" text))
