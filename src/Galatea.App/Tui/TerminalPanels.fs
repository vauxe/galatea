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

    let preferences () =
        (actions.current ()).interaction.preferences

    member _.ClearToolDetailsCache() = details.Clear()

    member _.ClearReaderSelection(target) =
        match (actions.current ()).interaction.readers.TryFind(ReaderKey.Panel(target, PanelKind.Reader, None)) with
        | Some reader when reader.Selection.IsSome ->
            actions.dispatch (
                ClientAction.SetReader(ReaderKey.Panel(target, PanelKind.Reader, None), reader.ClearSelection())
            )

            true
        | _ -> false

    member _.SetContext(id, text, selected) =
        if (actions.current ()).selected = actions.target then
            actions.dispatch (
                ClientAction.UpdatePanel(
                    PanelOwner.Conversation actions.target,
                    PanelAction.SetContext(id, text, selected)
                )
            )

    member _.Render
        (
            state: ClientSnapshot,
            ?panel: ClientPanel,
            ?pageId: int64,
            ?width: int,
            ?height: int,
            ?unread: bool,
            ?capabilities: TerminalCapabilities,
            ?persistPreferences: bool,
            ?prepareReader: ReaderKey -> TranscriptState -> unit
        ) : Element =
        let pageId =
            pageId
            |> Option.orElseWith (fun () -> if panel.IsNone then state.activePanel else None)

        let panel = panel |> Option.defaultWith (fun () -> state.panel.Value)

        if pageId.IsNone && panel.name <> PanelKind.Reader then
            invalidArg "pageId" "An interactive page requires its navigation identity."

        if panel.name <> PanelKind.Diagnostics then
            details.Clear()

        let frame =
            { state = state
              panel = panel
              pageId = pageId
              width = max 1 (defaultArg width 68)
              height = height
              unread = unread
              capabilities = capabilities
              persistPreferences = persistPreferences
              prepareReader = prepareReader
              ellipsis = if (preferences ()).simpleSymbols then "..." else "…"
              actions = actions
              details = details
              palette = actions.palette ()
              rows = ResizeArray<Element>()
              enterAction = ignore }

        renderMissingMetadata frame
        renderHeading frame
        renderReaderActionsHeading frame

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let metricName = renderMetricName frame
        let inspected = (ClientState.conversation state).reader

        let captured =
            inspected |> Option.exists (fun reader -> reader.kind = PanelKind.Reference)


        match panel.state with
        | PanelState.Reference _ -> ReferencePanel.view frame
        | PanelState.Question _ -> QuestionPanel.view frame
        | PanelState.Preferences -> PreferencesPanel.view frame
        | PanelState.Item
        | PanelState.Diagnostics -> ItemPanel.view frame
        | PanelState.Notice
        | PanelState.Status -> NoticePanel.view frame
        | PanelState.Help -> HelpPanel.view frame
        | PanelState.Rename -> RenamePanel.view frame
        | PanelState.Sessions _ -> SessionsPanel.view frame
        | PanelState.Search _ -> HistorySearchPanel.view frame
        | PanelState.References -> ReferencesPanel.view frame
        | PanelState.Reader _
        | PanelState.ReaderActions _ when captured -> ReaderPanel.view frame
        | PanelState.Files _
        | PanelState.Changes _
        | PanelState.Reader _
        | PanelState.ReaderActions _ -> WorkspacePanel.view frame
        | PanelState.Model _ -> ModelPanel.view frame
        | PanelState.Settings _ -> SettingsPanel.view frame
        | PanelState.Setup _ -> SetupPanel.view frame
        | PanelState.Rewind _ -> RewindPanel.view frame
        | PanelState.Close -> ClosePanel.view frame
        | PanelState.Call -> CallPanel.view frame
        | PanelState.Goal -> GoalPanel.view frame
        | PanelState.Budget -> BudgetPanel.view frame
        | PanelState.Tools -> ToolsPanel.view frame

        let content =
            Ui.vertical (List.ofSeq rows)
            |> Ui.fillWidth
            |> Ui.bind (TerminalKeys.configureNavigation)

        if
            panel.name = PanelKind.Sessions
            || panel.name = PanelKind.Question
            || panel.name = PanelKind.Item
            || panel.name = PanelKind.Diagnostics
        then
            content |> Ui.scroll |> Ui.key (metricName "scroll" "content")
        else
            content
