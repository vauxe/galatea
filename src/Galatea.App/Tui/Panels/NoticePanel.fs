namespace Galatea.Tui

open System
open System.Collections.Generic
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal NoticePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame

        let content = ClientState.noticeDetails state

        [ yield
              (buttons
                  [ button PanelButton.CopyNotice "Copy full notice" (fun () -> dispatch (ClientAction.Copy content))
                    button PanelButton.DismissNotice "Hide notice" (fun () -> dispatch ClientAction.DismissNotice) ])

          yield (display ReaderSlot.Summary "Notice" content)

          for id, recovered in state.recoveredDrafts do
              if recovered.target = state.selected then
                  yield (display (ReaderSlot.Recovered id) "Recovered message" recovered.editor.Text)

                  yield (text (sprintf "Delivery: %s" recovered.admission.label))

                  yield
                      (buttons
                          [ button (PanelButton.RestoreRecovered id) "Restore to empty composer" (fun () ->
                                dispatch (ClientAction.RestoreRecovered id))
                            button (PanelButton.CopyRecovered id) "Copy recovered message" (fun () ->
                                dispatch (ClientAction.CopyRecovered id)) ])

          for KeyValue(id, pending) in state.pending do
              if pending.target = state.selected && ClientState.admissionUnknown id state then
                  match pending.request with
                  | Request.Message _ ->
                      if state.connected then
                          yield
                              (button (PanelButton.RetryAdmission id) "Retry admission" (fun () ->
                                  dispatch (ClientAction.RetryPending id)))
                      else
                          yield (text "Reconnect before sending this message again.")
                          yield (button PanelButton.Reconnect "Reconnect" (fun () -> dispatch ClientAction.Reconnect))
                  | _ -> ()

          yield (renderMenuHint frame "Esc back") ]
