namespace Galatea.Tui

open Galatea.Terminal

open PanelControls

module internal LeavePanel =
    let view (frame: PanelRenderFrame) =
        let button = renderButton frame
        let dispatch = renderDispatch frame

        [ Ui.wrapped "Background tasks are still running. You can reattach later with galatea attach."
          Ui.wrapped "Stopping tasks also stops the host and disconnects other windows."
          buttons
              [ button PanelButton.KeepWork "Leave running" (fun () -> dispatch (ClientAction.Leave false))
                button PanelButton.StopWork "Stop tasks & exit" (fun () -> dispatch (ClientAction.Leave true)) ]
          renderMenuHint frame "Enter confirm · Esc cancel" ]
