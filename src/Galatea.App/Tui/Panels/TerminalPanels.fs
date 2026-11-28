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

    let rec private selectedEditors (element: Element) =
        match element.Node with
        | Edit spec when spec.Editor.HasSelection -> [ element.Key, spec.Editor.SelectedText ]
        | Stack(_, children)
        | Flow children -> List.collect selectedEditors children
        | Padded(_, _, _, _, child)
        | Bordered(_, child)
        | Painted(_, child)
        | FrostedScrim(_, _, child)
        | Scroll child
        | Placed(_, _, child) -> selectedEditors child
        | _ -> []

    let render dispatch palette terminalLink state (panel: ClientPanel) width height currentReader prepareReader =
        let bodyWidth =
            if panel.name = PanelKind.Reference then
                width
            else
                min 96 (max 1 (width - 4))

        let bodyHeight = max 1 (height - 2)

        let mutable readerSelections = []

        let prepareReader key (reader: TranscriptState) =
            prepareReader key reader

            match key with
            | ReaderKey.Panel(_, kind, slot) when reader.Selection.IsSome && reader.SelectedText <> "" ->
                let control = PanelControlKey.display kind slot
                readerSelections <- (control, ClientAction.CopySelection key) :: readerSelections
            | _ -> ()

        let frame =
            { state = state
              panel = panel
              terminalLink = terminalLink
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
            | PanelState.Help -> []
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

        let copy =
            let selections =
                [ for key, text in List.collect selectedEditors (header @ body) do
                      yield key, ClientAction.Copy text
                  yield! List.rev readerSelections ]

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
                min height (total + actionHeight + 1 + keybarHeight)
            else
                height

        let visibleActions = min actionHeight (max 0 (height - 2 - keybarHeight))
        let bodyHeight = max 1 (height - visibleActions - 1 - keybarHeight)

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
                listRange state.interaction.terminal.View width body |> Option.defaultValue ""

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
