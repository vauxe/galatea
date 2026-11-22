namespace Galatea.Tui

open PanelControls

module internal LeavePanel =
    let view (frame: PanelRenderFrame) =
        let button = renderButton frame
        let dispatch = renderDispatch frame
        let running = LeaveChoices.running frame.state

        [ yield
              (renderKvGrid
                  frame
                  [ "Running",
                    running
                    |> List.map SessionDisplay.snapshot
                    |> String.concat ", "
                    |> fun names -> if names = "" then subdued "none" else emphasized names ])

          yield (renderMenuHint frame "Work continues in the background host; galatea attach returns to it.")
          yield (button PanelButton.KeepWork LeaveChoices.keep (fun () -> dispatch (ClientAction.Leave false)))
          yield (button PanelButton.StopWork LeaveChoices.stop (fun () -> dispatch (ClientAction.Leave true)))
          yield (renderMenuHint frame "Enter confirm · Esc cancel") ]
