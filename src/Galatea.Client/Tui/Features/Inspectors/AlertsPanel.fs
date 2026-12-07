namespace Galatea.Tui

open Galatea.Terminal

open PanelWidgets

module internal AlertsPanel =
    let view (context: PanelRenderContext<AlertsMsg>) (state: ClientSnapshot) panel dismiss dispatch =
        let button key label message =
            PanelWidgets.button context.scope key label (fun () -> context.dispatch message)

        let display =
            PanelWidgets.reader state panel context.palette context.width context.height dismiss dispatch ""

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
                yield button "dismiss-notice" "Hide notice" AlertsMsg.Hide

            if not otherSurfaces.IsEmpty then
                yield
                    (PanelWidgets.note context.palette ("Recovered drafts in " + String.concat ", " otherSurfaces + "."))

            for id, recovered in visible do
                yield (display (ReaderSlot.Recovered id) "Recovered message" recovered.editor.Text)

                yield
                    Ui.spans
                        Wrap
                        [
                            [
                                TerminalTheme.fieldLabelSpan context.palette "Delivery: "
                                Ui.span
                                    (safeDisplay recovered.admission.label)
                                    (TerminalTheme.foreground context.palette.Foreground)
                            ]
                        ]

                yield
                    buttons
                        [
                            button ("restore-recovered:" + id) "Restore to empty composer" (AlertsMsg.RestoreDraft id)
                            button ("copy-recovered:" + id) "Copy" (AlertsMsg.CopyDraft id)
                        ]

            if state.connected then
                for id in unconfirmed do
                    yield button ("retry-admission:" + id) "Retry message" (AlertsMsg.Retry id)
            elif not unconfirmed.IsEmpty then
                yield PanelWidgets.note context.palette "Reconnect before retrying unconfirmed messages."

            if state.reconnecting then
                yield PanelWidgets.note context.palette "Reconnecting…"

            elif not state.connected then
                yield button "reconnect" "Reconnect" AlertsMsg.Reconnect

        }
        |> PanelWidgets.sheet "Alerts" "Tab actions · Enter run"
