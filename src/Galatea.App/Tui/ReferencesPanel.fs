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

module internal ReferencesPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let list = renderList frame

        let references = (ClientState.conversation state).references
        rows.Add(text (sprintf "%d retained reference(s)" references.Length))

        rows.Add(
            (list (
                references
                |> List.map (fun reference ->
                    let media = reference.media_type
                    let size = reference.byte_length

                    reference.token,
                    formatMenuRow frame.width reference.label (sprintf "%s · %d bytes" media size),
                    fun () -> dispatch (ClientAction.InspectReference reference.token))
            ))
                .FixedHeight(min 8 (max 2 references.Length))
        )

        rows.Add(renderMenuHint frame "Enter inspect · Esc back")
