namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal TerminalPanels =
    let isSelfScrolling name =
        name = PanelKind.Sessions
        || name = PanelKind.Question
        || name = PanelKind.Rewind
        || name = PanelKind.Item
        || name = PanelKind.Diagnostics

    let render dispatch palette state (panel: ClientPanel) width height currentReader prepareReader =
        let frame =
            { state = state
              panel = panel
              width = width
              height = height
              prepareReader = prepareReader
              currentReader = currentReader
              dispatch = dispatch
              palette = palette }

        let header =
            if panel.name = PanelKind.PromptHistory || panel.name = PanelKind.Help then
                []
            else
                renderHeading frame @ renderMissingMetadata frame

        let body =
            match panel.state with
            | PanelState.Reference _ -> ReferencePanel.view frame
            | PanelState.Question question -> QuestionPanel.view frame question
            | PanelState.Item _
            | PanelState.Diagnostics _ -> ItemPanel.view frame
            | PanelState.Notice -> NoticePanel.view frame
            | PanelState.Status -> StatusPanel.view frame
            | PanelState.Context breakdown -> ContextPanel.view frame breakdown
            | PanelState.Btw(question, answer) ->
                [ yield Ui.wrapped (DisplayText.sanitize true None question)
                  for text in Option.toList answer -> Ui.wrapped (DisplayText.sanitize true None text) ]
            | PanelState.Help ->
                [ ShortcutTray.render
                      palette
                      width
                      height
                      (TerminalLayout.shortcutRows width height)
                      state
                      panel
                      dispatch ]
            | PanelState.Rename -> RenamePanel.view frame
            | PanelState.Sessions browser -> SessionsPanel.view frame header browser
            | PanelState.Search page -> HistorySearchPanel.view frame page
            | PanelState.PromptHistory -> PromptHistoryPanel.view frame
            | PanelState.Settings(settings, _, _) -> SettingsPanel.view frame settings
            | PanelState.SettingsDetail(detail, settings) -> DetailPanels.settings frame detail settings
            | PanelState.Channels browser -> ChannelPanels.browser frame browser
            | PanelState.ChannelDetail detail -> ChannelPanels.detail frame detail
            | PanelState.Profiles names -> DetailPanels.profiles frame names
            | PanelState.ProfileDetail detail -> DetailPanels.profile frame detail
            | PanelState.PathPicker picker -> PathPickerPanel.view frame picker
            | PanelState.Rewind -> RewindPanel.view frame
            | PanelState.Close -> ClosePanel.view frame
            | PanelState.Leave -> LeavePanel.view frame
            | PanelState.Call id -> CallPanel.view frame id
            | PanelState.ModelPicker(_, effort, customProvider) -> ModelPickerPanel.view frame effort customProvider
            | PanelState.Tools -> ToolsPanel.view frame

        let cycleDeck delta =
            let deck = InspectorDeck.tabs

            deck
            |> Array.tryFindIndex (fun (kind, _) -> kind = panel.name)
            |> Option.iter (fun index ->
                let next, _ = deck[(index + delta + deck.Length) % deck.Length]
                renderDispatch frame (ClientAction.SwitchPanel next))

        let content =
            Ui.vertical (header @ body)
            |> Ui.fillWidth
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings

                let navigate delta =
                    if panel.name = PanelKind.PathPicker then
                        let action =
                            if delta < 0 then
                                PathPickerAction.Back
                            else
                                PathPickerAction.Forward

                        renderDispatch frame (ClientAction.PathPicker action)
                    else
                        cycleDeck delta

                if panel.name = PanelKind.Question && (ClientChannels.questions state).Length > 1 then
                    for key, delta in [ Key.Left, -1; Key.Right, 1 ] do
                        bindings.Bind(
                            KeyPress.Of key,
                            fun () -> renderDispatch frame (ClientAction.ChannelQuestion delta)
                        )

                bindings.Bind("Alt+Left", fun () -> navigate -1)
                bindings.Bind("Alt+Right", fun () -> navigate 1)
                bindings.Bind("Alt+[", fun () -> navigate -1)
                bindings.Bind("Alt+]", fun () -> navigate 1)

                if panel.name = PanelKind.PathPicker then
                    let browse (key: string) action =
                        bindings.Bind(key, fun () -> renderDispatch frame (ClientAction.PathPicker action))

                    browse "Alt+Home" PathPickerAction.Home
                    browse "Alt+H" PathPickerAction.ToggleHidden
                    browse "Alt+A" PathPickerAction.ToggleAllFiles)


        if isSelfScrolling panel.name then
            content
            |> Ui.scroll
            |> Ui.key (PanelControlKey.scroll panel.name PanelScroll.Content)
        else
            content
