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

        let header = renderHeading frame @ renderMissingMetadata frame

        let body =
            match panel.state with
            | PanelState.Reference _ -> ReferencePanel.view frame
            | PanelState.Question question -> QuestionPanel.view frame question
            | PanelState.Item _
            | PanelState.Diagnostics _ -> ItemPanel.view frame
            | PanelState.Notice -> NoticePanel.view frame
            | PanelState.Status -> StatusPanel.view frame
            | PanelState.Help -> HelpPanel.view frame
            | PanelState.Rename -> RenamePanel.view frame
            | PanelState.Sessions browser -> SessionsPanel.view frame header browser
            | PanelState.Search page -> HistorySearchPanel.view frame page
            | PanelState.Settings(settings, _, _) -> SettingsPanel.view frame settings
            | PanelState.Rewind -> RewindPanel.view frame
            | PanelState.Close -> ClosePanel.view frame
            | PanelState.Leave -> LeavePanel.view frame
            | PanelState.Call id -> CallPanel.view frame id
            | PanelState.Budget -> BudgetPanel.view frame
            | PanelState.Tools -> ToolsPanel.view frame

        let cycleDeck delta =
            let deck =
                match panel.name with
                | PanelKind.Status
                | PanelKind.Settings
                | PanelKind.Tools
                | PanelKind.Budget -> [| PanelKind.Status; PanelKind.Settings; PanelKind.Tools; PanelKind.Budget |]
                | _ -> [||]

            if deck.Length > 1 then
                let idx = Array.findIndex ((=) panel.name) deck
                let nextTab = deck[(idx + delta + deck.Length) % deck.Length]
                renderDispatch frame (ClientAction.SwitchPanel nextTab)

        let content =
            Ui.vertical (header @ body)
            |> Ui.fillWidth
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindings.Bind("Alt+Left", fun () -> cycleDeck -1)
                bindings.Bind("Alt+Right", fun () -> cycleDeck 1)
                bindings.Bind("Alt+[", fun () -> cycleDeck -1)
                bindings.Bind("Alt+]", fun () -> cycleDeck 1))

        if isSelfScrolling panel.name then
            content
            |> Ui.scroll
            |> Ui.key (PanelControlKey.scroll panel.name PanelScroll.Content)
        else
            content
