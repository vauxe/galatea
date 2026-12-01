namespace Galatea.Tui

open Galatea.Terminal

module internal PanelView =
    let prepare dispatch palette terminalLink (state: ClientSnapshot) (panel: ClientPanel) width height =
        let scoped action =
            dispatch (ClientAction.PanelGesture(panel.scope, [ action ]))

        let dismiss () = scoped ClientAction.Escape

        let send message =
            dispatch (ClientAction.PanelMessage(panel.scope, message))

        let read slot action = send (PanelMsg.Read(slot, action))

        let context wrap =
            { scope = panel.keyScope
              dispatch = wrap >> send
              palette = palette
              width = PanelChrome.bodyWidth width
              height = max 1 (height - 2) }

        let render loadingOnly showCondition (presentation: PanelPresentation) =
            let loading =
                if panel.requestId.IsSome then
                    [ TerminalTheme.secondary palette " · Loading…" ]
                else
                    []

            let header =
                match presentation.header with
                | PanelHeader.Title(title, summary) ->
                    let prefix =
                        match state.coveredPanels with
                        | (parent, _) :: _ when parent.name = PanelKind.Settings -> "Config · "
                        | _ -> ""

                    let suffix =
                        (if loadingOnly then
                             loading
                         else
                             PanelWidgets.headingFeedback palette state showCondition panel.notice loading)
                        |> List.map _.Text
                        |> String.concat ""

                    PanelHeader.Title(prefix + title + suffix, summary)
                | header -> header

            let body =
                [ for notice in Option.toList panel.notice do
                      yield Ui.spans Wrap [ [ TerminalTheme.secondary palette (PanelWidgets.safeDisplay notice) ] ]
                  yield! presentation.body ]

            let retry =
                state.interaction.frameCopyRetry
                |> Option.filter (fun (target, _) -> target = state.active.target)
                |> Option.map (fun _ () -> scoped ClientAction.RetryFrameCopy)

            let element =
                PanelChrome.render
                    panel.keyScope
                    palette
                    width
                    height
                    state.interaction.terminal
                    (ClientActions.panelEscapeLabel state panel)
                    dismiss
                    (ClientAction.Copy >> scoped)
                    (ClientAction.CopySelection >> scoped)
                    retry
                    { presentation with
                        header = header
                        body = body }

            { element = element
              readers = presentation.readers }

        let frame =
            { state = state
              panel = panel
              terminalLink = terminalLink
              width = PanelChrome.bodyWidth width
              height = max 1 (height - 2)
              dispatch = dispatch
              palette = palette }

        match panel.state with
        | PanelPage.Workspace local -> Workspace.presentation frame width local |> render false true
        | PanelPage.RoomEditor local -> RoomEditor.presentation frame local |> render false true
        | PanelPage.Question local -> Question.presentation frame width local |> render false true
        | PanelPage.Settings local -> SettingsPanel.presentation frame width local.settings |> render false true
        | PanelPage.SettingsDetail local ->
            ConfigDetailPanel.presentation frame local.detail local.settings
            |> render false true
        | PanelPage.QuickSetup local ->
            QuickSetupView.presentation frame local.settings local.preset
            |> render false true
        | PanelPage.ModelPicker local -> ModelPicker.presentation frame local |> render false true
        | PanelPage.BackdropDim _ -> BackdropDimPanel.presentation frame |> render false true
        | PanelPage.ChoicePicker picker ->
            ChoicePickerView.view (context PanelMsg.ChoicePicker) picker
            |> render false true
        | PanelPage.Profiles local -> Profiles.listPresentation frame width local.names |> render false true
        | PanelPage.ProfileDetail local -> Profiles.detailPresentation frame local.mode |> render false true
        | PanelPage.PathPicker picker ->
            PathPickerView.view
                (context PanelMsg.PathPicker)
                width
                state.focusOrigin.key
                dismiss
                (ClientAction.Copy >> scoped)
                picker
            |> render false true
        | PanelPage.Tools _ -> ToolsView.presentation frame width |> render false true
        | PanelPage.Status local -> StatusPanel.view (context PanelMsg.Status) state local |> render false true
        | PanelPage.Rename local ->
            let session =
                ClientState.selectedSession state
                |> Option.map SessionDisplay.snapshot
                |> Option.defaultValue "New session"

            Dialogs.Rename.view (context PanelMsg.Rename) session local |> render false true
        | PanelPage.Close ->
            Dialogs.Close.view (context PanelMsg.Close) (ClientChrome.identity 48 state)
            |> render false true
        | PanelPage.Leave -> Dialogs.Leave.view (context PanelMsg.Leave) |> render false true
        | PanelPage.Context local ->
            ContextPanel.view (context PanelMsg.Context) state panel.requestId.IsSome local
            |> render false true
        | PanelPage.Call local ->
            CallPanel.view palette (PanelChrome.bodyWidth width) (max 1 (height - 2)) state panel dismiss read local
            |> render false true
        | PanelPage.Item local ->
            ItemPanel.view (context PanelMsg.Item) state panel dismiss read local
            |> render false true
        | PanelPage.Alerts ->
            AlertsPanel.view (context PanelMsg.Alerts) state panel dismiss read
            |> render false false
        | PanelPage.Rewind local -> Rewind.view (context PanelMsg.Rewind) state local |> render false true
        | PanelPage.Search local ->
            Search.view (context PanelMsg.Search) panel.requestId.IsSome dismiss (ClientAction.Copy >> scoped) local
            |> render false true
        | PanelPage.Btw local -> Dialogs.Btw.view local |> render panel.requestId.IsSome true

    let render dispatch palette terminalLink state panel width height =
        (prepare dispatch palette terminalLink state panel width height).element
