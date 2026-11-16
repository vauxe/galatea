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

        rows.Add(renderKvGrid frame [ "Session", ClientChrome.identity 48 state ])
        rows.Add(renderMenuHint frame "Stops active work and child Sessions; conversation history stays saved.")
        rows.Add(button "Close Session" (fun () -> control ControlRequest.Close))
        rows.Add(renderMenuHint frame "Enter confirm · Esc cancel")
