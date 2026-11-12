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

        rows.Add(
            text (
                if pending.IsSome then
                    "Confirm the pending prompt edit. Enter continues; Esc leaves it pending."
                else
                    "Select a prompt to edit. Enter rewinds before that turn; Esc cancels."
            )
        )

        rows.Add(text "Files and external resources are not reverted.")

        let candidates =
            match pending with
            | Some(_, draft) -> [ draft.input, draft.text ]
            | None ->
                ClientState.rewindCandidates state
                |> List.map (fun item -> item.record.Value.value, item.text)

        rows.Add(
            list (
                candidates
                |> List.map (fun (input, text) ->
                    input, text.Replace("\n", " "), fun () -> dispatch (ClientAction.RewindPrompt input))
            )
        )

        match view.cursor with
        | Some cursor when pending.IsNone ->
            rows.Add(button "Load older turns" (fun () -> dispatch (ClientAction.LoadHistory(Some cursor, None))))
        | _ -> ()

        let selected =
            panel.view.listSelections.TryFind
                { panel = PanelKind.Rewind
                  slot = PanelListSlot.Main }

        candidates
        |> List.tryFind (fun (input, _) -> Some input = selected || (selected.IsNone && input = fst candidates.Head))
        |> Option.iter (fun (_, text) -> rows.Add(display ReaderSlot.Help "Selected prompt" text))
