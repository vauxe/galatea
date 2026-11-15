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

module internal RenamePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let liveDraft = renderLiveDraft frame
        let button = renderButton frame

        let renameSession () =
            dispatch (ClientAction.RenameSession(liveDraft ()))

        rows.Add(
            text (
                "Current Session: "
                + (ClientState.selectedSession state
                   |> Option.map SessionDisplay.snapshot
                   |> Option.defaultValue "New session")
            )
        )

        rows.Add(renderEntryAccept frame "Title" PanelField.SessionTitle (liveDraft ()) renameSession)
        rows.Add(button "Rename" renameSession)
