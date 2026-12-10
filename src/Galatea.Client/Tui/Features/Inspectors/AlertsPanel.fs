namespace Galatea.Tui

open Galatea.Terminal

open PanelWidgets

module internal AlertsPanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state

        let button key label action =
            PanelWidgets.button frame.panel.keyScope key label (fun () -> renderDispatch frame action)

        let display = PanelWidgets.reader frame ""

        let unconfirmed =
            state.pending
            |> Map.toList
            |> List.choose (fun (id, pending) ->
                ClientState.unconfirmedText state id pending |> Option.map (fun _ -> id))

        let visible, hidden =
            state.recoveredDrafts
            |> List.partition (fun (_, draft) -> ClientDrafts.visibleRecovery draft state)

        let otherSurfaces =
            hidden
            |> List.map (fun (_, draft) ->
                match draft.surface with
                | ActiveSurface.Group cid ->
                    "group "
                    + (state.groupView cid
                       |> Option.map (fun view -> view.snapshot.title)
                       |> Option.defaultValue cid)
                | ActiveSurface.Session _ -> "other chats")
            |> List.distinct

        PanelContent.build {

            yield display ReaderSlot.Summary "" (ClientState.noticeDetails state)

            if state.feedback.notice.IsSome then
                yield button "dismiss-notice" "Hide notice" ClientAction.DismissNotice

            if not otherSurfaces.IsEmpty then
                yield
                    (PanelWidgets.note frame.palette ("Recovered drafts in " + String.concat ", " otherSurfaces + "."))

            for id, recovered in visible do
                yield (display (ReaderSlot.Recovered id) "Recovered message" recovered.editor.Text)

                yield
                    Ui.spans
                        Wrap
                        [
                            [
                                TerminalTheme.fieldLabelSpan frame.palette "Delivery: "
                                Ui.span
                                    (safeDisplay recovered.admission.label)
                                    (TerminalTheme.foreground frame.palette.Foreground)
                            ]
                        ]

                yield
                    buttons
                        [
                            button
                                ("restore-recovered:" + id)
                                "Restore to empty composer"
                                (ClientAction.RestoreRecovered id)
                            button ("copy-recovered:" + id) "Copy" (ClientAction.CopyRecovered id)
                        ]

            if state.connected then
                for id in unconfirmed do
                    yield button ("retry-admission:" + id) "Retry message" (ClientAction.RetryPending id)
            elif not unconfirmed.IsEmpty then
                yield PanelWidgets.note frame.palette "Reconnect before retrying unconfirmed messages."

            if state.reconnecting then
                yield PanelWidgets.note frame.palette "Reconnecting…"

            elif not state.connected then
                yield button "reconnect" "Reconnect" ClientAction.Reconnect

        }
        |> PanelWidgets.present (PanelHeader.Title("Alerts", "")) "Tab actions · Enter run" ignore
