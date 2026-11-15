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

    let renderConfigurePanelEditor (frame: PanelRenderFrame) editor onChange (bindings: Bindings) =
        let current = frame.actions.current

        let dispatch = renderDispatch frame

        let dismiss () =
            if (current ()).panel.IsSome then
                dispatch ClientAction.ClosePanel

        TerminalKeys.configureEditing
            editor
            onChange
            dismiss
            (fun () -> onChange (editor.DeleteForward()))
            dismiss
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

    let renderMetricName (frame: PanelRenderFrame) kind label =
        let panel = frame.panel

        if label = "" then
            panel.name.key + ":" + kind
        else
            panel.name.key + ":" + kind + ":" + label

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

        let defaultsDraft = panelState.settings.defaultsDraft

        let selectedField =
            if panelState.settings.scope = SettingsScope.Defaults then
                defaultsDraft |> Option.bind _.selectedField
            else
                panelState.settings.selectedSessionField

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

    let renderSetFieldValue (frame: PanelRenderFrame) value =
        let state = frame.state
        let panel = frame.panel
        let panelState = ClientState.panelState state

        let defaultsDraft = panelState.settings.defaultsDraft

        let selectedField =
            if panelState.settings.scope = SettingsScope.Defaults then
                defaultsDraft |> Option.bind _.selectedField
            else
                panelState.settings.selectedSessionField

        let settingsScope = panelState.settings.scope

        let setDraft = renderSetDraft frame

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


        fieldKey |> Option.iter (fun key -> setDraft key value)

    let text value = Ui.text (safeDisplay value)

    let renderButton (frame: PanelRenderFrame) label action =
        let invoke callback value = renderInvoke frame callback value
        let metricName = renderMetricName frame

        Ui.button (safeDisplay label) (invoke action)
        |> Ui.key (metricName "button" label)
        |> Ui.bind (TerminalKeys.configureControl)

    let buttons values = Ui.flow values

    let renderEditorRow (frame: PanelRenderFrame) (onAccept: (unit -> unit) option) (label: string) editor onChange =
        let width = frame.width
        let configurePanelEditor = renderConfigurePanelEditor frame
        let metricName = renderMetricName frame

        Ui.horizontal
            [ (text (label + ": "))
                  .FixedWidth(
                      min
                          (label.Length + 2)
                          (if width >= 30 then
                               max 14 (width / 3)
                           else
                               max 1 (width / 3))
                  )
              Ui.editor
                  { Editor = editor
                    OnChange = onChange
                    Prompt = ""
                    PromptStyle = Style.Default
                    Placeholder = ""
                    Wrap = false
                    Multiline = false
                    MaximumRows = 1 }
              |> Ui.key (metricName "entry" label)
              |> Ui.fixedHeight 1
              |> Ui.bind (fun bindings ->
                  configurePanelEditor editor onChange bindings

                  onAccept
                  |> Option.iter (fun accept -> TerminalKeys.configureEditorAccept accept bindings)) ]
        |> Ui.fixedHeight 1

    let renderEntryAccept (frame: PanelRenderFrame) label key value onAccept =
        let actions = frame.actions

        let panel = frame.panel
        let change = renderChange frame

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let editorRow = renderEditorRow frame (Some onAccept)

        let editor = ClientEditors.panelEditor actions.target key value frame.state

        editorRow label editor (fun next ->
            match key with
            | PanelField.Default name when next.Text <> editor.Text ->
                change (PanelAction.EditDefault(name, next, settingsVersion))
            | _ -> change (PanelAction.SetField(key, next)))

    let renderEntry (frame: PanelRenderFrame) label key value =
        let actions = frame.actions

        let panel = frame.panel
        let change = renderChange frame

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let editorRow = renderEditorRow frame None

        let editor = ClientEditors.panelEditor actions.target key value frame.state

        editorRow label editor (fun next ->
            match key with
            | PanelField.Default name when next.Text <> editor.Text ->
                change (PanelAction.EditDefault(name, next, settingsVersion))
            | _ -> change (PanelAction.SetField(key, next)))

    let renderPageEntryAccept (frame: PanelRenderFrame) label key value onAccept =
        let panel = frame.panel
        let changePage = renderChangePage frame
        let editorRow = renderEditorRow frame (Some onAccept)

        editorRow label (ClientEditors.pageEditor panel key value frame.state) (fun next ->
            changePage (PanelAction.SetField(key, next)))

    let renderPageEntry (frame: PanelRenderFrame) label key value =
        let panel = frame.panel
        let changePage = renderChangePage frame
        let editorRow = renderEditorRow frame None

        editorRow label (ClientEditors.pageEditor panel key value frame.state) (fun next ->
            changePage (PanelAction.SetField(key, next)))

    let renderListNamed (frame: PanelRenderFrame) slot (values: (string * string * (unit -> unit)) list) =
        let panel = frame.panel
        let height = frame.height
        let invoke callback value = renderInvoke frame callback value
        let changePage = renderChangePage frame
        let fileBrowser = TerminalLayout.isFileBrowser panel.name

        let listHeight =
            match panel.name with
            | PanelKind.Sessions -> max 1 (defaultArg height 18 - 7)
            | PanelKind.Search -> max 1 (defaultArg height 18 - 4)
            | _ -> max 1 (min 10 (defaultArg height 18 - 4))

        let listSelections = panel.view.listSelections


        let rows =
            if panel.name = PanelKind.Search then
                listHeight
            else
                max 1 (min listHeight values.Length)

        if values.IsEmpty then
            (text "No matching items.").FixedHeight(rows)
        else
            let key = { panel = panel.name; slot = slot }

            let selected =
                match listSelections.TryFind key with
                | Some saved ->
                    values
                    |> List.tryFindIndex (fun (id, _, _) -> id = saved)
                    |> Option.defaultValue 0
                | None -> 0

            let widget =
                Ui.listBox
                    { Items = values |> List.map (fun (_, label, _) -> safeDisplay label)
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
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let panelState = ClientState.panelState state

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let defaultsDraft = panelState.settings.defaultsDraft
        let defaultValues = ClientEditors.defaultValues actions.target panelState state
        let savingDefaults = ClientRequests.savingDefaults state

        let button = renderButton frame

        if savingDefaults then
            rows.Add(text "Saving defaults. New edits remain in the draft.")

        rows.Add(
            button "Refresh saved settings" (fun () -> dispatch (ClientAction.QuerySettings(SettingsRequest.Get None)))
        )

        match defaultsDraft with
        | None -> ()
        | Some draft ->
            rows.Add(text (sprintf "%d edited default fields" defaultValues.Count))

            for KeyValue(name, value) in defaultValues do
                rows.Add(text ("Pending " + name.key + ": " + value))

            if draft.version <> settingsVersion then
                rows.Add(text "Configuration changed. Review the saved values before keeping these edits.")

                for name in defaultValues.Keys do
                    rows.Add(text ("Saved " + name.key + ": " + SettingFields.savedField name settings))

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
        let preferences = (fun () -> (frame.actions.current ()).interaction.preferences)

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

        let control =
            if reading then
                panel.name.key
            else
                panel.name.key + ":" + slot.key

        let key =
            ReaderKey.Panel(state.selected, panel.name, if reading then None else Some slot)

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
                |> fun value -> value.SetSimpleSymbols((preferences ()).simpleSymbols)

            let changedSource =
                saved.Entries
                |> List.tryHead
                |> Option.forall (fun previous -> previous.id <> entry.id)

            let next = saved.SetEntries [ entry ]
            if changedSource then next.Reveal entry.id else next

        // Collect prepared view state once, before layout and drawing.
        prepareReader |> Option.iter (fun prepare -> prepare key (reader ()))

        ConversationView.element
            (control + ":display")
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
                TerminalKeys.bindAction bindings KeyActionId.PanelDismiss (fun () -> renderClose frame ())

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

            rows.Add(text status)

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
        let ellipsis = frame.ellipsis
        let fileBrowser = TerminalLayout.isFileBrowser panel.name
        let view = ClientState.conversation state
        let button = renderButton frame
        let reading = panel.name = PanelKind.Reader
        let close = renderClose frame

        if reading then
            let reader = panel.reader |> Option.defaultValue ReaderPanelState.Empty

            let prefix =
                if reader.source = ReaderSource.Capture then
                    "captured snapshot · "
                else
                    "file snapshot · "

            let loading =
                if panel.notice.IsNone && panel.request.IsSome then
                    [ TerminalTheme.secondary palette (" · Loading" + ellipsis) ]
                else
                    []

            rows.Add(
                Ui.horizontal
                    [ (Ui.spans
                          Ellipsis
                          [ TerminalTheme.strong palette (safeDisplay (prefix + reader.path)) :: loading ])
                          .FillWidth()
                      button
                          (if defaultArg unread false then
                               "Back · new output"
                           else
                               "Back")
                          close ]
                |> Ui.fixedHeight 1
            )

            panel.notice |> Option.iter (text >> rows.Add)
        elif panel.name = PanelKind.Preferences || panel.name = PanelKind.Reference then
            ()
        else
            let title =
                panel.name.key.Substring(0, 1).ToUpperInvariant() + panel.name.key.Substring(1)

            // Pending state shares the title row, so controls below keep their positions
            // when the response arrives and a click cannot land on a shifted control.
            let loading =
                if panel.notice.IsNone && panel.request.IsSome then
                    [ TerminalTheme.secondary
                          palette
                          ((if panel.name = PanelKind.Question then
                                " · Submitting"
                            else
                                " · Loading")
                           + ellipsis) ]
                else
                    []

            if fileBrowser then
                rows.Add(
                    Ui.horizontal
                        [ (TerminalTheme.line (
                              [ TerminalTheme.strong palette (safeDisplay title)
                                TerminalTheme.secondary palette (safeDisplay (" · " + view.workdir)) ]
                              @ loading
                          ))
                              .FillWidth()
                          button "Back" close ]
                    |> Ui.fixedHeight 1
                )
            else
                rows.Add(
                    buttons
                        [ TerminalTheme.line (TerminalTheme.strong palette (safeDisplay title) :: loading)
                          button "Back" close ]
                )

                rows.Add(
                    Ui.spans
                        Clip
                        [ [ Ui.span
                                (String.replicate (max 1 frame.width) (if frame.ellipsis = "..." then "-" else "─"))
                                (TerminalTheme.foreground palette.Hairline) ] ]
                    |> Ui.fixedHeight 1
                )

            panel.notice |> Option.iter (text >> rows.Add)

    let renderSectionHeader (frame: PanelRenderFrame) (title: string) =
        let palette = frame.palette
        let width = max 1 frame.width
        let titleText = safeDisplay title

        let ruleChar = if frame.ellipsis = "..." then "-" else "─"

        let gap = max 0 (width - TextWidth.measure titleText - 1)

        Ui.spans
            Clip
            [ [ Ui.span
                    titleText
                    (TerminalTheme.foreground palette.Accent
                     |> Style.withAttributes TextAttributes.Bold)
                if gap > 0 then
                    Ui.span (" " + String.replicate gap ruleChar) (TerminalTheme.foreground palette.Hairline) ] ]
        |> Ui.fixedHeight 1

    let renderKvGrid (frame: PanelRenderFrame) (pairs: (string * string) list) =
        let palette = frame.palette

        Ui.vertical
            [ for key, value in pairs do
                  let keyStr = safeDisplay key + " "
                  let valStr = safeDisplay value

                  yield
                      Ui.horizontal
                          [ Ui.spans Clip [ [ Ui.span keyStr (TerminalTheme.foreground palette.Muted) ] ]
                            |> Ui.fixedWidth (TextWidth.measure keyStr)
                            Ui.wrapped valStr |> Ui.fillWidth ] ]

    let renderSegmented (frame: PanelRenderFrame) (options: (string * string * bool * (unit -> unit)) list) =
        let invoke callback value = renderInvoke frame callback value
        let metricName = renderMetricName frame
        let palette = frame.palette

        Ui.flow
            [ for keyLabel, label, active, action in options do
                  let style =
                      if active then
                          TerminalTheme.foreground palette.Accent
                          |> Style.withAttributes TextAttributes.Bold
                      else
                          TerminalTheme.foreground palette.Muted

                  yield
                      Ui.styledButton style (safeDisplay label) (invoke action)
                      |> Ui.key (metricName "button" keyLabel)
                      |> Ui.bind (TerminalKeys.configureControl) ]

    let renderToggleRow (frame: PanelRenderFrame) (buttonLabel: string) (active: bool) (action: unit -> unit) =
        let palette = frame.palette
        let button = renderButton frame

        let indicator =
            if active then
                (if frame.ellipsis = "..." then "*" else "●")
            else
                (if frame.ellipsis = "..." then "o" else "○")

        Ui.horizontal
            [ Ui.spans
                  Clip
                  [ [ Ui.span
                          (indicator + " ")
                          (TerminalTheme.foreground (if active then palette.Accent else palette.Muted)) ] ]
              |> Ui.fixedWidth 2
              button buttonLabel action ]

    let renderBlastRadiusBanner (frame: PanelRenderFrame) (headline: string) (detail: string) =
        let palette = frame.palette
        let barChar = if frame.ellipsis = "..." then "| " else "┃ "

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
