namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal ClosePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let button = renderButton frame
        let dispatch = renderDispatch frame

        [ yield (renderKvGrid frame [ "Session", emphasized (ClientChrome.identity 48 state) ])
          yield (renderMenuHint frame "Stops active work and child Sessions; conversation history stays saved.")
          yield (button PanelButton.CloseSession "Close Session" (fun () -> dispatch ClientAction.ConfirmCloseSession))
          yield (renderMenuHint frame "Enter confirm · Esc cancel") ]
