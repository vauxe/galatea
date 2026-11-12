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

module internal ReaderPanel =
    let view (frame: PanelRenderFrame) =
        let savedReader =
            (fun key -> (frame.actions.current ()).interaction.readers.TryFind key)

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatchMany = renderDispatchMany frame
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let readerActions = panel.name = PanelKind.ReaderActions
        let inspected = (ClientState.conversation state).reader

        let payload =
            if readerActions then
                ClientState.readerPanel state |> Option.bind _.data
            else
                panel.data

        let workspaceReply = payload |> Option.bind ClientPanelData.workspace

        let capturedContent =
            workspaceReply
            |> Option.bind (function
                | WorkspaceReply.Capture capture -> Some capture
                | _ -> None)

        let display = renderDisplay frame

        match capturedContent with
        | None -> rows.Add(text "Retained reference is unavailable.")
        | Some capture ->
            let preview = defaultArg capture.preview ""

            if readerActions then
                rows.Add(text (sprintf "%s · %d bytes" (capture.media_type) (capture.byte_length)))

                if preview <> "" then
                    rows.Add(
                        button "Copy" (fun () ->
                            let selected =
                                match savedReader (ReaderKey.Panel(state.selected, PanelKind.Reader, None)) with
                                | Some reader when reader.SelectedText <> "" -> reader.SelectedText
                                | _ -> preview

                            dispatch (ClientAction.Copy selected))
                    )

                let token = capture.token

                if
                    (ClientState.conversation state).references
                    |> List.exists (fun reference -> reference.token = token)
                then
                    rows.Add(
                        button "Remove reference" (fun () ->
                            dispatchMany
                                [ ClientAction.RemoveReference token
                                  ClientAction.ClosePanel
                                  ClientAction.CloseReader ])
                    )
            elif preview <> "" then
                if capture.preview_truncated then
                    rows.Add(text "Preview truncated; the retained reference is unchanged.")

                rows.Add(
                    display
                        ReaderSlot.Reference
                        (inspected |> Option.map _.path |> Option.defaultValue "Reference")
                        preview
                )
            else
                rows.Add(text "This retained reference has no text preview.")
