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
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let button = renderButton frame
        let display = renderDisplay frame

        let content = ClientState.noticeDetails state

        rows.Add(
            buttons
                [ button "Copy full notice" (fun () -> dispatch (ClientAction.Copy content))
                  button "Hide notice" (fun () -> dispatch ClientAction.DismissNotice) ]
        )

        rows.Add(display ReaderSlot.Summary "Notice" content)

        for KeyValue(id, recovered) in state.recoveredDrafts do
            if recovered.target = state.selected then
                rows.Add(display (ReaderSlot.Recovered id) "Recovered message" recovered.text)

                rows.Add(
                    text (sprintf "Delivery: %s · References: %d" recovered.admission.label recovered.references.Length)
                )

                for reference in recovered.references do
                    rows.Add(text ("Attached: " + reference.label))

                rows.Add(
                    buttons
                        [ if recovered.admission <> AdmissionState.Accepted then
                              button "Restore recovered message" (fun () -> dispatch (ClientAction.RestoreRecovered id))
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

        rows.Add(renderMenuHint frame "Esc back")
