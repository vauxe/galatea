namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Avatar
open Galatea.Terminal
open Galatea.Protocol

open PanelWidgets

module internal BackdropDimPanel =
    let view (frame: PanelRenderFrame) =
        PanelContent.build {
            yield
                renderPanelEntry
                    false
                    frame
                    "Percent (0–100)"
                    FormField.BackdropDim
                    ""
                    (Some(fun () -> send frame (PanelMsg.BackdropDim BackdropDimMsg.Save)))

            yield renderMenuHint frame "Enter save · Esc cancel"
        }

    let presentation frame =
        let shortcuts bindings =
            TerminalKeys.bind bindings "Ctrl+S" (fun () -> send frame (PanelMsg.BackdropDim BackdropDimMsg.Save))

        view frame
        |> PanelWidgets.present (PanelSurface.Dock None) (PanelHeader.Title("Backdrop dim", "")) "Enter save" shortcuts
