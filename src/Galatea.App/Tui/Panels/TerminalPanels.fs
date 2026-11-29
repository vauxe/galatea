namespace Galatea.Tui

open System
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

module internal TerminalPanels =
    let prepare dispatch palette terminalLink state (panel: ClientPanel) width height =
        let bodyWidth =
            if panel.name = PanelKind.Reference then
                width
            else
                min 96 (max 1 (width - 4))

        let frame =
            { state = state
              panel = panel
              terminalLink = terminalLink
              width = bodyWidth
              height = max 1 (height - 2)
              dispatch = dispatch
              palette = palette }

        let chrome =
            { frame with
                width = width
                height = height }

        let content =
            match panel.state with
            | PanelState.QuickSetup(settings, preset) ->
                DetailPanels.quickSetup frame settings preset |> PanelContent.elements
            | PanelState.Reference _ -> ReferencePanel.view frame |> PanelContent.elements
            | PanelState.Question question -> QuestionPanel.view frame question
            | PanelState.Item _
            | PanelState.Diagnostics _ -> ItemPanel.view frame
            | PanelState.Notice -> NoticePanel.view frame
            | PanelState.Status -> StatusPanel.view frame |> PanelContent.elements
            | PanelState.Context breakdown -> ContextPanel.view frame breakdown
            | PanelState.Btw(question, answer) ->
                PanelContent.elements
                    [ yield Ui.wrapped (DisplayText.sanitize true None question)
                      for text in Option.toList answer -> Ui.wrapped (DisplayText.sanitize true None text) ]
            | PanelState.Help -> PanelContent.empty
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
            | PanelState.ModelPicker(_, _, customProvider, saveDefault) ->
                ModelPickerPanel.view frame customProvider saveDefault
            | PanelState.ChoicePicker picker -> SettingsPanel.choicePicker frame picker
            | PanelState.BackdropDim -> SettingsPanel.backdropDim frame
            | PanelState.Tools -> ToolsPanel.view frame

        let view =
            { title = panelTitle frame
              presentation = content }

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
                | _ -> renderHeading chrome view.title

        let metadata =
            let bounds =
                { Rect.Empty with
                    Width = bodyWidth
                    Height = frame.height }

            let terminal = state.interaction.terminal

            UiLayout.arrange
                terminal.View
                terminal.FocusedKey
                (Ui.vertical (header @ view.presentation.body))
                bounds
                bounds
            |> UiLayout.controlMetadata terminal.View

        let copy =
            let selections =
                [ for key, text in snd metadata do
                      yield key, ClientAction.Copy text
                  for KeyValue(key, reader) in view.presentation.readers do
                      if reader.Selection.IsSome && reader.SelectedText <> "" then
                          match key with
                          | ReaderKey.Panel(_, kind, slot) ->
                              yield PanelControlKey.display kind slot, ClientAction.CopySelection key
                          | _ -> () ]

            selections
            |> List.tryFind (fun (key, _) -> state.focusOrigin.key = Some key)
            |> Option.orElseWith (fun () -> List.tryHead selections)
            |> Option.map (fun (key, action) ->
                renderHintButton palette (key + ":copy-selection") "Copy selection" (fun () ->
                    renderDispatch frame action))

        let retry = ClientChrome.frameCopyRetry palette state dispatch
        let controls = renderEscape chrome :: (Option.toList copy @ Option.toList retry)
        let reserved = List.sumBy UiMeasure.width controls
        let wrappedControls = Ui.flow controls

        let keybarHeight =
            if reserved <= width then
                1
            else
                UiMeasure.height wrappedControls width

        let reference = view.presentation.body
        let body = view.presentation.body
        let actions = view.presentation.footer

        let hint =
            view.presentation.hint
            |> Option.defaultValue (
                match panel.name with
                | PanelKind.Context -> "c compact now · t manage tools · Esc close"
                | PanelKind.QuickSetup -> "↑↓ field · ←→ preset · Enter/Ctrl+S save · Esc cancel"
                | PanelKind.Btw -> "Esc close"
                | PanelKind.Question -> "↑↓ select · Enter answer · Esc cancel"
                | PanelKind.Rewind -> "↑↓ prompt · Enter rewind · Esc cancel"
                | PanelKind.Rename -> "Enter rename · Esc cancel"
                | _ -> "↑↓ select · Enter open · Esc close"
            )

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

        let headerHeight =
            header |> List.sumBy (fun element -> UiMeasure.height element width)

        let height =
            if TerminalLayout.isDockedGate panel.name then
                min height (total + actionHeight + headerHeight + keybarHeight)
            else
                height

        let visibleActions =
            min actionHeight (max 0 (height - headerHeight - 1 - keybarHeight))

        let bodyHeight = max 1 (height - visibleActions - headerHeight - keybarHeight)

        let actions =
            if visibleActions = actionHeight then
                actions
            elif visibleActions = 0 then
                []
            else
                [ Ui.vertical actions
                  |> Ui.scroll
                  |> Ui.key (panel.name.key + ":action-scroll")
                  |> Ui.fixedHeight visibleActions ]

        let keybar =
            let hint =
                hint.Split(" · ", StringSplitOptions.None)
                |> Array.filter (fun part -> not (part.StartsWith("Esc ", StringComparison.OrdinalIgnoreCase)))
                |> String.concat " · "

            fun range ->
                let bar =
                    if reserved > width then
                        wrappedControls
                    else
                        let status =
                            if range <> "" && TextWidth.measure range + 2 <= width - reserved then
                                " " + range + " "
                            else
                                ""

                        let cols = width - reserved - TextWidth.measure status

                        Ui.horizontal
                            [ yield renderRule { chrome with width = cols } hint "" |> Ui.fillWidth
                              if status <> "" then
                                  yield text status |> Ui.fixedWidth (TextWidth.measure status)
                              yield! controls ]

                bar |> Ui.key (panel.name.key + ":keybar") |> Ui.fixedHeight keybarHeight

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
                    ContextPanel.bindControls frame bindings)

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
                fst metadata
                |> List.tryHead
                |> Option.map (fun (first, last, count) -> sprintf "%d–%d/%d" first last count)
                |> Option.defaultValue ""

        let element =
            if panel.name = PanelKind.Reference then
                Ui.vertical
                    [ Ui.vertical reference |> Ui.scroll |> Ui.key key |> Ui.fillHeight
                      if reserved <= width then
                          Ui.horizontal controls |> Ui.fixedHeight 1
                      else
                          wrappedControls |> Ui.fixedHeight keybarHeight ]
                |> Ui.fillWidth
            else
                Ui.vertical [ yield! header; yield content; yield! actions; yield keybar range ]
                |> Ui.fixedHeight height
                |> Ui.inRegion FocusRegion.Panel
                |> Ui.focusScope
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureNavigation bindings

                    TerminalKeys.bindAction bindings KeyActionId.PanelDismiss (fun () ->
                        renderDispatch frame ClientAction.Escape)

                    match panel.state with
                    | PanelState.Context _ -> ContextPanel.bindControls frame bindings
                    | PanelState.Rename ->
                        TerminalKeys.bind bindings "Ctrl+S" (fun () ->
                            renderDispatch frame ClientAction.SubmitSessionTitle)
                    | PanelState.ChannelDetail(ChannelDetail.Create _ | ChannelDetail.Manage _ | ChannelDetail.Add _) ->
                        TerminalKeys.bind bindings "Ctrl+S" (fun () ->
                            renderDispatch frame (ClientAction.Channel ChannelAction.Save))
                    | PanelState.BackdropDim ->
                        TerminalKeys.bind bindings "Ctrl+S" (fun () ->
                            renderDispatch frame ClientAction.SubmitBackdropDim)
                    | PanelState.QuickSetup _ ->
                        TerminalKeys.bind bindings "Ctrl+S" (fun () ->
                            renderDispatch frame ClientAction.SaveQuickSetup)
                    | PanelState.SettingsDetail((SettingsDetail.SessionProfile _ | SettingsDetail.Collection _), _) ->
                        ()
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

        { element = element
          readers = view.presentation.readers }

    let render dispatch palette terminalLink state panel width height =
        (prepare dispatch palette terminalLink state panel width height).element
