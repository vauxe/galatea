namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

open PanelControls

type TerminalPanels(actions: TerminalPanelActions) =
    let details = PanelDetailsCache()

    static member IsSelfScrolling(name: PanelKind) =
        name = PanelKind.Sessions
        || name = PanelKind.Question
        || name = PanelKind.Rewind
        || name = PanelKind.Item
        || name = PanelKind.Diagnostics
        || name = PanelKind.Setup
        || name = PanelKind.Model

    member _.ClearToolDetailsCache() = details.Clear()

    member _.Render
        (
            state: ClientSnapshot,
            ?panel: ClientPanel,
            ?pageId: int64,
            ?width: int,
            ?height: int,
            ?unread: bool,
            ?prepareReader: ReaderKey -> TranscriptState -> unit
        ) : Element =
        let panel =
            match panel |> Option.orElse state.panel with
            | Some active -> active
            | None -> invalidOp "TerminalPanels.Render requires an active panel."

        let pageId =
            pageId
            |> Option.orElse state.activePanel
            |> Option.defaultValue panel.viewIdentity

        if panel.name <> PanelKind.Diagnostics then
            details.Clear()

        let frame =
            { state = state
              panel = panel
              pageId = pageId
              width = max 1 (defaultArg width 68)
              height = height
              unread = unread
              prepareReader = prepareReader
              actions = actions
              details = details
              palette = actions.palette ()
              rows = ResizeArray<Element>() }

        renderHeading frame
        renderMissingMetadata frame

        let panel = frame.panel
        let rows = frame.rows

        match panel.state with
        | PanelState.Reference _ -> ReferencePanel.view frame
        | PanelState.Question _ -> QuestionPanel.view frame
        | PanelState.Item
        | PanelState.Diagnostics -> ItemPanel.view frame
        | PanelState.Notice -> NoticePanel.view frame
        | PanelState.Status -> StatusPanel.view frame
        | PanelState.Help -> HelpPanel.view frame
        | PanelState.Rename -> RenamePanel.view frame
        | PanelState.Sessions _ -> SessionsPanel.view frame
        | PanelState.Search _ -> HistorySearchPanel.view frame
        | PanelState.References -> ReferencesPanel.view frame
        | PanelState.Reader { source = ReaderSource.Capture } -> ReaderPanel.view frame
        | PanelState.Files _
        | PanelState.Changes _
        | PanelState.Reader _ -> WorkspacePanel.view frame
        | PanelState.Model _ -> ModelPanel.view frame
        | PanelState.Settings _ -> SettingsPanel.view frame
        | PanelState.Setup _ -> SetupPanel.view frame
        | PanelState.Rewind _ -> RewindPanel.view frame
        | PanelState.Close -> ClosePanel.view frame
        | PanelState.Call -> CallPanel.view frame
        | PanelState.Goal -> GoalPanel.view frame
        | PanelState.Budget -> BudgetPanel.view frame
        | PanelState.Tools -> ToolsPanel.view frame

        let cycleDeck delta =
            let deck =
                match panel.name with
                | PanelKind.Status
                | PanelKind.Settings
                | PanelKind.Model
                | PanelKind.Setup
                | PanelKind.Tools
                | PanelKind.Goal
                | PanelKind.Budget -> [| PanelKind.Status; PanelKind.Settings; PanelKind.Tools; PanelKind.Goal |]
                | PanelKind.Files
                | PanelKind.Changes -> [| PanelKind.Files; PanelKind.Changes |]
                | _ -> [||]

            if deck.Length > 1 then
                let currentTab =
                    match panel.name with
                    | PanelKind.Model
                    | PanelKind.Setup -> PanelKind.Settings
                    | PanelKind.Budget -> PanelKind.Goal
                    | other -> other

                let idx = Array.tryFindIndex ((=) currentTab) deck |> Option.defaultValue 0
                let nextTab = deck[(idx + delta + deck.Length) % deck.Length]
                renderDispatch frame (ClientAction.SwitchPanel nextTab)

        let content =
            Ui.vertical (List.ofSeq rows)
            |> Ui.fillWidth
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindings.Bind("Alt+Left", fun () -> cycleDeck -1)
                bindings.Bind("Alt+Right", fun () -> cycleDeck 1)
                bindings.Bind("Alt+[", fun () -> cycleDeck -1)
                bindings.Bind("Alt+]", fun () -> cycleDeck 1))

        if TerminalPanels.IsSelfScrolling panel.name then
            content |> Ui.scroll |> Ui.key (PanelControlKey.scroll panel.name "content")
        else
            content
