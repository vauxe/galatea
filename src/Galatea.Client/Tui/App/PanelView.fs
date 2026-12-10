namespace Galatea.Tui

open Galatea.Terminal

module internal PanelView =
    let prepare dispatch palette terminalLink (state: ClientSnapshot) (panel: ClientPanel) width height =
        let scoped action =
            dispatch (ClientAction.PanelGesture(panel.scope, [ action ]))

        let dismiss () = scoped ClientAction.Escape

        let send message =
            dispatch (ClientAction.PanelMessage(panel.scope, message))

        let discoveryActivity = ModelPicker.discoveryActivity panel state

        let request =
            PanelRouter.activeRequest state panel
            |> Option.bind state.pending.TryFind
            |> Option.map _.request

        let activities =
            [
                for pending in Option.toList request do
                    let activity = PanelWidgets.requestActivity pending

                    if activity <> "Loading…" || discoveryActivity.IsNone then
                        yield activity

                yield! Option.toList discoveryActivity

                match panel.state with
                | PanelPage.Settings _
                | PanelPage.BackdropDim _ when state.preferencesPending.IsSome || ClientRequests.savingDefaults state ->
                    yield "Saving…"
                | _ -> ()
            ]
            |> List.distinct

        let alerts, transient =
            PanelWidgets.statusFeedback palette state (panel.name <> PanelKind.Notice) panel.notice

        let footerStatus =
            (List.map (TerminalTheme.secondary palette) activities @ Option.toList transient)
            |> PanelWidgets.separateStatus palette

        let notices =
            [
                for notice in Option.toList panel.notice do
                    let tone =
                        match notice with
                        | PanelNotice.Info _ -> palette.Muted
                        | PanelNotice.Attention _ -> palette.Attention

                    yield
                        Ui.spans
                            Wrap
                            [
                                [
                                    Ui.span (PanelWidgets.safeDisplay notice.text) (TerminalTheme.foreground tone)
                                ]
                            ]
            ]

        let status =
            alerts
            |> PanelWidgets.separateStatus palette
            |> PanelChrome.statusStrip panel.keyScope width height

        let occupied = status |> List.sumBy (fun row -> UiMeasure.height row width)
        let bodyWidth = PanelChrome.bodyWidth width
        let noticeRows = notices |> List.sumBy (fun row -> UiMeasure.height row bodyWidth)
        let bodyHeight = max 1 (height - 2 - occupied - noticeRows)

        let context dispatch =
            {
                scope = panel.keyScope
                dispatch = dispatch
                palette = palette
                width = bodyWidth
                height = bodyHeight
            }

        let render (presentation: PanelPresentation) =
            let header =
                match presentation.header with
                | PanelHeader.Title(title, summary) ->
                    let prefix =
                        match state.coveredPanels with
                        | (parent, _) :: _ when parent.name = PanelKind.Settings -> "Config · "
                        | _ -> ""

                    PanelHeader.Title(prefix + title, summary)
                | header -> header

            let retry =
                state.interaction.frameCopyRetry
                |> Option.filter (fun (target, _) -> target = state.active.target)
                |> Option.map (fun _ () -> scoped ClientAction.RetryFrameCopy)

            let element =
                PanelChrome.render
                    panel.keyScope
                    panel.state.surface
                    palette
                    width
                    height
                    state.interaction.terminal
                    (ClientActions.panelEscapeLabel state panel)
                    dismiss
                    (ClientAction.Copy >> scoped)
                    (ClientAction.CopySelection >> scoped)
                    retry
                    status
                    footerStatus
                    { presentation with
                        header = header
                        body = notices @ presentation.body
                    }

            {
                element = element
                readers = presentation.readers
            }

        let frame =
            {
                state = state
                panel = panel
                request = request
                terminalLink = terminalLink
                width = bodyWidth
                height = bodyHeight
                dispatch = dispatch
                palette = palette
            }

        match panel.state with
        | PanelPage.Setup _ -> invalidOp "The stage renders fullscreen panels."
        | PanelPage.Hub local -> Hub.presentation frame width local |> render
        | PanelPage.GroupEditor local -> GroupEditor.presentation frame local |> render
        | PanelPage.Question local -> Question.presentation frame width local |> render
        | PanelPage.Settings local -> SettingsPanel.presentation frame width local |> render
        | PanelPage.SettingsDetail local -> ConfigDetailPanel.presentation frame local |> render
        | PanelPage.ModelPicker local -> ModelPicker.presentation frame local |> render
        | PanelPage.BackdropDim _ -> BackdropDimPanel.presentation frame |> render
        | PanelPage.ChoicePicker picker ->
            ChoicePickerView.view (context (PanelMsg.ChoicePicker >> send)) picker |> render
        | PanelPage.Profiles local -> Profiles.listPresentation frame width local |> render
        | PanelPage.ProfileDetail local -> Profiles.detailPresentation frame local.mode |> render
        | PanelPage.PathPicker picker ->
            PathPickerView.view
                (context (PanelMsg.PathPicker >> send))
                width
                state.focusOrigin.key
                dismiss
                (ClientAction.Copy >> scoped)
                picker
            |> render
        | PanelPage.Tools local -> ToolsView.presentation frame width local |> render
        | PanelPage.Status local -> StatusPanel.view frame state request.IsSome local |> render
        | PanelPage.Rename local ->
            let session =
                ClientState.selectedSession state
                |> Option.map SessionDisplay.snapshot
                |> Option.defaultValue "New session"

            Dialogs.Rename.view
                (context (PanelMsg.Rename >> send))
                (fun () -> scoped ClientAction.RenameSession)
                (ClientAction.Copy >> scoped)
                dismiss
                session
                local
            |> render
        | PanelPage.Close ->
            Dialogs.Close.view (context scoped) ClientAction.CloseSession (ClientChrome.identity 48 state)
            |> render
        | PanelPage.Leave -> Dialogs.Leave.view (context scoped) ClientAction.Leave |> render
        | PanelPage.Context local -> ContextPanel.view frame state request.IsSome local |> render
        | PanelPage.Call local -> CallPanel.view frame local |> render
        | PanelPage.Item local -> ItemPanel.view frame local |> render
        | PanelPage.Alerts -> AlertsPanel.view frame |> render
        | PanelPage.Rewind local -> Rewind.view frame local |> render
        | PanelPage.Search local -> Search.view frame request.IsSome local |> render
        | PanelPage.Btw local -> Dialogs.Btw.view local |> render
