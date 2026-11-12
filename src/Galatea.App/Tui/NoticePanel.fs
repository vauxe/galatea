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

module internal NoticePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        let content =
            if panel.name = PanelKind.Status then
                ClientChrome.details state
            else
                ClientState.noticeDetails state

        rows.Add(
            buttons
                [ button
                      (if panel.name = PanelKind.Status then
                           "Copy full status"
                       else
                           "Copy full notice")
                      (fun () -> dispatch (ClientAction.Copy content))
                  if panel.name = PanelKind.Notice then
                      button "Hide notice" (fun () -> dispatch ClientAction.DismissNotice) ]
        )

        rows.Add(display ReaderSlot.Summary (if panel.name = PanelKind.Status then "Status" else "Notice") content)

        if panel.name = PanelKind.Notice then
            for KeyValue(id, recovered) in state.recoveredDrafts do
                if recovered.target = state.selected then
                    rows.Add(display (ReaderSlot.Recovered id) "Recovered message" recovered.text)

                    rows.Add(
                        text (
                            sprintf
                                "Delivery: %s · References: %d"
                                recovered.admission.label
                                recovered.references.Length
                        )
                    )

                    for reference in recovered.references do
                        rows.Add(text ("Attached: " + reference.label))

                    rows.Add(
                        buttons
                            [ if recovered.admission <> AdmissionState.Accepted then
                                  button "Restore recovered message" (fun () ->
                                      dispatch (ClientAction.RestoreRecovered id))
                                  |> Ui.key ("recovered.restore:" + id)
                              button "Copy recovered message" (fun () -> dispatch (ClientAction.CopyRecovered id))
                              |> Ui.key ("recovered.copy:" + id) ]
                    )

            for KeyValue(id, retained) in state.retainedNewerDrafts do
                if retained.recovered.target = state.selected then
                    rows.Add(
                        button "Return to newer draft" (fun () -> dispatch (ClientAction.ReturnNewerDraft id))
                        |> Ui.key ("recovered.return:" + id)
                    )

            for KeyValue(id, pending) in state.pending do
                if pending.target = state.selected && ClientState.isRestored id state then
                    match pending.request with
                    | Request.Message _ ->
                        if state.connected then
                            rows.Add(
                                button "Retry admission" (fun () -> dispatch (ClientAction.RetryPending id))
                                |> Ui.key ("admission.retry:" + id)
                            )
                        else
                            rows.Add(text "Reconnect before sending this message again.")
                            rows.Add(button "Reconnect" actions.reconnect)
                    | _ -> ()

        if panel.name = PanelKind.Status then
            rows.Add(
                buttons
                    [ button "Goal" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Goal))
                      button "Budget" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Budget))
                      button "Tools and access" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Tools))
                      button "Model" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Model))
                      button "Compact context" (fun () -> dispatch (ClientAction.CompactContext))
                      button "Sessions needing attention" (fun () -> dispatch ClientAction.OpenAttention) ]
            )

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
