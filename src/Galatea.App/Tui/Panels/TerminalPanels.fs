namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal TerminalPanels =
    let rec private listRange (view: UiViewState) width (element: Element) =
        match element.Node with
        | ListBox spec ->
            let rows = UiMeasure.height element width

            if spec.Items.Length > rows then
                let top = view.ListTop(element.Key, spec, rows)
                Some(sprintf "%d–%d/%d" (top + 1) (min spec.Items.Length (top + rows)) spec.Items.Length)
            else
                None
        | Stack(_, children)
        | Flow children -> children |> List.tryPick (listRange view width)
        | Padded(left, right, _, _, child) -> listRange view (max 1 (width - left - right)) child
        | Painted(_, child)
        | Bordered(_, child)
        | Scroll child -> listRange view width child
        | _ -> None

    let render dispatch palette state (panel: ClientPanel) width height currentReader prepareReader =
        let bodyWidth =
            if panel.name = PanelKind.Reference then
                width
            else
                min 96 (max 1 (width - 4))

        let bodyHeight = max 1 (height - 2)

        let frame =
            { state = state
              panel = panel
              width = bodyWidth
              height = bodyHeight
              prepareReader = prepareReader
              currentReader = currentReader
              dispatch = dispatch
              palette = palette }

        let chrome =
            { frame with
                width = width
                height = height }

        let header =
            if panel.name = PanelKind.Reference then
                []
            else
                match panel.state with
                | PanelState.Sessions _ ->
                    let count =
                        panel.sessionPage
                        |> Option.map (fun page -> page.entries.Length)
                        |> Option.defaultValue 0

                    [ renderFilterHeading
                          chrome
                          "Sessions"
                          (Some(sprintf "%d items" count))
                          PanelField.SessionQuery
                          "/ search"
                          (fun () ->
                              renderDispatchMany
                                  frame
                                  [ ClientAction.SearchSessions None
                                    ClientAction.FocusPanelList PanelListSlot.Main ])
                          PanelListSlot.Main ]
                | PanelState.Tools ->
                    [ renderFilterHeading
                          chrome
                          "Allowed tools"
                          None
                          PanelField.CapabilityQuery
                          "/ filter"
                          (fun () ->
                              renderDispatchMany
                                  frame
                                  [ ClientAction.SearchCapabilities
                                    ClientAction.FocusPanelList PanelListSlot.Capabilities ])
                          PanelListSlot.Capabilities ]
                | PanelState.PathPicker picker ->
                    [ renderFilterHeading
                          chrome
                          ("Choose " + picker.target.label)
                          None
                          PanelField.PathFilter
                          "/ filter/path"
                          (fun () -> renderDispatch frame (ClientAction.PathPicker PathPickerAction.SubmitInput))
                          PanelListSlot.Main ]
                | PanelState.Settings settings -> [ SettingsPanel.heading chrome settings ]
                | PanelState.Profiles names ->
                    [ renderFilterHeading
                          chrome
                          "Profiles"
                          (Some(sprintf "%d items" names.Length))
                          PanelField.ProfileFilter
                          "/ filter"
                          (fun () -> renderDispatch frame (ClientAction.FocusPanelList PanelListSlot.Main))
                          PanelListSlot.Main ]
                | PanelState.Channels browser ->
                    [ renderFilterHeading
                          chrome
                          "Channels"
                          (Some(sprintf "%d items" browser.ids.Length))
                          PanelField.ChannelFilter
                          "/ filter"
                          (fun () -> renderDispatch frame (ClientAction.FocusPanelList PanelListSlot.Main))
                          PanelListSlot.Main ]
                | _ -> renderHeading chrome

        let body =
            match panel.state with
            | PanelState.QuickSetup(settings, dialect) -> DetailPanels.quickSetup frame settings dialect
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
            | PanelState.Sessions browser -> SessionsPanel.view frame browser
            | PanelState.Search page -> HistorySearchPanel.view frame page
            | PanelState.PromptHistory -> PromptHistoryPanel.view frame
            | PanelState.Settings settings -> SettingsPanel.view frame settings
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
            | PanelState.ModelPicker(destination, _, _, customProvider) ->
                ModelPickerPanel.view frame destination customProvider
            | PanelState.Tools -> ToolsPanel.view frame

        let reference = body
        let hintKey = panel.name.key + ":keybar-hint"

        let body, hint =
            match List.tryLast body with
            | Some { Key = key; Node = Label(lines, _) } when key = hintKey ->
                List.take (body.Length - 1) body, (lines |> List.collect id |> List.map _.Text |> String.concat "")
            | _ ->
                body,
                (match panel.name with
                 | PanelKind.Context -> "c compact now · t manage tools · Esc close"
                 | PanelKind.QuickSetup -> "↑↓ field · ←→ dialect · Enter/Ctrl+S save · Esc cancel"
                 | PanelKind.Btw -> "Esc close"
                 | PanelKind.Question -> "↑↓ select · Enter answer · Esc cancel"
                 | PanelKind.Rewind -> "↑↓ prompt · Enter rewind · Esc cancel"
                 | PanelKind.Rename -> "Enter rename · Esc cancel"
                 | _ -> "↑↓ select · Enter open · Esc close")

        let body, actions =
            match List.tryLast body with
            | Some bar when bar.Key = panel.name.key + ":actions" -> List.take (body.Length - 1) body, [ bar ]
            | _ -> body, []

        let inset content =
            content
            |> Ui.fixedWidth bodyWidth
            |> fun content -> Ui.horizontal [ content; Ui.empty |> Ui.fillWidth ]
            |> Ui.pad 2 2 0 0

        let actions = actions |> List.map inset
        let actionHeight = actions |> List.sumBy (fun bar -> UiMeasure.height bar width)

        let body =
            Ui.vertical
                [ yield! renderMissingMetadata frame
                  if panel.name <> PanelKind.PathPicker then
                      for notice in Option.toList panel.notice do
                          yield mutedNote frame notice
                  yield! body ]
            |> inset

        let total = UiMeasure.height body width
        let key = PanelControlKey.scroll panel.name PanelScroll.Content

        let height =
            if TerminalLayout.isDockedGate panel.name then
                min height (total + actionHeight + 2)
            else
                height

        let bodyHeight = max 1 (height - actionHeight - 2)

        let content =
            body
            |> Ui.scroll
            |> Ui.focusable
            |> Ui.skipVertical
            |> Ui.key key
            |> Ui.fill
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings

                TerminalKeys.bindAction bindings KeyActionId.PanelDismiss (fun () ->
                    renderDispatch frame ClientAction.Escape)

                if panel.name = PanelKind.Context then
                    bindings.Bind("C", fun () -> renderDispatch frame (ClientAction.CompactContext None))
                    bindings.Bind("T", fun () -> renderDispatch frame ClientAction.BrowseTools))

        let range =
            if total > bodyHeight then
                let bounds =
                    { X = 0
                      Y = 0
                      Width = width
                      Height = bodyHeight }

                let arranged =
                    UiLayout.arrange
                        state.interaction.terminal.View
                        state.interaction.terminal.FocusedKey
                        content
                        bounds
                        bounds

                let top = arranged.Bounds.Y - arranged.Children.Head.Bounds.Y
                sprintf "%d–%d/%d" (top + 1) (min total (top + bodyHeight)) total
            else
                listRange state.interaction.terminal.View width body |> Option.defaultValue ""

        if panel.name = PanelKind.Reference then
            Ui.vertical reference |> Ui.fillWidth
        else
            Ui.vertical
                [ yield! header
                  yield content
                  yield! actions
                  if panel.name <> PanelKind.Reference then
                      yield renderRule chrome hint range |> Ui.key (panel.name.key + ":keybar") ]
            |> Ui.fixedHeight height
            |> Ui.inRegion FocusRegion.Panel
            |> Ui.focusScope
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings

                TerminalKeys.bindAction bindings KeyActionId.PanelDismiss (fun () ->
                    renderDispatch frame ClientAction.Escape)

                match panel.state with
                | PanelState.Rename ->
                    TerminalKeys.bind bindings "Ctrl+S" (fun () ->
                        renderDispatch frame ClientAction.SubmitSessionTitle)
                | PanelState.ChannelDetail(ChannelDetail.Create _ | ChannelDetail.Manage _) ->
                    TerminalKeys.bind bindings "Ctrl+S" (fun () ->
                        renderDispatch frame (ClientAction.Channel ChannelAction.Save))
                | PanelState.QuickSetup _ ->
                    TerminalKeys.bind bindings "Ctrl+S" (fun () -> renderDispatch frame ClientAction.SaveQuickSetup)
                | PanelState.SettingsDetail((SettingsDetail.Collection _ | SettingsDetail.SessionProfile _), _) -> ()
                | PanelState.SettingsDetail _
                | PanelState.ProfileDetail(ProfileDetail.New | ProfileDetail.Edit _) ->
                    TerminalKeys.bind bindings "Ctrl+S" (fun () ->
                        renderDispatch frame (ClientAction.Detail DetailAction.Save))
                | _ -> ()

                if panel.name = PanelKind.Question && (ClientChannels.questions state).Length > 1 then
                    for key, delta in [ Key.Left, -1; Key.Right, 1 ] do
                        bindings.Bind(
                            KeyPress.Of key,
                            fun () -> renderDispatch frame (ClientAction.ChannelQuestion delta)
                        )

                if panel.name = PanelKind.PathPicker then
                    for key, action in
                        [ "Alt+Left", PathPickerAction.Back
                          "Alt+[", PathPickerAction.Back
                          "Alt+Right", PathPickerAction.Forward
                          "Alt+]", PathPickerAction.Forward
                          "Alt+Home", PathPickerAction.Home
                          "Alt+H", PathPickerAction.ToggleHidden
                          "Alt+A", PathPickerAction.ToggleAllFiles ] do
                        bindings.Bind(key, fun () -> renderDispatch frame (ClientAction.PathPicker action)))
