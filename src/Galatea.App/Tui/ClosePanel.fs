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

module internal ClosePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let button = renderButton frame
        let control = renderControl frame

        rows.Add(text (sprintf "Close Session · %s" state.selected))
        rows.Add(text "This ends the selected Session and stops its work and descendants.")
        rows.Add(button "Close Session" (fun () -> control ControlRequest.Close))
