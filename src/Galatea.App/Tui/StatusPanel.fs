namespace Galatea.Tui

open Galatea.Protocol

open PanelControls

module internal StatusPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        let content = ClientChrome.details state

        rows.Add(buttons [ button "Copy full status" (fun () -> dispatch (ClientAction.Copy content)) ])

        rows.Add(display ReaderSlot.Summary "Status" content)

        let blocked =
            ClientState.selectedSession state
            |> Option.map _.blocked_calls
            |> Option.defaultValue []

        if not blocked.IsEmpty then
            rows.Add(text "Blocked Calls")

            rows.Add(
                listNamed
                    PanelListSlot.BlockedCalls
                    (blocked
                     |> List.map (fun callId ->
                         let target =
                             state.calls.TryFind callId
                             |> Option.map _.target.name
                             |> Option.defaultValue "Call"

                         callId, target + " · " + callId, fun () -> dispatch (ClientAction.OpenCall callId)))
            )

        ClientState.selectedSession state
        |> Option.bind _.parent
        |> Option.iter (fun parent ->
            rows.Add(
                button "Open parent" (fun () ->
                    dispatch (ClientAction.VisitSession(parent, ClientAction.OpenPanel PanelKind.Status)))
            ))

        if not state.connected then
            rows.Add(button "Reconnect" actions.reconnect)
