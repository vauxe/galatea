namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

module internal PanelControls =
    let safeDisplay (value: string) =
        let output = StringBuilder(value.Length)

        for character in value do
            if character = '\n' || character = '\t' || not (Char.IsControl character) then
                output.Append character |> ignore
            else
                output.Append '�' |> ignore

        output.ToString()

    let renderDispatchMany (frame: PanelRenderFrame) commands =
        let dispatch = frame.actions.dispatch
        dispatch (ClientAction.FromPage(frame.pageId, commands))

    let renderDispatch (frame: PanelRenderFrame) action =
        let dispatchMany = renderDispatchMany frame

        dispatchMany [ action ]

    let renderInvoke (frame: PanelRenderFrame) callback value =
        let current = frame.actions.current

        if ClientPanels.isActive frame.pageId (current ()) then
            callback value

    let renderActions (frame: PanelRenderFrame) =
        let actions = frame.actions

        let invoke callback value = renderInvoke frame callback value

        { actions with
            openLink = invoke actions.openLink
            reconnect = invoke actions.reconnect
            revealResult = invoke actions.revealResult }

    let kvLabelWidth = 22

    let formatMenuRow (width: int) (label: string) (value: string) =
        let cleanLabel = safeDisplay label
        let cleanVal = safeDisplay value
        let rowCols = max 32 (width - 2)
        let maxValCols = max 10 (rowCols - TextWidth.measure cleanLabel - 4)

        let shownVal =
            if TextWidth.measure cleanVal > maxValCols then
                ClientChrome.abbreviateWithSymbols false maxValCols cleanVal
            else
                cleanVal

        let gap =
            max 3 (rowCols - TextWidth.measure cleanLabel - TextWidth.measure shownVal)

        cleanLabel + String.replicate gap " " + shownVal

    let renderConfigurePanelEditor (frame: PanelRenderFrame) editor onChange (bindings: Bindings) =
        let current = frame.actions.current

        let dispatch = renderDispatch frame

        let stepBack () =
            if (current ()).panel.IsSome then
                dispatch ClientAction.Escape

        TerminalKeys.configureEditing
            editor
            onChange
            stepBack
            (fun () -> onChange (editor.DeleteForward()))
            stepBack
            bindings

    let renderReplaceReader (frame: PanelRenderFrame) key reader =
        let dispatch = renderDispatch frame

        dispatch (ClientAction.SetReader(key, reader))

    let renderPageModel (frame: PanelRenderFrame) () =
        let current = frame.actions.current

        (current ()).panels.TryFind frame.pageId
        |> Option.map _.view
        |> Option.defaultValue frame.panel.view

    let renderLivePage (frame: PanelRenderFrame) () =
        let current = frame.actions.current

        (current ()).panels.TryFind frame.pageId |> Option.defaultValue frame.panel

    let renderSessionQuery (frame: PanelRenderFrame) () =
        let current = frame.actions.current

        ClientState.sessionQuery (renderLivePage frame ()) (current ())

    let renderChangePage (frame: PanelRenderFrame) action =
        let dispatch = renderDispatch frame
        dispatch (ClientAction.UpdatePanel(PanelOwner.Page frame.pageId, action))

    let renderChange (frame: PanelRenderFrame) action =
        let current = frame.actions.current

        let dispatch = renderDispatch frame
        let actions = renderActions frame

        if (current ()).selected = actions.target then
            dispatch (ClientAction.UpdatePanel(PanelOwner.Conversation(actions.target), action))

    let renderEditDefault (frame: PanelRenderFrame) name value =
        let fieldEditor =
            (fun field fallback ->
                ClientEditors.panelEditor frame.actions.target field fallback (frame.actions.current ()))

        let panel = frame.panel
        let change = renderChange frame
        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""

        let existing = fieldEditor (PanelField.Default name) value

        let editor =
            if existing.Text = value then
                existing
            else
                existing.Replace value

        change (PanelAction.EditDefault(name, editor, settingsVersion))

    let renderDefaultValue (frame: PanelRenderFrame) name fallback =
        let actions = frame.actions

        let state = frame.state
        let panelState = ClientState.panelState state

        let defaultValues = ClientEditors.defaultValues actions.target panelState state

        defaultValues.TryFind name |> Option.defaultValue fallback

    let renderDraftFor (frame: PanelRenderFrame) field =
        let actions = frame.actions

        let state = frame.state


        let fallback =
            match field with
            | PanelField.SessionTitle ->
                ClientState.selectedSession state
                |> Option.bind _.title
                |> Option.defaultValue ""
            | PanelField.TokenBudget ->
                ClientState.selectedSession state
                |> Option.bind _.budget_limit
                |> Option.map string<int64>
                |> Option.defaultValue ""
            | _ -> ""

        ClientEditors.panelText actions.target field fallback state

    let renderSetDraft (frame: PanelRenderFrame) field value =
        let fieldEditor =
            (fun field fallback ->
                ClientEditors.panelEditor frame.actions.target field fallback (frame.actions.current ()))

        let change = renderChange frame
        let editDefault = renderEditDefault frame

        match field with
        | PanelField.Default name -> editDefault name value
        | key ->
            let editor = fieldEditor key value
            change (PanelAction.SetField(key, if editor.Text = value then editor else editor.Replace value))

    let renderLiveDraft (frame: PanelRenderFrame) () =
        let fieldText =
            (fun field fallback ->
                ClientEditors.panelText frame.actions.target field fallback (frame.actions.current ()))

        let state = frame.state
        let panel = frame.panel
        let panelState = ClientState.panelState state
        let selectedField = panelState.settings.ActiveField
        let settingsScope = panelState.settings.scope
        let draftFor = renderDraftFor frame

        let fieldKey =
            match panel.name with
            | PanelKind.Settings ->
                selectedField
                |> Option.map (
                    if settingsScope = SettingsScope.Defaults then
                        PanelField.Default
                    else
                        PanelField.Session
                )
            | PanelKind.Rename -> Some PanelField.SessionTitle
            | _ -> None

        fieldKey
        |> Option.map (fun key -> fieldText key (draftFor key))
        |> Option.defaultValue ""

    let text value = Ui.text (safeDisplay value)

    let mutedNote (frame: PanelRenderFrame) (value: string) =
        Ui.spans Wrap [ [ TerminalTheme.secondary frame.palette (safeDisplay value) ] ]

    let renderButton (frame: PanelRenderFrame) label action =
        let invoke callback value = renderInvoke frame callback value

        Ui.button (safeDisplay label) (invoke action)
        |> Ui.key (PanelControlKey.button frame.panel.name label)
        |> Ui.bind TerminalKeys.configureControl

    let buttons values = Ui.flow values

    let renderEditorRowWith
        (frame: PanelRenderFrame)
        (onAccept: (unit -> unit) option)
        (keyLabel: string)
        (displayLabel: string)
        (placeholder: string)
        editor
        onChange
        =
        let width = frame.width
        let palette = frame.palette
        let configurePanelEditor = renderConfigurePanelEditor frame
        let cleanLabel = (safeDisplay displayLabel).TrimEnd(':')

        let isSearchLike =
            keyLabel = "Filter"
            || cleanLabel.StartsWith("Filter", StringComparison.OrdinalIgnoreCase)
            || cleanLabel.StartsWith("Search", StringComparison.OrdinalIgnoreCase)
            || cleanLabel.StartsWith("Find", StringComparison.OrdinalIgnoreCase)

        let effectivePlaceholder =
            if placeholder <> "" then placeholder
            elif isSearchLike then "Type to filter…"
            else ""

        let innerPrompt = if isSearchLike then " ⌕ " else " ▸ "

        let editorElement =
            Ui.editor
                { Editor = editor
                  OnChange = onChange
                  Prompt = innerPrompt
                  PromptStyle = TerminalTheme.foreground palette.Accent
                  Placeholder = safeDisplay effectivePlaceholder
                  Wrap = false
                  Multiline = false
                  MaximumRows = 1 }
            |> Ui.key (PanelControlKey.entry frame.panel.name keyLabel)
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings ->
                configurePanelEditor editor onChange bindings

                onAccept
                |> Option.iter (fun accept -> TerminalKeys.configureEditorAccept accept bindings))

        if defaultArg frame.height 24 >= 7 && width >= 18 then
            Ui.border
                { Style = TerminalTheme.foreground palette.Muted
                  FocusedStyle =
                    Some(
                        TerminalTheme.foreground palette.Accent
                        |> Style.withAttributes TextAttributes.Bold
                    )
                  Title = cleanLabel }
                (Ui.pad 0 1 0 0 editorElement |> Ui.fixedHeight 1)
            |> Ui.fixedHeight 3
        else
            let compact = cleanLabel + ":"
            let cellWidth = min (TextWidth.measure compact) (max 1 (width / 3))

            Ui.horizontal [ (text compact).FixedWidth(cellWidth); editorElement ]
            |> Ui.fixedHeight 1

    let renderEditorRow (frame: PanelRenderFrame) (onAccept: (unit -> unit) option) (label: string) editor onChange =
        renderEditorRowWith frame onAccept label label "" editor onChange

    let renderEntryAcceptWithLabel (frame: PanelRenderFrame) keyLabel displayLabel key value onAccept =
        let actions = frame.actions

        let panel = frame.panel
        let change = renderChange frame

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let editorRow = renderEditorRowWith frame (Some onAccept) keyLabel displayLabel ""

        let editor = ClientEditors.panelEditor actions.target key value frame.state

        editorRow editor (fun next ->
            match key with
            | PanelField.Default name when next.Text <> editor.Text ->
                change (PanelAction.EditDefault(name, next, settingsVersion))
            | _ -> change (PanelAction.SetField(key, next)))

    let renderEntryAccept (frame: PanelRenderFrame) label key value onAccept =
        renderEntryAcceptWithLabel frame label label key value onAccept

    let renderEntryWithLabel (frame: PanelRenderFrame) keyLabel displayLabel key value =
        let actions = frame.actions

        let panel = frame.panel
        let change = renderChange frame

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let editorRow = renderEditorRowWith frame None keyLabel displayLabel ""

        let editor = ClientEditors.panelEditor actions.target key value frame.state

        editorRow editor (fun next ->
            match key with
            | PanelField.Default name when next.Text <> editor.Text ->
                change (PanelAction.EditDefault(name, next, settingsVersion))
            | _ -> change (PanelAction.SetField(key, next)))

    let renderEntry (frame: PanelRenderFrame) label key value =
        renderEntryWithLabel frame label label key value

    let renderFilterRow (frame: PanelRenderFrame) (key: PanelField) =
        let actions = frame.actions
        let change = renderChange frame
        let editor = ClientEditors.panelEditor actions.target key "" frame.state

        renderEditorRowWith frame None "Filter" "Filter" "Type to filter…" editor (fun next ->
            change (PanelAction.SetField(key, next)))

    let renderPageEntryAccept (frame: PanelRenderFrame) label key value onAccept =
        let panel = frame.panel
        let changePage = renderChangePage frame
        let editorRow = renderEditorRow frame (Some onAccept)

        editorRow label (ClientEditors.pageEditor panel key value frame.state) (fun next ->
            changePage (PanelAction.SetField(key, next)))

    let private classifyMenuValueTone (valPart: string) =
        let trimmed = valPart.Trim()

        if
            trimmed.EndsWith(" *", StringComparison.Ordinal)
            || trimmed.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("blocked", StringComparison.OrdinalIgnoreCase)
        then
            ListValueTone.Attention
        elif
            trimmed = "not set"
            || trimmed = "none"
            || trimmed = "None"
            || trimmed = "default"
            || trimmed = "Default"
            || trimmed = "No limit"
            || trimmed = "Restore"
            || trimmed = "select"
        then
            ListValueTone.Muted
        elif trimmed.StartsWith("◂ ", StringComparison.Ordinal) then
            ListValueTone.SecondaryAccent
        else
            ListValueTone.Accent

    let private menuRowValueColumn (itemText: string) =
        let mutable gapStart = -1
        let mutable gapEnd = -1
        let mutable i = 0

        while i <= itemText.Length - 3 && gapStart < 0 do
            if itemText[i] = ' ' && itemText[i + 1] = ' ' && itemText[i + 2] = ' ' then
                gapStart <- i
                let mutable j = i + 3

                while j < itemText.Length && itemText[j] = ' ' do
                    j <- j + 1

                if j < itemText.Length then gapEnd <- j else gapStart <- -1
                i <- j
            else
                i <- i + 1

        if gapStart > 0 && gapEnd > gapStart then
            Some(gapEnd, classifyMenuValueTone (itemText.Substring gapEnd))
        else
            None

    let renderListNamed (frame: PanelRenderFrame) slot (values: (string * string * (unit -> unit)) list) =
        let panel = frame.panel
        let height = frame.height
        let invoke callback value = renderInvoke frame callback value
        let changePage = renderChangePage frame
        let fileBrowser = TerminalLayout.isFileBrowser panel.name

        let listHeight =
            match panel.name with
            | PanelKind.Sessions -> max 1 (defaultArg height 18 - 9)
            | PanelKind.Search -> max 1 (defaultArg height 18 - 6)
            | PanelKind.Settings ->
                let ps = (ClientState.panelState frame.state).settings
                let inlineOpen = ps.editingSessionBudget || ps.ActiveField.IsSome
                let reserve = if inlineOpen then 14 else 11
                max 3 (min 15 (defaultArg height 22 - reserve))
            | _ -> max 1 (min 10 (defaultArg height 18 - 6))

        let listSelections = panel.view.listSelections
        let rows = max 1 (min listHeight values.Length)

        if values.IsEmpty then
            (mutedNote frame "No matching items.").FixedHeight(rows)
        else
            let key = { panel = panel.name; slot = slot }

            let selected =
                match listSelections.TryFind key with
                | Some saved ->
                    values
                    |> List.tryFindIndex (fun (id, _, _) -> id = saved)
                    |> Option.defaultValue 0
                | None -> 0

            let displayItems = values |> List.map (fun (_, label, _) -> safeDisplay label)

            let valueColumns =
                if
                    List.contains
                        panel.name
                        [ PanelKind.Settings
                          PanelKind.Model
                          PanelKind.Setup
                          PanelKind.Tools
                          PanelKind.References
                          PanelKind.Status ]
                then
                    displayItems |> List.map menuRowValueColumn
                else
                    []

            let widget =
                Ui.listBox
                    { Items = displayItems
                      ValueColumns = valueColumns
                      ActiveWhenUnfocused = false
                      ViewKey = Some(panel.listViewKey slot)
                      Selected = selected
                      OnFocus =
                        fun index ->
                            if index >= 0 && index < values.Length then
                                let id, _, _ = values[index]
                                changePage (PanelAction.SelectList(key, id))
                      OnActivate =
                        fun index ->
                            if index >= 0 && index < values.Length then
                                let _, _, activate = values[index]
                                invoke activate () }
                |> Ui.key key.terminalKey
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureControl bindings

                    if panel.name = PanelKind.Rewind then
                        for alias, original in [ Key.Left, Key.Down; Key.Right, Key.Up ] do
                            bindings.TryFind(KeyPress.Of original)
                            |> Option.iter (fun action -> TerminalKeys.bindPress bindings (KeyPress.Of alias) action))

            if fileBrowser then
                widget.FillHeight()
            else
                widget.FixedHeight(rows)

    let renderList (frame: PanelRenderFrame) values =
        let listNamed = renderListNamed frame

        listNamed PanelListSlot.Main values

    let renderQuery (frame: PanelRenderFrame) action =
        let current = frame.actions.current

        let dispatch = renderDispatch frame
        let actions = renderActions frame

        let state = current ()

        if state.selected = actions.target then
            dispatch (action state)

    let renderWorkspace (frame: PanelRenderFrame) action =
        let query = renderQuery frame

        query (ClientState.workspace action)

    let renderLoadDiff (frame: PanelRenderFrame) file offset =
        let panel = frame.panel
        let workspace = renderWorkspace frame

        let existing =
            if offset = 0L then
                None
            else
                (renderLivePage frame ()).data |> Option.bind ClientPanelData.workspaceText

        let staged =
            existing
            |> Option.bind _.comparison
            |> Option.map ((=) DiffComparison.HeadToIndex)
            |> Option.defaultValue panel.view.staged

        let version = existing |> Option.map _.version

        workspace (WorkspaceAction.GitDiff(file, staged, offset, 65536, version))

    let renderControl (frame: PanelRenderFrame) create =
        let current = frame.actions.current

        let dispatch = renderDispatch frame
        let actions = renderActions frame

        let state = current ()

        if state.selected = actions.target then
            dispatch (ClientState.control create state)

    let renderDefaultDraftControls (frame: PanelRenderFrame) () =
        let actions = frame.actions

        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let change = renderChange frame
        let panelState = ClientState.panelState state

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let defaultsDraft = panelState.settings.defaultsDraft
        let defaultValues = ClientEditors.defaultValues actions.target panelState state
        let savingDefaults = ClientRequests.savingDefaults state

        let button = renderButton frame

        if savingDefaults then
            rows.Add(mutedNote frame "Saving defaults. New edits remain in the draft.")

        match defaultsDraft with
        | None -> ()
        | Some draft ->
            rows.Add(mutedNote frame (sprintf "%d edited default fields" defaultValues.Count))

            for KeyValue(name, value) in defaultValues do
                rows.Add(mutedNote frame ("Pending " + name.key + ": " + value))

            if draft.version <> settingsVersion then
                rows.Add(mutedNote frame "Configuration changed. Review the saved values before keeping these edits.")

                for name in defaultValues.Keys do
                    rows.Add(mutedNote frame ("Saved " + name.key + ": " + SettingFields.savedField name settings))

                rows.Add(
                    button "Keep edits against current version" (fun () ->
                        change (PanelAction.ReviewDefaults settingsVersion))
                )

            rows.Add(button "Discard default edits" (fun () -> change PanelAction.DiscardDefaults))

    let renderSettingsChoices (frame: PanelRenderFrame) select =
        let panel = frame.panel
        let settings = panel.data |> Option.bind ClientPanelData.settings


        settings
        |> Option.map (fun settings -> select settings)
        |> Option.defaultValue []

    let renderClose (frame: PanelRenderFrame) () =
        renderDispatch frame ClientAction.ClosePanel

    let renderRefresh (frame: PanelRenderFrame) () =
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let directoryRoot = panel.tree.root

        let path = ClientEditors.pageText panel PanelField.Path "." frame.state
        let showIgnored = panel.view.showIgnored
        let workspace = renderWorkspace frame
        let workspaceReply = panel.data |> Option.bind ClientPanelData.workspace

        let searchPage =
            workspaceReply
            |> Option.bind (function
                | WorkspaceReply.Search page -> Some page
                | _ -> None)


        match panel.name with
        | PanelKind.Files when searchPage.IsSome -> dispatch (ClientAction.SearchReferences actions.target)
        | PanelKind.Files ->
            let root = if directoryRoot = "" then path else directoryRoot

            workspace (WorkspaceAction.List(root, None, 128, showIgnored))
        | PanelKind.Changes -> workspace (WorkspaceAction.GitStatus(".", None, 50))
        | _ -> dispatch (ClientAction.OpenPanel panel.name)

    let renderDisplay (frame: PanelRenderFrame) (slot: ReaderSlot) title content =
        let savedReader =
            (fun key -> (frame.actions.current ()).interaction.readers.TryFind key)

        let state = frame.state
        let panel = frame.panel
        let width = frame.width
        let height = frame.height
        let prepareReader = frame.prepareReader
        let palette = frame.palette
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let replaceReader = renderReplaceReader frame
        let panelState = ClientState.panelState state

        let contextId = panelState.item.itemId
        let reading = panel.name = PanelKind.Reader
        let slotOpt = if reading then None else Some slot
        let displayKey = PanelControlKey.display panel.name slotOpt
        let key = ReaderKey.Panel(state.selected, panel.name, slotOpt)

        let entry =
            if reading then
                panel.reader
                |> Option.bind TerminalPanelState.sourceEntry
                |> Option.defaultWith (fun () ->
                    { id = JsonSerializer.Serialize((contextId, title))
                      kind = TranscriptKind.Source
                      summary = TranscriptSummary.plain ""
                      text = content
                      complete = true
                      state = ItemState.Complete
                      expanded = true })
            else
                { id = JsonSerializer.Serialize((contextId, title))
                  kind = TranscriptKind.Message
                  summary = TranscriptSummary.plain (safeDisplay title)
                  text = content
                  complete = true
                  state = ItemState.Complete
                  expanded = true }

        let reader () =
            let saved =
                savedReader key
                |> Option.defaultWith (fun () -> TranscriptState())
                |> fun value -> value.SetSimpleSymbols false

            let changedSource =
                saved.Entries
                |> List.tryHead
                |> Option.forall (fun previous -> previous.id <> entry.id)

            let next = saved.SetEntries [ entry ]
            if changedSource then next.Reveal entry.id else next

        // Collect prepared view state once, before layout and drawing.
        prepareReader |> Option.iter (fun prepare -> prepare key (reader ()))

        ConversationView.element
            displayKey
            palette
            reader
            (replaceReader key)
            (ClientAction.Copy >> dispatch)
            (fun () -> dispatch (ClientAction.CopySelection key))
            ignore
            ignore
            (fun target ->
                if (actions.current ()).selected = state.selected then
                    actions.openLink target)
            ignore
            (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindings.Remove(KeyPress.Of Key.Space)
                bindings.Remove(KeyPress.Of Key.Escape)

                TerminalKeys.bindAction bindings KeyActionId.PanelDismiss (fun () ->
                    renderDispatch frame ClientAction.Escape)

                if not reading then
                    for keyPress, delta in [ Key.Up, -1; Key.Down, 1 ] do
                        bindings.Bind(
                            KeyPress.Of keyPress,
                            fun () ->
                                let before = (reader ()).Layout(bindings.Bounds.Width, bindings.Bounds.Height)
                                let after = before.MoveCursor(delta, false)

                                if before.Bookmark() = after.Bookmark() then
                                    bindings.Focus.FocusVertical delta
                                else
                                    replaceReader key after
                        )

                if (reader ()).Selection.IsSome then
                    TerminalKeys.bindAction bindings KeyActionId.ConversationClearSelection (fun () ->
                        replaceReader key ((reader ()).ClearSelection())))
        |> fun widget ->
            if reading then
                widget.FillHeight()
            else
                let available = max 1 (defaultArg height 18 - 4)
                let layout = (reader ()).Layout(width, available)
                widget.FixedHeight(max 1 (min available layout.Rows.Length))

    let renderMissingMetadata (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame

        if
            selectedMetadataMissing
            && List.contains panel.name [ PanelKind.Status; PanelKind.Goal; PanelKind.Budget; PanelKind.Tools ]
        then
            let status =
                if ClientState.hasPendingMetadata (Some state.selected) state then
                    "Session details are loading."
                else
                    ClientState.metadataFailure state.selected state
                    |> Option.defaultValue "Session details are unavailable."

            rows.Add(
                Ui.spans Wrap [ [ Ui.span (safeDisplay status) (TerminalTheme.foreground frame.palette.Attention) ] ]
            )

            if not (ClientState.hasPendingMetadata (Some state.selected) state) then
                rows.Add(
                    button "Refresh Session details" (fun () -> dispatch ClientAction.RefreshSelectedSessionMetadata)
                )

    let renderHeading (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let unread = frame.unread
        let rows = frame.rows
        let palette = frame.palette
        let fileBrowser = TerminalLayout.isFileBrowser panel.name
        let view = ClientState.conversation state
        let button = renderButton frame
        let reading = panel.name = PanelKind.Reader
        let close = renderClose frame

        let activeCondition =
            state.feedback.current
            |> Option.bind state.feedback.conditions.TryFind
            |> Option.filter (fun c -> not c.dismissed && (c.target.IsNone || c.target = Some state.selected))
            |> Option.map _.text

        let activeTransient = ClientFeedback.actionTransient state.feedback

        let feedbackSpans loadingSpans =
            match activeCondition with
            | Some msg when panel.name <> PanelKind.Notice && panel.notice <> Some msg ->
                [ TerminalTheme.secondary palette " · "
                  Ui.span ("! " + safeDisplay msg) (TerminalTheme.foreground palette.Attention) ]
            | _ ->
                match activeTransient with
                | Some msg when panel.notice <> Some msg ->
                    if
                        msg.EndsWith("...", StringComparison.Ordinal)
                        || msg.EndsWith("…", StringComparison.Ordinal)
                    then
                        [ TerminalTheme.secondary palette (" · " + safeDisplay msg) ]
                    else
                        [ TerminalTheme.secondary palette " · "
                          Ui.span ("✓ " + safeDisplay msg) (TerminalTheme.foreground palette.Accent) ]
                | _ -> loadingSpans

        if reading then
            let reader = panel.reader |> Option.defaultValue ReaderPanelState.Empty

            let prefix =
                if reader.source = ReaderSource.Capture then
                    "captured snapshot · "
                else
                    "file snapshot · "

            let loading =
                if panel.notice.IsNone && panel.request.IsSome then
                    [ TerminalTheme.secondary palette " · Loading…" ]
                else
                    []

            let statusSpans = feedbackSpans loading

            rows.Add(
                Ui.horizontal
                    [ (Ui.spans
                          Ellipsis
                          [ TerminalTheme.strong palette (safeDisplay (prefix + reader.path)) :: statusSpans ])
                          .FillWidth()
                      button
                          (if defaultArg unread false then
                               "Back · new output"
                           else
                               "Back")
                          close
                      |> Ui.skipVertical ]
                |> Ui.fixedHeight 1
            )

            panel.notice |> Option.iter (text >> rows.Add)
        elif panel.name = PanelKind.Reference then
            ()
        else
            let title =
                match panel.name with
                | PanelKind.Settings -> "Config"
                | PanelKind.Setup -> "Provider setup"
                | PanelKind.Notice -> "Alerts"
                | PanelKind.Close -> "Close session"
                | PanelKind.Item -> "Message actions"
                | PanelKind.Call -> "Tool call"
                | PanelKind.Rewind -> "Rewind prompt"
                | _ -> panel.name.key.Substring(0, 1).ToUpperInvariant() + panel.name.key.Substring(1)

            // Pending state and transient confirmations share the title row, so controls below keep their positions
            // when responses arrive and a click cannot land on a shifted control.
            let loading =
                if panel.notice.IsNone && panel.request.IsSome then
                    [ TerminalTheme.secondary
                          palette
                          (if panel.name = PanelKind.Question then
                               " · Submitting…"
                           else
                               " · Loading…") ]
                else
                    []

            let statusSpans = feedbackSpans loading

            let emblem =
                Ui.span
                    "◇ "
                    (TerminalTheme.foreground palette.Accent
                     |> Style.withAttributes TextAttributes.Bold)

            if fileBrowser then
                rows.Add(
                    Ui.horizontal
                        [ (Ui.spans
                              Ellipsis
                              [ [ emblem
                                  TerminalTheme.strong palette (safeDisplay title)
                                  TerminalTheme.secondary palette (safeDisplay (" · " + view.workdir)) ]
                                @ statusSpans ])
                              .FillWidth()
                          button "Back" close |> Ui.skipVertical ]
                    |> Ui.fixedHeight 1
                )
            else
                rows.Add(
                    Ui.horizontal
                        [ (Ui.spans
                              Ellipsis
                              [ (emblem :: TerminalTheme.strong palette (safeDisplay title) :: statusSpans) ])
                              .FillWidth()
                          button "Back" close |> Ui.skipVertical ]
                    |> Ui.fixedHeight 1
                )

                rows.Add(
                    Ui.spans
                        Clip
                        [ [ Ui.span
                                (String.replicate (max 1 frame.width) "─")
                                (TerminalTheme.foreground palette.Hairline) ] ]
                    |> Ui.fixedHeight 1
                )

            panel.notice
            |> Option.iter (fun n ->
                let isSuccess = n.StartsWith("Defaults saved", StringComparison.Ordinal)
                let color = if isSuccess then palette.Accent else palette.Attention
                let prefix = if isSuccess then "✓ " else ""

                rows.Add(Ui.spans Wrap [ [ Ui.span (prefix + safeDisplay n) (TerminalTheme.foreground color) ] ]))

    let renderSectionHeader (frame: PanelRenderFrame) (title: string) =
        let palette = frame.palette
        let width = max 1 frame.width
        let titleText = safeDisplay title
        let gap = max 0 (width - TextWidth.measure titleText - 1)

        Ui.spans
            Clip
            [ [ Ui.span
                    titleText
                    (TerminalTheme.foreground palette.Accent
                     |> Style.withAttributes TextAttributes.Bold)
                if gap > 0 then
                    Ui.span (" " + String.replicate gap "─") (TerminalTheme.foreground palette.Hairline) ] ]
        |> Ui.fixedHeight 1

    let private kvValueColor (palette: TerminalPalette) (cleanKey: string) (valStr: string) =
        let v = valStr.Trim()

        if
            v = "None"
            || v = "none"
            || v = "None (root)"
            || v = "None (top-level Session)"
            || v = "not set"
            || v = "default"
            || v = "Default"
            || v = "No goal"
            || v = "No limit"
            || v = "Not configured"
            || v = "No configured budget"
            || v = "No configured limit"
            || v = "0"
            || v = "0 sessions"
            || v.StartsWith("No goal is recorded", StringComparison.Ordinal)
        then
            palette.Muted
        elif
            v.Equals("failed", StringComparison.OrdinalIgnoreCase)
            || v.Equals("refused", StringComparison.OrdinalIgnoreCase)
        then
            palette.Error
        elif
            v.Equals("disconnected", StringComparison.OrdinalIgnoreCase)
            || v.Equals("unavailable", StringComparison.OrdinalIgnoreCase)
            || v.Equals("paused", StringComparison.OrdinalIgnoreCase)
            || v.Equals("stopped", StringComparison.OrdinalIgnoreCase)
            || v.Equals("blocked", StringComparison.OrdinalIgnoreCase)
            || v.Equals("waiting", StringComparison.OrdinalIgnoreCase)
            || v.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
            || v.Contains("blocked", StringComparison.OrdinalIgnoreCase)
        then
            palette.Attention
        elif
            cleanKey = "Directory"
            || cleanKey = "Working directory"
            || cleanKey = "Objective"
            || cleanKey = "Excerpt"
            || cleanKey = "Description"
            || cleanKey = "Reason"
            || cleanKey = "Notice"
        then
            palette.Foreground
        else
            palette.Accent

    let renderKvGrid (frame: PanelRenderFrame) (pairs: (string * string) list) =
        let palette = frame.palette
        let width = max 1 frame.width

        Ui.vertical
            [ for key, value in pairs do
                  let cleanKey = (safeDisplay key).TrimEnd(':')
                  let keyText = "  " + cleanKey
                  let valStr = safeDisplay value
                  let keyStyle = TerminalTheme.foreground palette.Muted
                  let valStyle = TerminalTheme.foreground (kvValueColor palette cleanKey valStr)
                  let availSingle = width - TextWidth.measure keyText - 3

                  if availSingle >= 12 && TextWidth.measure valStr <= availSingle then
                      let gap = max 3 (width - TextWidth.measure keyText - TextWidth.measure valStr)

                      yield
                          Ui.spans
                              Clip
                              [ [ Ui.span keyText keyStyle
                                  Ui.span (String.replicate gap " ") Style.Default
                                  Ui.span valStr valStyle ] ]
                          |> Ui.fixedHeight 1
                  else
                      let paddedKey = "  " + cleanKey.PadRight kvLabelWidth

                      yield
                          Ui.horizontal
                              [ Ui.spans
                                    Clip
                                    [ [ Ui.span paddedKey keyStyle
                                        Ui.span " · " (TerminalTheme.foreground palette.Hairline) ] ]
                                |> Ui.fixedWidth (min (max 16 (width / 2)) (TextWidth.measure paddedKey + 3))
                                Ui.spans Wrap [ [ Ui.span valStr valStyle ] ] |> Ui.fillWidth ] ]

    let renderTabDeck (frame: PanelRenderFrame) (options: (string * string * bool * (unit -> unit)) list) =
        let invoke callback value = renderInvoke frame callback value
        let palette = frame.palette
        let items = List.toArray options

        let tabsFlow =
            Ui.flow
                [ for idx = 0 to items.Length - 1 do
                      let keyLabel, label, active, action = items[idx]

                      if idx > 0 then
                          yield Ui.text " " |> Ui.fixedWidth 1

                      if active then
                          let activeStyle =
                              { Style.Default with
                                  Foreground = palette.Accent
                                  Background = Color.Default
                                  Attributes = TextAttributes.Bold }

                          yield
                              Ui.styledButton activeStyle ("◂" + safeDisplay label + "▸") (invoke action)
                              |> Ui.key (PanelControlKey.button frame.panel.name keyLabel)
                              |> Ui.bind (fun bindings ->
                                  TerminalKeys.configureControl bindings

                                  if items.Length > 1 then
                                      TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (fun () ->
                                          let _, _, _, prevAction = items[(idx - 1 + items.Length) % items.Length]
                                          invoke prevAction ())

                                      TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (fun () ->
                                          let _, _, _, nextAction = items[(idx + 1) % items.Length]
                                          invoke nextAction ())

                                  TerminalKeys.bindPress bindings (KeyPress.Of Key.Up) (fun () ->
                                      bindings.Focus.FocusVertical -1)

                                  TerminalKeys.bindPress bindings (KeyPress.Of Key.Down) (fun () ->
                                      bindings.Focus.FocusVertical 1))
                      else
                          let pillText = "[" + safeDisplay label + "]"
                          let pillWidth = TextWidth.measure pillText

                          yield
                              Ui.canvas
                                  { Draw =
                                      fun painter ->
                                          painter.Write(
                                              0,
                                              0,
                                              pillText,
                                              { Style.Default with
                                                  Foreground = palette.Muted
                                                  Background = Color.Default }
                                          )
                                          |> ignore
                                    Measure = fun _ -> 1
                                    Focusable = false }
                              |> Ui.fixedWidth pillWidth
                              |> Ui.fixedHeight 1
                              |> Ui.key (PanelControlKey.button frame.panel.name keyLabel)
                              |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> invoke action ())) ]

        if frame.width >= 64 && items.Length > 1 then
            let navHint = "←/→ · Alt+←/→"
            let hintW = TextWidth.measure navHint

            Ui.horizontal
                [ tabsFlow |> Ui.fillWidth
                  Ui.spans Clip [ [ Ui.span navHint (TerminalTheme.foreground palette.Muted) ] ]
                  |> Ui.fixedWidth hintW ]
        else
            tabsFlow

    let renderInspectorTabs (frame: PanelRenderFrame) =
        let panel = frame.panel
        let dispatch = renderDispatch frame

        let isStatus = panel.name = PanelKind.Status

        let isConfig =
            panel.name = PanelKind.Settings
            || panel.name = PanelKind.Model
            || panel.name = PanelKind.Setup

        let isTools = panel.name = PanelKind.Tools
        let isGoal = panel.name = PanelKind.Goal || panel.name = PanelKind.Budget

        renderTabDeck
            frame
            [ "Status",
              "Status",
              isStatus,
              (fun () ->
                  if panel.name <> PanelKind.Status then
                      dispatch (ClientAction.SwitchPanel PanelKind.Status))
              "Config",
              "Config",
              isConfig,
              (fun () ->
                  if panel.name <> PanelKind.Settings then
                      dispatch (ClientAction.SwitchPanel PanelKind.Settings))
              "Tools",
              "Tools",
              isTools,
              (fun () ->
                  if panel.name <> PanelKind.Tools then
                      dispatch (ClientAction.SwitchPanel PanelKind.Tools))
              "Goal",
              "Goal",
              isGoal,
              (fun () ->
                  if panel.name <> PanelKind.Goal then
                      dispatch (ClientAction.SwitchPanel PanelKind.Goal)) ]

    let renderWorkspaceDeck (frame: PanelRenderFrame) (onResetFiles: unit -> unit) =
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        renderTabDeck
            frame
            [ "Files",
              "Files",
              panel.name = PanelKind.Files,
              (fun () ->
                  if panel.name = PanelKind.Files then
                      onResetFiles ()
                  else
                      dispatch (ClientAction.SwitchPanel PanelKind.Files))
              "Changes",
              "Changes",
              panel.name = PanelKind.Changes,
              (fun () ->
                  if panel.name <> PanelKind.Changes then
                      changePage (PanelAction.SetWorkspaceOptions false)
                      dispatch (ClientAction.SwitchPanel PanelKind.Changes)) ]

    let renderMenuHint (frame: PanelRenderFrame) (hint: string) =
        Ui.spans Ellipsis [ [ Ui.span (safeDisplay hint) (TerminalTheme.foreground frame.palette.Muted) ] ]
        |> Ui.fixedHeight 1

    let renderBlastRadiusBanner (frame: PanelRenderFrame) (headline: string) (detail: string) =
        let palette = frame.palette
        let barChar = "┃ "

        Ui.vertical
            [ Ui.spans
                  Clip
                  [ [ Ui.span barChar (TerminalTheme.foreground palette.Attention)
                      Ui.span
                          (safeDisplay headline)
                          (TerminalTheme.foreground palette.Attention
                           |> Style.withAttributes TextAttributes.Bold) ] ]
              if detail <> "" then
                  Ui.spans
                      Clip
                      [ [ Ui.span barChar (TerminalTheme.foreground palette.Attention)
                          Ui.span (safeDisplay detail) (TerminalTheme.foreground palette.Muted) ] ] ]
