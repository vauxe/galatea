namespace Galatea.Tui

open PanelControls

module internal LeavePanel =
    let view (frame: PanelRenderFrame) =
        let rows = frame.rows
        let button = renderButton frame
        let dispatch = renderDispatch frame
        let running = LeaveChoices.running frame.state

        rows.Add(
            renderKvGrid
                frame
                [ "Running",
                  running
                  |> List.map SessionDisplay.snapshot
                  |> String.concat ", "
                  |> fun names -> if names = "" then "none" else names ]
        )

        rows.Add(renderMenuHint frame "Work continues in the background host; galatea attach returns to it.")
        rows.Add(button LeaveChoices.keep (fun () -> dispatch (ClientAction.Leave false)))
        rows.Add(button LeaveChoices.stop (fun () -> dispatch (ClientAction.Leave true)))
        rows.Add(renderMenuHint frame "Enter confirm · Esc cancel")
