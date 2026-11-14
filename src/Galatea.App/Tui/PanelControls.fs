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

        let pageId = frame.pageId

        match pageId with
        | Some id -> dispatch (ClientAction.FromPage(id, commands))
        | None -> commands |> List.iter dispatch

    let renderDispatch (frame: PanelRenderFrame) action =
        let dispatchMany = renderDispatchMany frame

        dispatchMany [ action ]

    let renderInvoke (frame: PanelRenderFrame) callback value =
        let current = frame.actions.current

        let pageId = frame.pageId

        if pageId |> Option.forall (fun id -> ClientPanels.isActive id (current ())) then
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
            let state = current ()

            if state.panel.IsSome then
                dispatch ClientAction.ClosePanel
            elif state.workView = ClientWorkView.Settings then
                dispatch ClientAction.CloseSettings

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

        let panel = frame.panel
        let pageId = frame.pageId

        pageId
        |> Option.bind (fun id -> (current ()).panels.TryFind id)
        |> Option.map _.view
        |> Option.defaultValue panel.view

    let renderLivePage (frame: PanelRenderFrame) () =
        let current = frame.actions.current

        frame.pageId
        |> Option.bind (fun id -> (current ()).panels.TryFind id)
        |> Option.defaultValue frame.panel

    let renderSessionQuery (frame: PanelRenderFrame) () =
        let current = frame.actions.current

        ClientState.sessionQuery (renderLivePage frame ()) (current ())

    let renderChangePage (frame: PanelRenderFrame) action =
        let pageId = frame.pageId
        let dispatch = renderDispatch frame

        pageId
        |> Option.iter (fun id -> dispatch (ClientAction.UpdatePanel(PanelOwner.Page(id), action)))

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
                |> Option.map string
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
            [ (text (label + ": ")).FixedWidth(min (label.Length + 2) (max 1 (width / 3)))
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
        let current = frame.actions.current

        let panel = frame.panel
        let staged = panel.view.staged

        let workspace = renderWorkspace frame

        let version =
            if offset = 0L then
                None
            else
                (ClientState.conversation (current ())).reader
                |> Option.bind _.data
                |> Option.bind ClientPanelData.workspaceText
                |> Option.map _.version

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
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let reading = panel.name = PanelKind.Reader

        let closeAction =
            if reading then
                ClientAction.CloseReader
            elif panel.name = PanelKind.Settings then
                ClientAction.CloseSettings
            else
                ClientAction.ClosePanel


        dispatch closeAction

    let renderRefresh (frame: PanelRenderFrame) () =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let directoryRoot = panel.tree.root

        let path = ClientEditors.pageText panel PanelField.Path "." frame.state
        let showIgnored = panel.view.showIgnored
        let workspace = renderWorkspace frame
        let readerActions = panel.name = PanelKind.ReaderActions

        let payload =
            if readerActions then
                ClientState.readerPanel state |> Option.bind _.data
            else
                panel.data

        let workspaceReply = payload |> Option.bind ClientPanelData.workspace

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
        let inspected = (ClientState.conversation state).reader


        let control =
            if reading then
                panel.name.key
            else
                panel.name.key + ":" + slot.key

        let key =
            ReaderKey.Panel(state.selected, panel.name, if reading then None else Some slot)

        let entry =
            if reading then
                inspected |> Option.bind TerminalPanelState.sourceEntry |> Option.get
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
            ignore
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
        let height = frame.height
        let unread = frame.unread
        let rows = frame.rows
        let palette = frame.palette
        let ellipsis = frame.ellipsis
        let dispatch = renderDispatch frame
        let fileBrowser = TerminalLayout.isFileBrowser panel.name
        let view = ClientState.conversation state
        let button = renderButton frame
        let reading = panel.name = PanelKind.Reader
        let readerActions = panel.name = PanelKind.ReaderActions
        let inspected = (ClientState.conversation state).reader

        let captured =
            inspected |> Option.exists (fun reader -> reader.kind = PanelKind.Reference)

        let payload =
            if readerActions then
                ClientState.readerPanel state |> Option.bind _.data
            else
                panel.data

        let workspaceText = payload |> Option.bind ClientPanelData.workspaceText

        let close = renderClose frame

        if reading then
            let title = inspected |> Option.map _.path |> Option.defaultValue ""
            let compact = defaultArg height 18 < 8

            rows.Add(
                Ui.spans
                    Ellipsis
                    [ [ Ui.span
                            (safeDisplay (
                                (if captured then
                                     "captured snapshot · "
                                 else
                                     "file snapshot · ")
                                + title
                            ))
                            Style.Default ] ]
                |> Ui.fixedHeight 1
            )

            rows.Add(
                buttons
                    [ if not compact then
                          button "Files" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Files))
                          button "Changes" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Changes))
                      button "Actions" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.ReaderActions))
                      button
                          (if compact && defaultArg unread false then
                               "Back · new output"
                           elif defaultArg unread false then
                               "Back to conversation · new output"
                           else
                               "Back to conversation")
                          close ]
            )

            rows.Add(
                text (
                    panel.notice
                    |> Option.defaultValue (
                        if panel.request.IsSome then
                            "Loading" + ellipsis
                        else
                            workspaceText
                            |> Option.bind _.comparison
                            |> Option.map _.key
                            |> Option.defaultValue ""
                    )
                )
            )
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

            panel.notice |> Option.iter (text >> rows.Add)

    let renderReaderActionsHeading (frame: PanelRenderFrame) =
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let readerActions = panel.name = PanelKind.ReaderActions

        if readerActions then
            rows.Add(
                buttons
                    [ button "Files" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Files))
                      button "Changes" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Changes)) ]
            )
