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
        let reader = panel.reader |> Option.defaultValue ReaderPanelState.Empty

        let capturedContent =
            panel.data
            |> Option.bind ClientPanelData.workspace
            |> Option.bind (function
                | WorkspaceReply.Capture capture -> Some capture
                | _ -> None)

        let display = renderDisplay frame

        match capturedContent with
        | None -> rows.Add(text "Retained reference is unavailable.")
        | Some capture ->
            let preview = defaultArg capture.preview ""

            rows.Add(
                Ui.spans
                    Ellipsis
                    [ [ TerminalTheme.secondary
                            frame.palette
                            (safeDisplay (sprintf "%s · %d bytes" capture.media_type capture.byte_length)) ] ]
                |> Ui.fixedHeight 1
            )

            let token = capture.token

            let hasReference =
                (ClientState.conversation state).references
                |> List.exists (fun reference -> reference.token = token)

            let actions =
                [ if preview <> "" then
                      button "Copy" (fun () ->
                          let selected =
                              match savedReader (ReaderKey.Panel(state.selected, PanelKind.Reader, None)) with
                              | Some r when r.SelectedText <> "" -> r.SelectedText
                              | _ -> preview

                          dispatch (ClientAction.Copy selected))
                  if hasReference then
                      button "Remove reference" (fun () ->
                          let live = frame.actions.current ()

                          let returnToConversation =
                              (ClientState.conversation live).references
                              |> List.forall (fun reference -> reference.token = token)
                              && (live.interaction.panelReturn
                                  |> Option.bind (fun ret -> live.panels.TryFind ret.pageId)
                                  |> Option.exists (fun parent -> parent.name = PanelKind.References))

                          let dismiss =
                              if returnToConversation then
                                  ClientAction.ShowConversation
                              else
                                  ClientAction.ClosePanel

                          dispatchMany [ ClientAction.RemoveReference token; dismiss ]) ]

            if not actions.IsEmpty then
                rows.Add(buttons actions)

            if preview <> "" then
                if capture.preview_truncated then
                    rows.Add(text "Preview truncated; the retained reference is unchanged.")

                rows.Add(display ReaderSlot.Reference (if reader.path = "" then "Reference" else reader.path) preview)
            else
                rows.Add(text "This retained reference has no text preview.")
