namespace Galatea.Tui

open Galatea.Terminal

open PanelWidgets

module internal AlertsPanel =
    let view (context: PanelRenderContext<AlertsMsg>) (state: ClientSnapshot) panel dismiss dispatch =
        let button key label message =
            PanelWidgets.button context.scope key label (fun () -> context.dispatch message)

        let display =
            PanelWidgets.reader state panel context.palette context.width context.height dismiss dispatch ""

        let note value =
            Ui.spans Wrap [ [ TerminalTheme.secondary context.palette (safeDisplay value) ] ]

        let content = ClientState.noticeDetails state

        let visible, hidden =
            state.recoveredDrafts
            |> List.partition (fun (_, draft) -> ClientDrafts.visibleRecovery draft state)

        let otherSurfaces =
            hidden
            |> List.map (fun (_, draft) ->
                match draft.surface with
                | ActiveSurface.Channel cid -> "room " + state.channels[cid].snapshot.title
                | ActiveSurface.Session _ -> "other chats")
            |> List.distinct

        PanelContent.build {

            yield button "dismiss-notice" "Hide notice" AlertsMsg.Hide

            yield (display ReaderSlot.Summary "Notice" content)

            if not otherSurfaces.IsEmpty then
                yield (note ("Recovered drafts in " + String.concat ", " otherSurfaces + "."))

            for id, recovered in visible do
                yield (display (ReaderSlot.Recovered id) "Recovered message" recovered.editor.Text)

                yield (text (sprintf "Delivery: %s" recovered.admission.label))

                yield button ("restore-recovered:" + id) "Restore to empty composer" (AlertsMsg.RestoreDraft id)

                yield button ("copy-recovered:" + id) "Copy" (AlertsMsg.CopyDraft id)

            for KeyValue(id, pending) in state.pending do
                if (ClientState.unconfirmedText state id pending).IsSome then
                    if state.connected then
                        yield button ("retry-admission:" + id) "Retry message" (AlertsMsg.Retry id)
                    else
                        yield (text "Reconnect before sending this message again.")

            if
                not state.connected
                && (state.pending
                    |> Map.exists (fun id pending -> (ClientState.unconfirmedText state id pending).IsSome))
            then
                yield button "reconnect" "Reconnect" AlertsMsg.Reconnect

        }
        |> PanelWidgets.sheet "Alerts" "Tab actions · Enter run"
