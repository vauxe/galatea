namespace Galatea.Tui

open System
open System.Collections.Generic
open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal NoticePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame

        let content = ClientState.noticeDetails state

        let visible, hidden =
            state.recoveredDrafts
            |> List.partition (fun (_, draft) -> ClientDrafts.visibleRecovery draft state)

        let otherSurfaces =
            hidden
            |> List.map (fun (_, draft) ->
                match draft.surface with
                | ActiveSurface.Channel cid -> "channel " + state.channels[cid].snapshot.title
                | ActiveSurface.Session _ -> "other chats")
            |> List.distinct

        PanelContent.build {

            yield (button PanelButton.DismissNotice "Hide notice" (fun () -> dispatch ClientAction.DismissNotice))

            yield (display ReaderSlot.Summary "Notice" content)

            if not otherSurfaces.IsEmpty then
                yield (mutedNote frame ("Recovered drafts in " + String.concat ", " otherSurfaces + "."))

            for id, recovered in visible do
                yield (display (ReaderSlot.Recovered id) "Recovered message" recovered.editor.Text)

                yield (text (sprintf "Delivery: %s" recovered.admission.label))

                yield
                    (button (PanelButton.RestoreRecovered id) "Restore to empty composer" (fun () ->
                        dispatch (ClientAction.RestoreRecovered id)))

                yield
                    (button (PanelButton.CopyRecovered id) "Copy" (fun () -> dispatch (ClientAction.CopyRecovered id)))

            for KeyValue(id, pending) in state.pending do
                if
                    state.activeChannel.IsNone
                    && pending.target = state.selected
                    && ClientState.admissionUnknown id state
                then
                    match pending.request with
                    | Request.Message _ ->
                        if state.connected then
                            yield
                                (button (PanelButton.RetryAdmission id) "Retry message" (fun () ->
                                    dispatch (ClientAction.RetryPending id)))
                        else
                            yield (text "Reconnect before sending this message again.")
                            yield (button PanelButton.Reconnect "Reconnect" (fun () -> dispatch ClientAction.Reconnect))
                    | _ -> ()

            yield (renderMenuHint frame "Tab actions · Enter run · Esc close")
        }

module internal RenamePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let dispatch = renderDispatch frame
        let draft = renderDraftFor frame PanelField.SessionTitle
        let button = renderButton frame

        let renameSession () =
            dispatch (ClientAction.SubmitSessionTitle)

        PanelContent.build {

            yield
                (text (
                    "Current Session: "
                    + (ClientState.selectedSession state
                       |> Option.map SessionDisplay.snapshot
                       |> Option.defaultValue "New session")
                ))

            yield (renderEntryAccept frame "Title" PanelField.SessionTitle draft renameSession)
            yield (button PanelButton.Rename "Rename" renameSession)
            yield renderMenuHint frame "Enter rename · Esc cancel"
        }

module internal ClosePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let button = renderButton frame
        let dispatch = renderDispatch frame

        PanelContent.build {

            yield (renderKvGrid frame [ "Session", emphasized (ClientChrome.identity 48 state) ])
            yield (mutedNote frame "Stops active work and child Sessions; conversation history stays saved.")

            yield
                (button PanelButton.CloseSession "Close Session" (fun () -> dispatch ClientAction.ConfirmCloseSession))

            yield (renderMenuHint frame "Enter confirm · Esc cancel")
        }

module internal LeavePanel =
    let view (frame: PanelRenderFrame) =
        let button = renderButton frame
        let dispatch = renderDispatch frame

        PanelContent.build {

            Ui.wrapped "Background tasks are still running."
            Ui.wrapped "Reattach later with galatea attach."
            Ui.wrapped "Stopping tasks also stops the host and disconnects other windows."

            buttons
                [ button PanelButton.KeepWork "Leave running" (fun () -> dispatch (ClientAction.Leave false))
                  button PanelButton.StopWork "Stop tasks & exit" (fun () -> dispatch (ClientAction.Leave true)) ]

            renderMenuHint frame "Enter confirm · Esc cancel"
        }
