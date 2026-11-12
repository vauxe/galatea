namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Galatea.Terminal
open Galatea.Protocol

/// Panel drafts are client editing state; accepted execution facts remain in ClientState.
type TerminalPanelActions =
    { target: string
      current: unit -> ClientSnapshot
      dispatch: ClientAction -> unit
      append: string -> string -> unit
      palette: unit -> TerminalPalette
      reconnect: unit -> unit
      openLink: string -> unit
      revealResult: HistoryTarget -> unit }

type SessionListRow =
    { id: string
      label: string
      hasChildren: bool }

    override this.ToString() = this.label

module TerminalHelp =
    let content =
        let configured action =
            ClientKeys.keysFor action |> String.concat ", "

        let shortcuts =
            ClientKeys.actions
            |> List.groupBy _.scope
            |> List.map (fun (scope, actions) ->
                string scope
                + "\n"
                + (actions
                   |> List.map (fun action -> action.label + ": " + configured action.id)
                   |> String.concat "\n"))
            |> String.concat "\n\n"

        "Send or execute: "
        + configured KeyActionId.ComposerSend
        + ". Insert a newline: "
        + configured KeyActionId.ComposerNewline
        + ". A trailing backslash also adds a line.\n\n"
        + "Interrupt, clear input, or quit: "
        + configured KeyActionId.ComposerInterrupt
        + ". In a picker or Settings, this returns without applying edits or interrupting the agent. In the conversation, active work and pending interruption keep the draft. When idle, a nonempty composer draft is cleared with undo; an empty composer exits only when no panel or unsent reference remains.\n\n"
        + "Exit or delete forward: "
        + configured KeyActionId.ComposerExit
        + ". An empty composer exits only when no panel or unsent reference remains; otherwise it deletes forward. /quit exits explicitly.\n\n"
        + "Move between controls and reading areas: "
        + configured KeyActionId.PanelNextControl
        + " / "
        + configured KeyActionId.PanelPreviousControl
        + ". Dismiss a panel or selection: "
        + configured KeyActionId.PanelDismiss
        + ". With no active interaction, this interrupts running work and preserves the draft. When idle with an empty composer, press it twice to edit a previous prompt.\n\n"
        + "Type / at the start of the message editor to find actions above it. Keep typing to filter; Up/Down select and Tab completes without running. "
        + configured KeyActionId.ComposerSend
        + " runs the selected action; "
        + configured KeyActionId.PanelDismiss
        + " hides suggestions and keeps the text. Actions also include the selected message and open file; readers have an Actions button.\n\n"
        + "Direct commands: "
        + (ClientCommands.registry |> List.choose _.slash |> String.concat ", ")
        + ". /clear starts a new conversation; previous Sessions and their work remain.\n\n"
        + "Conversation selection: "
        + configured KeyActionId.ConversationSelect
        + " starts or finishes; "
        + configured KeyActionId.ConversationClearSelection
        + " clears. Reading controls: arrows move the reader; PageUp/Down scroll; Ctrl+Home/End move to the ends; Shift+arrows extend selection. In the composer, Up/Down browse inputs from this Session and mode when empty or already browsing, and otherwise move through multiline text.\n\n"
        + "With an empty message and no running work, press Esc twice to choose a previous prompt. Enter rewinds and restores it for editing; Esc cancels. /fork continues in a new Session. Type ! at the start to enter Shell mode. Use the Message button or Backspace on an empty shell draft to return. Commands run locally without interactive input while this client stays usable; Ctrl+C cancels a running command. Sharing records the captured result without waking the agent. @ finds files to attach. Pasting never executes commands.\n\n"
        + "Key bindings\n"
        + shortcuts

module SessionListPresentation =
    let rowsWithSymbols simpleSymbols (state: ClientSnapshot) (loaded: SessionListEntry list) (expanded: Set<string>) =
        let callsBySession =
            state.calls
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.groupBy _.session
            |> Seq.map (fun (session, calls) -> session, Seq.toList calls)
            |> Map.ofSeq

        let latestItems =
            state.conversations
            |> Map.fold
                (fun activity _ conversation ->
                    match conversation.session with
                    | None -> activity
                    | Some session ->
                        let latest =
                            conversation.items
                            |> Map.fold
                                (fun latest _ item -> max latest (item.recordPosition |> Option.defaultValue 0L))
                                0L

                        activity
                        |> Map.change session (fun prior -> Some(max latest (Option.defaultValue 0L prior))))
                Map.empty

        let liveEntry (item: SessionListEntry) =
            let id = item.snapshot.session

            match state.sessions |> Map.tryFind id with
            | None -> item
            | Some snapshot ->
                let sessionCalls = callsBySession.TryFind id |> Option.defaultValue []

                let active =
                    sessionCalls
                    |> Seq.filter (fun call -> call.state = CallRunState.Blocked || call.state = CallRunState.Running)
                    |> Seq.sortBy (fun call -> (if call.state = CallRunState.Blocked then 0 else 1), -call.sequence)
                    |> Seq.tryHead

                let priority, activity =
                    match active with
                    | Some call when call.state = CallRunState.Blocked -> 0L, "Needs resolution: " + call.target.name
                    | _ when snapshot.state = SessionRunState.Blocked -> 0L, "Needs resolution"
                    | _ when snapshot.state = SessionRunState.Paused -> 0L, "Paused"
                    | _ when snapshot.state = SessionRunState.Stopped -> 0L, "Stopped"
                    | _ when snapshot.goal |> Option.exists (fun goal -> goal.state = GoalRunState.Waiting) ->
                        0L, "Goal waiting: " + snapshot.goal.Value.reason
                    | _ when snapshot.state = SessionRunState.Ended -> 2L, "Ended"
                    | Some call -> 1L, "Running " + call.target.name
                    | _ when snapshot.state = SessionRunState.Running -> 1L, "Running model request"
                    | _ when snapshot.state = SessionRunState.Runnable -> 1L, "Ready to respond"
                    | _ -> 2L, "Idle"

                let lastActivity =
                    sessionCalls
                    |> List.fold
                        (fun latest call -> max latest call.sequence)
                        (max (item.last_activity) (latestItems.TryFind id |> Option.defaultValue 0L))

                { snapshot = snapshot
                  priority = priority
                  activity = activity
                  last_activity = lastActivity }

        // Keep the accepted page's order stable while live updates revise row labels.
        let entries = loaded

        let order (item: SessionListEntry) =
            item.priority, -(item.last_activity), item.snapshot.session

        let known = entries |> List.map _.snapshot.session |> Set.ofList

        let childrenByParent =
            entries
            |> List.groupBy (fun entry -> entry.snapshot.parent |> Option.defaultValue "")
            |> Map.ofList
            |> Map.map (fun _ children -> List.sortBy order children)

        let children parent =
            childrenByParent.TryFind parent |> Option.defaultValue []

        let familyOrders = Dictionary<string, int64 * int64 * string>()

        let rec groupOrder (item: SessionListEntry) =
            let id = item.snapshot.session

            match familyOrders.TryGetValue id with
            | true, value -> value
            | _ ->
                let priority, activity =
                    children id
                    |> List.fold
                        (fun (priority, activity) child ->
                            let childPriority, childActivity, _ = groupOrder child
                            min priority childPriority, min activity childActivity)
                        (item.priority, -(item.last_activity))

                let value = priority, activity, id
                familyOrders.Add(id, value)
                value

        let rec visibleChildren parent =
            children parent
            |> List.collect (fun item ->
                let id = item.snapshot.session

                if Set.contains id expanded then
                    item :: visibleChildren id
                else
                    [ item ])

        entries
        |> List.filter (fun item ->
            let parent = item.snapshot.parent |> Option.defaultValue ""
            parent = "" || not (Set.contains parent known))
        |> List.sortBy groupOrder
        |> List.collect (fun item ->
            let id = item.snapshot.session

            if Set.contains id expanded then
                item :: visibleChildren id
            else
                [ item ])
        |> List.map liveEntry
        |> List.map (fun item ->
            let id = item.snapshot.session
            let parent = item.snapshot.parent |> Option.defaultValue ""

            let binding = item.snapshot.binding

            let childCount = children id |> List.length

            let marker =
                if Set.contains id expanded then
                    if simpleSymbols then "[-]" else "▾"
                elif simpleSymbols then
                    "[+]"
                else
                    "▸"

            let prefix =
                if parent <> "" then
                    if childCount > 0 then
                        if simpleSymbols then
                            "    " + marker + " "
                        else
                            "  ↳ " + marker + " "
                    else if simpleSymbols then
                        "    "
                    else
                        "  ↳ "
                elif childCount > 0 then
                    marker + " "
                else
                    "  "

            { id = id
              label =
                prefix
                + SessionDisplay.listed item
                + (if simpleSymbols then "; " else " · ")
                + item.activity
                + (if simpleSymbols then "; " else " · ")
                + binding.workdir
              hasChildren = childCount > 0 })

    let rows state loaded expanded =
        rowsWithSymbols false state loaded expanded

/// Reconcile accepted reader source changes before constructing the view.
module TerminalPanelState =
    let sourceEntry (reader: ClientReader) =
        reader.data
        |> Option.map (fun data ->
            let identity, text =
                match data with
                | ClientPanelData.Workspace(WorkspaceReply.Preview page)
                | ClientPanelData.Workspace(WorkspaceReply.GitDiff(_, page)) ->
                    JsonSerializer.Serialize(
                        (reader.kind.key, page.path, page.version, page.comparison, page.rangeStart)
                    ),
                    defaultArg page.text ""
                | ClientPanelData.Workspace(WorkspaceReply.Capture capture) ->
                    JsonSerializer.Serialize((reader.kind.key, capture.token, capture.digest)),
                    defaultArg capture.preview ""
                | _ -> JsonSerializer.Serialize((reader.kind.key, reader.path)), ""

            { id = identity
              kind = TranscriptKind.Source
              summary = TranscriptSummary.plain ""
              text = text
              complete = true
              state = ItemState.Complete
              expanded = true })

    let commitPrepared (prepared: Map<ReaderKey, TranscriptState>) (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    readers =
                        (state.interaction.readers, prepared)
                        ||> Map.fold (fun readers key value -> readers.Add(key, value)) } }

    let reconcileReaders (state: ClientSnapshot) =
        let readers =
            (state.interaction.readers, state.conversations |> Map.toList)
            ||> List.fold (fun readers (target, conversation) ->
                match
                    conversation.reader
                    |> Option.bind (fun reader -> reader.data |> Option.map (fun data -> reader, data))
                with
                | None -> readers
                | Some(reader, _) ->
                    let entry = sourceEntry reader |> Option.get
                    let key = ReaderKey.Panel(target, PanelKind.Reader, None)
                    let saved = readers.TryFind key |> Option.defaultWith (fun () -> TranscriptState())

                    let changedSource =
                        saved.Entries
                        |> List.tryHead
                        |> Option.forall (fun previous -> previous.id <> entry.id)

                    let next = saved.SetEntries [ entry ]
                    let next = if changedSource then next.Reveal entry.id else next
                    readers.Add(key, next))

        { state with
            interaction =
                { state.interaction with
                    readers = readers } }

type private ToolDetailsRenderCache =
    { detailsItem: ClientItem
      detailsCall: CallSnapshot option
      detailsRecords: ClientItem list
      detailsRecordsLoaded: bool
      detailsProjection: ToolDetailsProjection
      renderedBody: string }

module ItemCaptureSource =
    let contextWorkspace (state: ClientSnapshot) =
        let origin =
            state.interaction.panelReturn
            |> Option.filter (fun (owner, _, _) ->
                owner = state.selected
                && (state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Item)))
            |> Option.bind (fun (_, panel, _) -> state.panels.TryFind panel |> Option.bind _.data)
            |> Option.bind ClientPanelData.workspaceText

        origin
        |> Option.orElseWith (fun () ->
            (ClientState.conversation state).reader
            |> Option.bind _.data
            |> Option.bind ClientPanelData.workspaceText)

    let private workspaceSource includeRange (page: WorkspaceText) : CaptureSource =
        let comparison = defaultArg (page.comparison |> Option.map _.key) ""

        let baseName, targetName =
            match page.comparison with
            | None -> None, None
            | Some DiffComparison.HeadToIndex -> Some "HEAD", Some "index"
            | Some DiffComparison.EmptyToWorkingTree -> Some "empty", Some "working tree"
            | Some _ -> Some "index", Some "working tree"

        { kind =
            if page.comparison.IsSome then
                CaptureKind.Diff
            else
                CaptureKind.Text
          id =
            if comparison = "" then
                page.path
            else
                page.path + ":" + comparison
          path = Some page.path
          version = Some page.version
          baseVersion = baseName
          target = targetName
          rangeStart = if includeRange then Some page.rangeStart else None
          rangeEnd = if includeRange then Some page.rangeEnd else None }

    let fromWorkspace page = workspaceSource true page

    let fromContext (contextId: string) (previewSource: WorkspaceText option) selected (item: ClientItem option) =
        match previewSource with
        | Some page when contextId <> "" && page.path = contextId -> workspaceSource (not selected) page
        | _ ->
            { kind =
                if selected || (item |> Option.exists (fun item -> item.kind = ItemKind.Tool)) then
                    CaptureKind.Text
                elif item |> Option.exists (fun item -> item.call.IsSome) then
                    CaptureKind.Log
                else
                    CaptureKind.Message
              id = contextId
              path = None
              version = None
              baseVersion = None
              target = None
              rangeStart = None
              rangeEnd = None }

type private PanelRenderFrame =
    { state: ClientSnapshot
      panel: ClientPanel
      pageId: int64 option
      width: int
      height: int option
      unread: bool option
      capabilities: TerminalCapabilities option
      persistPreferences: bool option
      prepareReader: (ReaderKey -> TranscriptState -> unit) option
      palette: TerminalPalette
      ellipsis: string
      rows: ResizeArray<Element>
      mutable enterAction: unit -> unit }

type TerminalPanels(actions: TerminalPanelActions) =
    let dispatch = actions.dispatch
    let current = actions.current
    let append = actions.append
    let preferences () = (current ()).interaction.preferences
    let mutable toolDetailsCache: ToolDetailsRenderCache option = None

    let sameCall left right =
        match left, right with
        | Some first, Some second -> obj.ReferenceEquals(first, second)
        | None, None -> true
        | _ -> false

    let readableToolDetails item call records recordsLoaded =
        match toolDetailsCache with
        | Some cached when
            obj.ReferenceEquals(cached.detailsItem, item)
            && sameCall cached.detailsCall call
            && obj.ReferenceEquals(cached.detailsRecords, records)
            && cached.detailsRecordsLoaded = recordsLoaded
            ->
            cached.detailsProjection, cached.renderedBody
        | _ ->
            let projection = ToolPresentation.detailProjection item records

            let text =
                ToolPresentation.detailText
                    item
                    projection
                    recordsLoaded
                    (call |> Option.bind _.result)
                    (call |> Option.bind _.problem)

            toolDetailsCache <-
                Some
                    { detailsItem = item
                      detailsCall = call
                      detailsRecords = records
                      detailsRecordsLoaded = recordsLoaded
                      detailsProjection = projection
                      renderedBody = text }

            projection, text

    let savedReader key =
        (current ()).interaction.readers.TryFind key

    let fieldEditor field fallback =
        ClientEditors.panelEditor actions.target field fallback (current ())

    let fieldText field fallback =
        ClientEditors.panelText actions.target field fallback (current ())

    let change action =
        if (current ()).selected = actions.target then
            dispatch (ClientAction.UpdatePanel(PanelOwner.Conversation(actions.target), action))

    let safeDisplay (value: string) =
        let output = StringBuilder(value.Length)

        for character in value do
            if character = '\n' || character = '\t' || not (Char.IsControl character) then
                output.Append character |> ignore
            else
                output.Append '�' |> ignore

        output.ToString()

    let renderDispatchMany (frame: PanelRenderFrame) commands =
        let pageId = frame.pageId

        match pageId with
        | Some id -> dispatch (ClientAction.FromPage(id, commands))
        | None -> commands |> List.iter dispatch

    let renderDispatch (frame: PanelRenderFrame) action =
        let dispatchMany = renderDispatchMany frame

        dispatchMany [ action ]

    let renderInvoke (frame: PanelRenderFrame) callback value =
        let pageId = frame.pageId

        if pageId |> Option.forall (fun id -> ClientPanels.isActive id (current ())) then
            callback value

    let renderActions (frame: PanelRenderFrame) =
        let invoke callback value = renderInvoke frame callback value

        { actions with
            openLink = invoke actions.openLink
            reconnect = invoke actions.reconnect
            revealResult = invoke actions.revealResult }

    let renderConfigurePanelEditor (frame: PanelRenderFrame) editor onChange (bindings: Bindings) =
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
        let panel = frame.panel
        let pageId = frame.pageId

        pageId
        |> Option.bind (fun id -> (current ()).panels.TryFind id)
        |> Option.map _.view
        |> Option.defaultValue panel.view

    let renderLivePage (frame: PanelRenderFrame) () =
        frame.pageId
        |> Option.bind (fun id -> (current ()).panels.TryFind id)
        |> Option.defaultValue frame.panel

    let renderSessionQuery frame () =
        ClientState.sessionQuery (renderLivePage frame ()) (current ())

    let renderChangePage (frame: PanelRenderFrame) action =
        let pageId = frame.pageId
        let dispatch = renderDispatch frame

        pageId
        |> Option.iter (fun id -> dispatch (ClientAction.UpdatePanel(PanelOwner.Page(id), action)))

    let renderChange (frame: PanelRenderFrame) action =
        let dispatch = renderDispatch frame
        let actions = renderActions frame

        if (current ()).selected = actions.target then
            dispatch (ClientAction.UpdatePanel(PanelOwner.Conversation(actions.target), action))

    let renderEditDefault (frame: PanelRenderFrame) name value =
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
        let state = frame.state
        let panelState = ClientState.panelModel state

        let defaultValues = ClientEditors.defaultValues actions.target panelState state

        defaultValues.TryFind name |> Option.defaultValue fallback

    let renderMetricName (frame: PanelRenderFrame) kind label =
        let panel = frame.panel

        if label = "" then
            panel.name.key + ":" + kind
        else
            panel.name.key + ":" + kind + ":" + label

    let renderDraftFor (frame: PanelRenderFrame) field =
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
        let change = renderChange frame
        let editDefault = renderEditDefault frame

        match field with
        | PanelField.Default name -> editDefault name value
        | key ->
            let editor = fieldEditor key value
            change (PanelAction.SetField(key, if editor.Text = value then editor else editor.Replace value))

    let renderLiveDraft (frame: PanelRenderFrame) () =
        let state = frame.state
        let panel = frame.panel
        let panelState = ClientState.panelModel state

        let defaultsDraft = panelState.defaultsDraft

        let selectedField =
            if panelState.settingsScope = SettingsScope.Defaults then
                defaultsDraft |> Option.bind _.selectedField
            else
                panelState.selectedSessionField

        let settingsScope = panelState.settingsScope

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
        let panelState = ClientState.panelModel state

        let defaultsDraft = panelState.defaultsDraft

        let selectedField =
            if panelState.settingsScope = SettingsScope.Defaults then
                defaultsDraft |> Option.bind _.selectedField
            else
                panelState.selectedSessionField

        let settingsScope = panelState.settingsScope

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

    let renderEditorRow (frame: PanelRenderFrame) (label: string) editor onChange =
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

                  TerminalKeys.configureEditorAccept (fun () -> frame.enterAction ()) bindings) ]
        |> Ui.fixedHeight 1

    let renderEntry (frame: PanelRenderFrame) label key value =
        let panel = frame.panel
        let change = renderChange frame

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let editorRow = renderEditorRow frame

        let editor = ClientEditors.panelEditor actions.target key value frame.state

        editorRow label editor (fun next ->
            match key with
            | PanelField.Default name when next.Text <> editor.Text ->
                change (PanelAction.EditDefault(name, next, settingsVersion))
            | _ -> change (PanelAction.SetField(key, next)))

    let renderPageEntry (frame: PanelRenderFrame) label key value =
        let panel = frame.panel
        let changePage = renderChangePage frame
        let editorRow = renderEditorRow frame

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
                        for alias, original in [ "Left", Key.Down; "Right", Key.Up ] do
                            bindings.TryFind(KeyPress.Of original)
                            |> Option.iter (fun action -> TerminalKeys.bind bindings alias action))

            if fileBrowser then
                widget.FillHeight()
            else
                widget.FixedHeight(rows)

    let renderList (frame: PanelRenderFrame) values =
        let listNamed = renderListNamed frame

        listNamed PanelListSlot.Main values

    let renderQuery (frame: PanelRenderFrame) action =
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
        let dispatch = renderDispatch frame
        let actions = renderActions frame

        let state = current ()

        if state.selected = actions.target then
            dispatch (ClientState.control create state)

    let renderDefaultDraftControls (frame: PanelRenderFrame) () =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let panelState = ClientState.panelModel state

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let defaultsDraft = panelState.defaultsDraft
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
        let state = frame.state
        let panel = frame.panel
        let width = frame.width
        let height = frame.height
        let prepareReader = frame.prepareReader
        let palette = frame.palette
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let replaceReader = renderReplaceReader frame
        let panelState = ClientState.panelModel state

        let contextId = panelState.contextId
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

    let renderReferencePanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        let candidates = ClientComposer.referenceCandidates state
        let selected = ClientComposer.referenceSelected state |> Option.map _.path

        rows.Add(
            text (
                if panel.request.IsSome then
                    "Searching references…"
                else
                    let action = if candidates.IsEmpty then " search" else " attach"

                    let keys action =
                        ClientKeys.keysFor action |> String.concat "/"

                    "References · "
                    + keys KeyActionId.ComposerSend
                    + action
                    + " · "
                    + keys KeyActionId.PanelDismiss
                    + " close"
            )
        )

        if candidates.IsEmpty && panel.request.IsNone then
            rows.Add(text "No matching references")

        rows.Add(
            Ui.listBox
                { Items = candidates |> List.map _.path
                  ViewKey = Some(panel.listViewKey PanelListSlot.Completion)
                  Selected =
                    candidates
                    |> List.tryFindIndex (fun item -> Some item.path = selected)
                    |> Option.defaultValue 0
                  OnFocus =
                    fun index ->
                        candidates
                        |> List.tryItem index
                        |> Option.iter (fun item ->
                            changePage (
                                PanelAction.SelectList(
                                    { panel = PanelKind.Reference
                                      slot = PanelListSlot.Completion },
                                    item.path
                                )
                            ))
                  OnActivate =
                    fun index ->
                        candidates
                        |> List.tryItem index
                        |> Option.iter (fun item ->
                            dispatch (
                                ClientState.workspace (WorkspaceAction.CaptureFile(item.path, 0L, None, None)) state
                            )) }
            |> Ui.key "reference:completion"
            |> Ui.fixedHeight (max 1 (min 6 candidates.Length))
        )

        panel.notice |> Option.iter (Ui.wrapped >> rows.Add)

    let renderQuestionPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let view = ClientState.conversation state
        let draftFor = renderDraftFor frame
        let button = renderButton frame
        let entry = renderEntry frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        let pending = ClientState.pendingAnswers state

        for id, question, answer in pending do
            rows.Add(
                display
                    (ReaderSlot.Recovered id)
                    "Answer awaiting confirmation"
                    ("Question: " + question + "\n\n" + answer)
            )

            rows.Add(
                if state.connected then
                    button "Retry answer" (fun () -> dispatch (ClientAction.RetryPending id))
                    |> Ui.key ("answer.retry:" + id)
                else
                    button "Reconnect" actions.reconnect |> Ui.key ("answer.reconnect:" + id)
            )

        match panel.data, view.session with
        | Some(ClientPanelData.Question question), Some session ->
            let active =
                ClientState.selectedSession state
                |> Option.bind _.question
                |> Option.exists (fun current -> current.id = question.id)

            let choices =
                question.options
                |> List.mapi (fun index option -> sprintf "%d. %s" (index + 1) option)

            rows.Add(
                display ReaderSlot.Body ("Question " + question.id) (String.concat "\n\n" (question.text :: choices))
            )

            let submit answer =
                if (current ()).selected = panel.owner then
                    dispatch (ClientAction.AnswerQuestion(session, question.id, answer))

            if pending |> List.exists (fun (_, id, _) -> id = question.id) then
                ()
            elif not active then
                rows.Add(text "This question is no longer awaiting an answer. Your draft has been kept.")

                if ClientState.selectedSession state |> Option.bind _.question |> Option.isSome then
                    rows.Add(button "Next question" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Question)))
            else
                let keys action =
                    ClientKeys.keysFor action |> String.concat "/"

                rows.Add(
                    Ui.wrapped (
                        "Up/Down selects; "
                        + keys KeyActionId.PanelAccept
                        + " submits. "
                        + keys KeyActionId.PanelNextControl
                        + " moves between controls; PageUp/Down reads full text. "
                        + keys KeyActionId.PanelDismiss
                        + " returns without answering."
                    )
                )

                if not state.connected then
                    rows.Add(text "Disconnected. Reconnect before submitting; your answer stays here.")

                if not question.options.IsEmpty then
                    rows.Add(
                        listNamed
                            PanelListSlot.Main
                            (choices
                             |> List.mapi (fun index option ->
                                 question.id + ":" + string (index: int),
                                 option,
                                 (fun () -> submit question.options[index])))
                    )

                let field = PanelField.QuestionAnswer question.id
                frame.enterAction <- (fun () -> submit (fieldText field ""))
                rows.Add(entry "Your answer" field (draftFor field))
                rows.Add(button "Submit answer" frame.enterAction)
        | _ when pending.IsEmpty -> rows.Add(text "There is no unanswered question in this Session.")
        | _ -> ()

    let renderPreferencesPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let width = frame.width
        let capabilities = frame.capabilities
        let persistPreferences = frame.persistPreferences
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame

        let draft =
            state.interaction.preferencesDraft
            |> Option.defaultValue state.interaction.preferences

        let editPreferences change =
            let interaction = (current ()).interaction

            let latest =
                interaction.preferencesDraft |> Option.defaultValue interaction.preferences

            dispatch (ClientAction.EditPreferences(Some(change latest)))


        let capabilities = defaultArg capabilities TerminalCapabilities.Unknown

        let previewPalette =
            TerminalTheme.createForPreferences draft capabilities.Output.ColorDepth capabilities.Background

        let controls =
            [ button "Back" (fun () -> dispatch ClientAction.ClosePanel)
              text (state.interaction.preferencesNotice |> Option.defaultValue "")
              button ("Color: " + if draft.colorEnabled then "Auto" else "Off") (fun () ->
                  editPreferences (fun draft ->
                      { draft with
                          colorEnabled = not draft.colorEnabled }))
              button ("Symbols: " + if draft.simpleSymbols then "Simple" else "Unicode") (fun () ->
                  editPreferences (fun draft ->
                      { draft with
                          simpleSymbols = not draft.simpleSymbols }))
              for appearance, label in
                  [ ClientAppearance.Auto, "Auto"
                    ClientAppearance.HighContrastDark, "High contrast dark"
                    ClientAppearance.HighContrastLight, "High contrast light" ] do
                  button
                      ("Appearance: "
                       + label
                       + if draft.appearance = appearance then " · selected" else "")
                      (fun () -> editPreferences (fun draft -> { draft with appearance = appearance }))
              Ui.text "Preview — unapplied preferences"
              if not draft.colorEnabled then
                  Ui.text "Color Off: appearance colors are inactive; symbols and text remain visible."
              Ui.vertical
                  [ Ui.styled (TerminalTheme.foreground previewPalette.Foreground) "Reply text"
                    Ui.styled
                        (TerminalTheme.foreground previewPalette.Accent)
                        (if draft.simpleSymbols then "> Running" else "› Running")
                    Ui.styled (TerminalTheme.foreground previewPalette.Attention) "Waiting"
                    Ui.styled (TerminalTheme.foreground previewPalette.Error) "Failed"
                    Ui.styled
                        { Style.Default with
                            Foreground = previewPalette.SelectedText
                            Background = previewPalette.Selection
                            Attributes =
                                if draft.colorEnabled then
                                    TextAttributes.None
                                else
                                    TextAttributes.Reverse }
                        "Selected text"
                    Ui.spans
                        Clip
                        [ Ui.span "Status: " (TerminalTheme.foreground previewPalette.Muted)
                          :: ClientChrome.statusSpans
                              previewPalette
                              (max 1 (width - 12))
                              { state with
                                  interaction =
                                      { state.interaction with
                                          preferences = draft } } ] ]
              |> Ui.paint
                  { Style.Default with
                      Background = previewPalette.Background }
              button "Apply preferences" (fun () ->
                  let latest = current ()

                  let value =
                      latest.interaction.preferencesDraft
                      |> Option.defaultValue latest.interaction.preferences

                  dispatch (ClientAction.ChangePreferences(value, defaultArg persistPreferences false)))
              button "Discard changes" (fun () -> dispatch (ClientAction.EditPreferences None))
              button "Restore defaults" (fun () -> editPreferences (fun _ -> ClientPreferences.defaults)) ]

        rows.AddRange controls

    let renderToolDiagnostics (frame: PanelRenderFrame) (toolDetails: (ClientItem * ClientItem list * bool) option) =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame

        toolDetails
        |> Option.filter (fun _ -> diagnostics)
        |> Option.iter (fun (callItem, sourceRecords, recordsLoaded) ->
            let call = callItem.call |> Option.bind state.calls.TryFind

            let projection, formatted =
                readableToolDetails callItem call sourceRecords recordsLoaded

            let records =
                projection.records |> List.filter (fun record -> record.id <> callItem.id)

            rows.Add(display ReaderSlot.Diagnostics "Diagnostics" formatted)

            let argumentSource =
                callItem :: projection.records
                |> List.tryFind (fun item -> item.arguments.IsSome || item.fullText.ContainsKey RecordField.Arguments)

            argumentSource
            |> Option.iter (fun source ->
                rows.Add(
                    buttons
                        [ if source.fullText.TryFind RecordField.Arguments |> Option.isNone then
                              button "Load exact arguments" (fun () ->
                                  dispatch (ClientAction.LoadRecordText(source.id, RecordField.Arguments)))
                          button "Copy exact arguments" (fun () ->
                              dispatch (ClientAction.CopyItem(source.id, CopyContent.Record RecordField.Arguments))) ]
                ))

            for record in records do
                let outputField = RecordField.Text

                if
                    record.availability = Some ContentAvailability.Chunked
                    && record.fullText.TryFind outputField |> Option.isNone
                then
                    rows.Add(
                        button ("Load exact output · " + record.id) (fun () ->
                            dispatch (ClientAction.LoadRecordText(record.id, outputField)))
                    )

                if record.availability <> Some ContentAvailability.Unavailable then
                    rows.Add(
                        button ("Copy exact output · " + record.id) (fun () ->
                            dispatch (ClientAction.CopyItem(record.id, CopyContent.Record outputField)))
                    )

                for index, part in List.indexed record.parts do
                    let kind = part.kind

                    if kind = ContentPartKind.Text then
                        let field = RecordField.Part index

                        if record.availability <> Some ContentAvailability.Unavailable then
                            rows.Add(
                                buttons
                                    [ if record.fullText.TryFind field |> Option.isNone then
                                          button (sprintf "Load exact part %d · %s" (index + 1) record.id) (fun () ->
                                              dispatch (ClientAction.LoadRecordText(record.id, field)))
                                      button (sprintf "Copy exact part %d · %s" (index + 1) record.id) (fun () ->
                                          dispatch (ClientAction.CopyItem(record.id, CopyContent.Record field))) ]
                            )
                    elif (part.digest |> Option.defaultValue "") <> "" then
                        let complete = record.contentSlices.TryFind index |> Option.exists _.complete

                        if not complete then
                            rows.Add(
                                button (sprintf "Load content part %d · %s" (index + 1) record.id) (fun () ->
                                    dispatch (ClientAction.LoadContentPart(record.id, index)))
                            ))

    let renderRecordMetadata
        (frame: PanelRenderFrame)
        (retained: ClientItem option)
        (toolDetails: (ClientItem * ClientItem list * bool) option)
        =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let rows = frame.rows
        let display = renderDisplay frame

        if diagnostics && toolDetails.IsNone then
            retained
            |> Option.iter (fun item ->
                let diagnostic =
                    [ "Record: "
                      + (item.record |> Option.map _.value |> Option.defaultValue "unavailable")
                      "Kind: " + item.kind.key
                      "State: "
                      + (if item.state = ItemState.None then
                             "unknown"
                         else
                             item.state.key)
                      "Availability: "
                      + (item.availability |> Option.map _.key |> Option.defaultValue "unspecified")
                      match item.metadata with
                      | Some metadata ->
                          "Metadata:\n"
                          + JsonSerializer.Serialize(metadata, JsonSerializerOptions(WriteIndented = true))
                      | None -> ()
                      for index, part in List.indexed item.parts do
                          "Part "
                          + string (index + 1)
                          + ":\n"
                          + JsonSerializer.Serialize(part, JsonSerializerOptions(WriteIndented = true)) ]
                    |> String.concat "\n\n"

                rows.Add(display ReaderSlot.Diagnostics "Diagnostics" diagnostic))

    let renderRetainedSource
        (frame: PanelRenderFrame)
        (retained: ClientItem option)
        (sourceItem: ClientItem option)
        sourceText
        (toolDetails: (ClientItem * ClientItem list * bool) option)
        =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let display = renderDisplay frame

        if diagnostics && toolDetails.IsNone then
            let sourceTitle =
                match retained with
                | Some item when
                    item.kind = ItemKind.User
                    || item.kind = ItemKind.Assistant
                    || item.kind = ItemKind.Reply
                    ->
                    "Retained Markdown"
                | Some item when ClientItem.isShell item -> "Literal output"
                | Some item when item.kind = ItemKind.Tool -> "Tool output"
                | _ -> "Retained source"

            rows.Add(
                buttons
                    [ match sourceItem with
                      | Some item when ClientItem.isShell item ->
                          button "Copy output" (fun () ->
                              dispatch (ClientAction.CopyItem(item.id, CopyContent.ShellOutput)))
                      | Some item when
                          item.kind = ItemKind.User
                          || item.kind = ItemKind.Assistant
                          || item.kind = ItemKind.Reply
                          ->
                          button "Copy retained Markdown" (fun () ->
                              dispatch (ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Text)))
                      | Some item ->
                          button "Copy source" (fun () ->
                              dispatch (ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Text)))
                      | None -> () ]
            )

            let readable =
                match sourceItem with
                | Some item when not item.parts.IsEmpty -> ToolPresentation.readableParts (fun _ value -> value) item
                | _ -> sourceText

            if readable <> "" then
                rows.Add(display ReaderSlot.Body sourceTitle readable)
            elif
                (retained
                 |> Option.exists (fun item -> item.availability = Some ContentAvailability.Unavailable))
            then
                rows.Add(text "Retained content is unavailable.")

            sourceItem
            |> Option.iter (fun item ->
                for index, part in List.indexed item.parts do
                    let field = RecordField.Part index
                    let kind = part.kind

                    let name =
                        if kind = ContentPartKind.Text then
                            "Text attachment"
                        else
                            "Attachment"

                    if kind = ContentPartKind.Text && (part.digest |> Option.defaultValue "") <> "" then
                        rows.Add(
                            button ("View full content · " + name) (fun () ->
                                dispatch (ClientAction.LoadRecordText(item.id, field)))
                        )
                    elif kind <> ContentPartKind.Text && (part.digest |> Option.defaultValue "") <> "" then
                        let slice = item.contentSlices.TryFind index

                        if not (slice |> Option.exists _.complete) then
                            rows.Add(
                                button
                                    ((if slice.IsSome then
                                          "More content · "
                                      else
                                          "View attachment · ")
                                     + name)
                                    (fun () -> dispatch (ClientAction.LoadContentPart(item.id, index)))
                            ))

    let renderItemActions
        (frame: PanelRenderFrame)
        (retained: ClientItem option)
        (sourceItem: ClientItem option)
        selectedText
        chunked
        wholeItem
        toolItem
        =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatchMany = renderDispatchMany frame
        let dispatch = renderDispatch frame
        let panelState = ClientState.panelModel state

        let contextText = panelState.contextText
        let contextId = panelState.contextId
        let contextSelected = panelState.contextSelected
        let previewSource = ItemCaptureSource.contextWorkspace state

        let contextCode = panelState.contextCode

        let list = renderList frame
        let workspace = renderWorkspace frame
        let control = renderControl frame
        let reading = panel.name = PanelKind.Reader

        let closeAction =
            if reading then
                ClientAction.CloseReader
            elif panel.name = PanelKind.Settings then
                ClientAction.CloseSettings
            else
                ClientAction.ClosePanel


        let openDiagnostics () =
            let latest = current ()

            dispatchMany
                [ ClientAction.OpenPanel PanelKind.Diagnostics
                  match retained |> Option.bind _.call with
                  | Some callId when not ((ClientState.conversation latest).toolDetails.ContainsKey callId) ->
                      ClientState.queryHistory
                          { ConversationQuery.empty with
                              record = Some(RecordId.create callId) }
                          latest
                  | _ -> () ]

        let source =
            ItemCaptureSource.fromContext contextId previewSource contextSelected retained

        if panel.name = PanelKind.Item then
            let copy action () = dispatchMany [ closeAction; action ]

            let copyAction =
                if contextSelected then
                    ClientAction.Copy contextText
                else
                    match sourceItem with
                    | Some item when ClientItem.isShell item -> ClientAction.CopyItem(item.id, CopyContent.ShellOutput)
                    | Some item when not toolItem -> ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Text)
                    | _ -> ClientAction.Copy contextText

            let actionsList =
                [ "copy",
                  (if contextSelected then "Copy selection"
                   elif toolItem then "Copy displayed output"
                   else "Copy message"),
                  copy copyAction
                  match retained with
                  | Some item when
                      item.kind = ItemKind.User
                      && item.state = ItemState.Pending
                      && item.record.IsSome
                      ->
                      "withdraw",
                      "Withdraw pending message",
                      (fun () ->
                          let identity = item.record.Value
                          control (fun session -> ControlRequest.WithdrawInput(session, identity.value)))
                  | _ -> ()
                  match retained with
                  | Some item when
                      item.kind = ItemKind.User
                      && item.record.IsSome
                      && (ClientState.rewindCandidates state
                          |> List.exists (fun candidate -> candidate.id = item.id))
                      ->
                      "rewind",
                      "Rewind before this turn",
                      (fun () -> dispatch (ClientAction.RewindPrompt item.record.Value.value))

                      "fork",
                      "Fork before this turn",
                      (fun () ->
                          let selector = "fork-" + Guid.NewGuid().ToString("N")

                          control (fun session -> ControlRequest.Fork(session, selector, Some item.record.Value.value)))
                  | _ -> ()
                  if not contextSelected then
                      match contextCode with
                      | Some code -> "copy-code", "Copy code", copy (ClientAction.Copy code)
                      | None -> ()
                  "add-selection",
                  "Add to message",
                  (fun () ->
                      if chunked && wholeItem then
                          dispatch (
                              ClientAction.ValidationFailed(
                                  (ClientOperation.Workspace WorkspaceOperation.Capture),
                                  "Open Details to load the full text before attaching it."
                              )
                          )
                      elif selectedText <> "" then
                          workspace (WorkspaceAction.CaptureText(selectedText, source))
                      else
                          dispatch (
                              ClientAction.ValidationFailed(
                                  (ClientOperation.Workspace WorkspaceOperation.Capture),
                                  "Select text before adding a reference."
                              )
                          ))
                  if not contextSelected then
                      if
                          retained
                          |> Option.exists (fun item ->
                              List.contains item.kind [ ItemKind.Tool; ItemKind.Reasoning; ItemKind.Shell ])
                      then
                          "toggle-details",
                          "Expand or collapse",
                          (fun () -> dispatchMany [ closeAction; ClientAction.ToggleDetails contextId ])

                      "details", "Details", openDiagnostics ]

            rows.Add((list actionsList).FixedHeight(actionsList.Length))

    let renderItemParts (frame: PanelRenderFrame) (retained: ClientItem option) toolItem =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let panelState = ClientState.panelModel state

        let contextId = panelState.contextId
        let selectedPartIndex = panelState.selectedPartIndex
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        retained
        |> Option.filter (fun _ -> diagnostics)
        |> Option.iter (fun item ->
            if not toolItem then
                item.arguments
                |> Option.iter (fun value ->
                    rows.Add(text (sprintf "Arguments · %d characters" value.Length))

                    rows.Add(
                        buttons
                            [ button "Load exact arguments" (fun () ->
                                  dispatch (ClientAction.LoadRecordText(contextId, RecordField.Arguments)))
                              button "Copy exact arguments" (fun () ->
                                  dispatch (
                                      ClientAction.CopyItem(contextId, CopyContent.Record RecordField.Arguments)
                                  )) ]
                    ))

            if not item.parts.IsEmpty then
                rows.Add(
                    text (
                        sprintf
                            "Content parts · %d shown / %d total"
                            item.parts.Length
                            (item.partCount |> Option.defaultValue (int64 item.parts.Length))
                    )
                )

                rows.Add(
                    (listNamed
                        PanelListSlot.Parts
                        (item.parts
                         |> List.mapi (fun index part ->
                             let kind = part.kind
                             let media = part.media_type |> Option.defaultValue ""
                             let size = part.byte_length |> Option.defaultValue 0L

                             let label =
                                 if kind = ContentPartKind.Text then
                                     sprintf "%d · text" (index + 1)
                                 else
                                     sprintf "%d · %s · %s · %d bytes" (index + 1) kind.key media size

                             string index, label, fun () -> change (PanelAction.SetPart(Some index)))))
                        .FixedHeight(min 6 (max 2 item.parts.Length))
                )

            match selectedPartIndex with
            | Some index when index >= 0 && index < item.parts.Length ->
                let part = item.parts[index]
                let kind = part.kind
                let digest = part.digest |> Option.defaultValue ""

                if kind = ContentPartKind.Text then
                    let field = RecordField.Part index

                    rows.Add(
                        buttons
                            [ button "Load exact part text" (fun () ->
                                  dispatch (ClientAction.LoadRecordText(contextId, field)))
                              button "Copy exact part text" (fun () ->
                                  dispatch (ClientAction.CopyItem(contextId, CopyContent.Record field))) ]
                    )

                    let content =
                        item.fullText.TryFind field
                        |> Option.defaultValue ((part.text |> Option.defaultValue ""))

                    rows.Add(display (ReaderSlot.Part index) (sprintf "Part %d" (index + 1)) content)
                elif digest <> "" then
                    rows.Add(text ("Retained digest · " + digest))
                    let slice = item.contentSlices.TryFind index

                    if slice |> Option.exists _.complete |> not then
                        rows.Add(
                            button (if slice.IsSome then "More content" else "Load content") (fun () ->
                                dispatch (ClientAction.LoadContentPart(contextId, index)))
                        )

                    match slice with
                    | Some value ->
                        let start = value.range_start
                        let finish = value.range_end
                        let total = value.byte_length

                        rows.Add(
                            text (
                                sprintf
                                    "Exact retained bytes %d–%d / %d%s"
                                    start
                                    finish
                                    total
                                    (if value.complete then
                                         " · complete"
                                     else
                                         " · more available")
                            )
                        )

                        let chunk = value.text

                        if chunk.IsSome then
                            rows.Add(
                                display
                                    (ReaderSlot.Part index)
                                    (sprintf "Retained bytes %d–%d" start finish)
                                    chunk.Value
                            )
                        else
                            rows.Add(
                                display
                                    (ReaderSlot.Part index)
                                    (sprintf "Base64 bytes %d–%d" start finish)
                                    value.base64
                            )
                    | None ->
                        let preview = part.preview |> Option.defaultValue ""

                        if preview <> "" then
                            rows.Add(display (ReaderSlot.Part index) "Reference preview" preview)
                else
                    rows.Add(text "This part has no retained content digest.")
            | _ -> ())

    let itemLinks (selectedText: string) =
        Regex.Matches(selectedText, @"https?://[^\s<>()]+", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds 50.)
        |> Seq.cast<Match>
        |> Seq.map (fun matched -> matched.Value.TrimEnd('.', ',', ';', ':', '!', '?', '"', '\''))
        |> Seq.filter (fun value ->
            match Uri.TryCreate(value, UriKind.Absolute) with
            | true, uri ->
                uri
                |> Option.ofObj
                |> Option.exists (fun found -> found.Scheme = Uri.UriSchemeHttp || found.Scheme = Uri.UriSchemeHttps)
            | _ -> false)
        |> Seq.distinct
        |> Seq.truncate 16
        |> Seq.toList

    let renderItemLinks (frame: PanelRenderFrame) (links: string list) (selectedText: string) =
        let diagnostics = frame.panel.name <> PanelKind.Item
        let rows = frame.rows
        let actions = renderActions frame
        let listNamed = renderListNamed frame

        if diagnostics && not links.IsEmpty then
            rows.Add(
                (listNamed
                    PanelListSlot.Links
                    (links
                     |> List.map (fun url -> url, "Open " + url, fun () -> actions.openLink url)))
                    .FixedHeight(min 3 links.Length)
            )

        let fileLinks =
            Regex.Matches(selectedText, @"\[[^\]]+\]\(([^)]+)\)", RegexOptions.None, TimeSpan.FromMilliseconds 50.)
            |> Seq.cast<Match>
            |> Seq.map (fun matched -> matched.Groups[1].Value.Trim('<', '>'))
            |> Seq.filter (fun target ->
                not (target.Contains("://", StringComparison.Ordinal))
                && not (target.StartsWith('#'))
                && not (target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
            |> Seq.distinct
            |> Seq.truncate 16
            |> Seq.toList

        if diagnostics && not fileLinks.IsEmpty then
            rows.Add(
                listNamed
                    PanelListSlot.Files
                    (fileLinks
                     |> List.map (fun target ->
                         target, "View current file · " + target, fun () -> actions.openLink target))
            )

    let renderItemPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let view = ClientState.conversation state
        let panelState = ClientState.panelModel state

        let contextText = panelState.contextText
        let contextId = panelState.contextId
        let contextSelected = panelState.contextSelected


        let button = renderButton frame


        let diagnostics = panel.name <> PanelKind.Item

        if diagnostics then
            rows.Add(text contextId)

        let retained = ClientConversations.tryItem contextId view
        let wholeItem = retained.IsSome && not contextSelected
        let toolItem = retained |> Option.exists (fun item -> item.kind = ItemKind.Tool)

        retained
        |> Option.filter (fun _ -> diagnostics)
        |> Option.bind _.call
        |> Option.iter (fun callId ->
            rows.Add(button "Inspect Call" (fun () -> dispatch (ClientAction.OpenCall callId))))

        let sourceItem =
            retained
            |> Option.map (fun item ->
                if item.kind = ItemKind.Tool then
                    item.call
                    |> Option.bind view.toolDetails.TryFind
                    |> Option.defaultValue []
                    |> List.filter (fun record -> record.kind = ItemKind.Observation)
                    |> List.sortByDescending (fun record -> record.recordPosition |> Option.defaultValue 0L)
                    |> List.tryHead
                    |> Option.defaultValue item
                else
                    item)

        let sourceText =
            sourceItem
            |> Option.map (ClientItem.displayText "Output preview unavailable. Load the retained text to inspect it.")
            |> Option.defaultValue contextText

        let toolDetails =
            retained
            |> Option.filter (fun item -> item.kind = ItemKind.Tool)
            |> Option.map (fun item ->
                let records =
                    item.call |> Option.bind view.toolDetails.TryFind |> Option.defaultValue []

                let recordsLoaded = item.call |> Option.exists view.toolDetails.ContainsKey

                item, records, recordsLoaded)

        if diagnostics && toolDetails.IsNone then
            toolDetailsCache <- None

        renderToolDiagnostics frame toolDetails

        renderRecordMetadata frame retained toolDetails

        let selectedText =
            if wholeItem && not toolItem then
                sourceText
            else
                contextText

        let chunked =
            sourceItem
            |> Option.exists (fun item ->
                (item.availability = Some ContentAvailability.Chunked
                 || item.availability = Some ContentAvailability.Provisional)
                && not (item.fullText.ContainsKey RecordField.Text))

        if diagnostics && chunked then
            rows.Add(text "Preview shown. Copy loads the complete retained text.")

            sourceItem
            |> Option.iter (fun item ->
                rows.Add(
                    button "View full content" (fun () ->
                        dispatch (ClientAction.LoadRecordText(item.id, RecordField.Text)))
                ))

        renderRetainedSource
            frame
            retained
            sourceItem
            sourceText
            (toolDetails: (ClientItem * ClientItem list * bool) option)

        let links = itemLinks selectedText

        renderItemActions frame retained sourceItem selectedText chunked wholeItem toolItem

        renderItemParts frame retained toolItem

        renderItemLinks frame links selectedText

    let renderNoticePanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let button = renderButton frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        let content =
            if panel.name = PanelKind.Status then
                ClientChrome.details state
            else
                ClientState.noticeDetails state

        rows.Add(
            buttons
                [ button
                      (if panel.name = PanelKind.Status then
                           "Copy full status"
                       else
                           "Copy full notice")
                      (fun () -> dispatch (ClientAction.Copy content))
                  if panel.name = PanelKind.Notice then
                      button "Hide notice" (fun () -> dispatch ClientAction.DismissNotice) ]
        )

        rows.Add(display ReaderSlot.Summary (if panel.name = PanelKind.Status then "Status" else "Notice") content)

        if panel.name = PanelKind.Notice then
            for KeyValue(id, recovered) in state.recoveredDrafts do
                if recovered.target = state.selected then
                    rows.Add(display (ReaderSlot.Recovered id) "Recovered message" recovered.text)

                    rows.Add(
                        text (
                            sprintf
                                "Delivery: %s · References: %d"
                                recovered.admission.label
                                recovered.references.Length
                        )
                    )

                    for reference in recovered.references do
                        rows.Add(text ("Attached: " + reference.label))

                    rows.Add(
                        buttons
                            [ if recovered.admission <> AdmissionState.Accepted then
                                  button "Restore recovered message" (fun () ->
                                      dispatch (ClientAction.RestoreRecovered id))
                                  |> Ui.key ("recovered.restore:" + id)
                              button "Copy recovered message" (fun () -> dispatch (ClientAction.CopyRecovered id))
                              |> Ui.key ("recovered.copy:" + id) ]
                    )

            for KeyValue(id, retained) in state.retainedNewerDrafts do
                if retained.recovered.target = state.selected then
                    rows.Add(
                        button "Return to newer draft" (fun () -> dispatch (ClientAction.ReturnNewerDraft id))
                        |> Ui.key ("recovered.return:" + id)
                    )

            for KeyValue(id, pending) in state.pending do
                if pending.target = state.selected && ClientState.isRestored id state then
                    match pending.request with
                    | Request.Message _ ->
                        if state.connected then
                            rows.Add(
                                button "Retry admission" (fun () -> dispatch (ClientAction.RetryPending id))
                                |> Ui.key ("admission.retry:" + id)
                            )
                        else
                            rows.Add(text "Reconnect before sending this message again.")
                            rows.Add(button "Reconnect" actions.reconnect)
                    | _ -> ()

        if panel.name = PanelKind.Status then
            rows.Add(
                buttons
                    [ button "Goal" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Goal))
                      button "Budget" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Budget))
                      button "Tools and access" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Tools))
                      button "Model" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Model))
                      button "Compact context" (fun () -> dispatch (ClientAction.CompactContext))
                      button "Sessions needing attention" (fun () -> dispatch ClientAction.OpenAttention) ]
            )

            let blocked =
                ClientState.selectedSession state
                |> Option.map _.blocked_calls
                |> Option.defaultValue []

            if not blocked.IsEmpty then
                rows.Add(text "Blocked Calls")

                rows.Add(
                    listNamed
                        PanelListSlot.BlockedCalls
                        (blocked
                         |> List.map (fun callId ->
                             let target =
                                 state.calls.TryFind callId
                                 |> Option.map _.target.name
                                 |> Option.defaultValue "Call"

                             callId, target + " · " + callId, fun () -> dispatch (ClientAction.OpenCall callId)))
                )

            ClientState.selectedSession state
            |> Option.bind _.parent
            |> Option.iter (fun parent ->
                rows.Add(
                    button "Open parent" (fun () ->
                        dispatch (ClientAction.VisitSession(parent, ClientAction.OpenPanel PanelKind.Status)))
                ))

            if not state.connected then
                rows.Add(button "Reconnect" actions.reconnect)

    let renderHelpPanel (frame: PanelRenderFrame) =
        let rows = frame.rows
        let display = renderDisplay frame

        rows.Add(display ReaderSlot.Help "Keyboard and commands" TerminalHelp.content)

    let renderRenamePanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let panelState = ClientState.panelModel state

        let defaultsDraft = panelState.defaultsDraft

        let selectedField =
            if panelState.settingsScope = SettingsScope.Defaults then
                defaultsDraft |> Option.bind _.selectedField
            else
                panelState.selectedSessionField

        let settingsScope = panelState.settingsScope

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

        let liveDraft = renderLiveDraft frame
        let button = renderButton frame
        let entry = renderEntry frame

        rows.Add(
            text (
                "Current Session: "
                + (ClientState.selectedSession state
                   |> Option.map SessionDisplay.snapshot
                   |> Option.defaultValue "New session")
            )
        )

        rows.Add(entry "Title" fieldKey.Value (liveDraft ()))
        frame.enterAction <- (fun () -> dispatch (ClientAction.RenameSession(liveDraft ())))
        rows.Add(button "Rename" frame.enterAction)

    let renderSessionDetails (frame: PanelRenderFrame) (focusedSessionId: string option) (valueIds: Set<string>) =
        let state = frame.state
        let panel = frame.panel
        let width = frame.width

        let sessionRows =
            panel.sessionPage |> Option.map _.entries |> Option.defaultValue []


        focusedSessionId
        |> Option.filter valueIds.Contains
        |> Option.bind (fun id ->
            sessionRows
            |> List.tryFind (fun entry -> entry.snapshot.session = id)
            |> Option.map (fun row ->
                let snapshot = state.sessions.TryFind id

                let binding = row.snapshot.binding

                let title =
                    snapshot
                    |> Option.bind _.title
                    |> Option.defaultValue (SessionDisplay.listed row)

                let directory =
                    snapshot
                    |> Option.map (fun session -> session.binding.workdir)
                    |> Option.defaultValue (binding.workdir)

                let activity =
                    row.activity
                    |> fun value ->
                        if value <> "" then
                            value
                        else
                            snapshot
                            |> Option.map (fun session -> session.state.key)
                            |> Option.defaultValue "Activity unavailable"

                let parent =
                    snapshot
                    |> Option.bind _.parent
                    |> Option.defaultValue ((row.snapshot.parent |> Option.defaultValue ""))

                let parent = if parent = "" then "None (top-level Session)" else parent

                let preview =
                    snapshot
                    |> Option.map _.preview
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    |> Option.defaultValue (row.snapshot.preview)
                    |> fun value -> Regex.Replace(value, @"\s+", " ").Trim()

                let details =
                    [ "Selected Session · " + title
                      "ID: " + id
                      "Directory: " + directory
                      "Activity: " + activity
                      "Parent: " + parent ]
                    @ (if preview = "" then
                           []
                       else
                           let columns = if width >= 100 then 120 else max 12 (width - 12)

                           let excerpt =
                               ClientChrome.abbreviateWithSymbols (preferences ()).simpleSymbols columns preview

                           [ "Excerpt: " + excerpt ])

                text (String.concat "\n" details), details.Length))

    let renderSessionList
        (frame: PanelRenderFrame)
        (displayedValues: SessionListRow list)
        focusedIndex
        sessionListHeight
        focusedSessionId
        =
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let pageModel = renderPageModel frame
        let changePage = renderChangePage frame

        let rowsArray = List.toArray displayedValues

        let openSession id =
            let latest = current ()
            let model = pageModel ()
            let currentFocus = model.focusedSessionId |> Option.orElse focusedSessionId

            if
                id <> ""
                && (latest.panel
                    |> Option.bind _.sessionPage
                    |> Option.exists (fun page ->
                        page.entries |> List.exists (fun entry -> entry.snapshot.session = id)))
                && currentFocus = Some id
            then
                dispatch (ClientAction.SelectSession id)

        let sessionList =
            if displayedValues.IsEmpty then
                let emptyMessage =
                    if panel.request.IsSome then
                        "Loading Sessions…"
                    elif panel.notice.IsSome then
                        "Session search failed. Check the error above and search again."
                    else
                        "No matching Sessions."

                (text emptyMessage).FixedHeight(sessionListHeight)
            else
                Ui.listBox
                    { Items = displayedValues |> List.map _.label
                      ViewKey = Some(panel.listViewKey PanelListSlot.Main)
                      Selected = focusedIndex
                      OnFocus =
                        fun index ->
                            if index >= 0 && index < rowsArray.Length && rowsArray[index].id <> "" then
                                changePage (PanelAction.SetFocusedSession(Some rowsArray[index].id))
                      OnActivate =
                        fun index ->
                            if index >= 0 && index < rowsArray.Length then
                                let choice = rowsArray[index]
                                openSession choice.id }
                |> Ui.key
                    { panel = panel.name
                      slot = PanelListSlot.Main }
                        .terminalKey
                |> Ui.fixedHeight sessionListHeight
                |> Ui.bind (TerminalKeys.configureControl)
                |> Ui.bind (fun bindings ->
                    bindings.Bind(
                        KeyPress.Of Key.Right,
                        (fun () ->
                            let focused = (pageModel ()).focusedSessionId |> Option.orElse focusedSessionId

                            focused |> Option.iter openSession),
                        "open-session"
                    ))

        sessionList

    let renderSessionFooter
        (frame: PanelRenderFrame)
        (values: SessionListRow list)
        focusedSessionId
        (followUpParent: SessionSnapshot option)
        cursor
        fetch
        =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        let sessionRows =
            panel.sessionPage |> Option.map _.entries |> Option.defaultValue []

        let expandedSessions = panel.view.expandedSessions
        let button = renderButton frame

        match
            focusedSessionId
            |> Option.bind (fun id -> values |> List.tryFind (fun row -> row.id = id))
        with
        | Some selected when selected.hasChildren ->
            rows.Add(
                button
                    (if expandedSessions.Contains selected.id then
                         "Hide children"
                     else
                         "Show children")
                    (fun () -> changePage (PanelAction.ToggleExpandedSession selected.id))
            )
        | _ -> ()

        focusedSessionId
        |> Option.iter (fun id ->
            let snapshot = state.sessions.TryFind id
            let listed = sessionRows |> List.tryFind (fun entry -> entry.snapshot.session = id)

            let blocked =
                snapshot
                |> Option.bind (fun selected -> selected.blocked_calls |> List.tryHead)
                |> Option.orElseWith (fun () ->
                    state.calls
                    |> Map.toSeq
                    |> Seq.map snd
                    |> Seq.tryFind (fun call -> call.session = id && call.state = CallRunState.Blocked)
                    |> Option.map _.call)

            let waiting =
                snapshot
                |> Option.bind _.goal
                |> Option.exists (fun goal -> goal.state = GoalRunState.Waiting)

            let needsAttention =
                blocked.IsSome
                || waiting
                || (snapshot
                    |> Option.exists (fun selected ->
                        selected.state = SessionRunState.Paused
                        || selected.state = SessionRunState.Stopped))
                || (listed |> Option.exists (fun row -> row.priority = 0L))

            if needsAttention then
                rows.Add(
                    button "Open attention reason" (fun () ->
                        let destination =
                            match blocked with
                            | Some call -> ClientAction.OpenCall call
                            | None when waiting -> ClientAction.OpenPanel PanelKind.Goal
                            | None -> ClientAction.OpenPanel PanelKind.Status

                        if
                            id
                            <> (ClientState.selectedSession (current ())
                                |> Option.map _.session
                                |> Option.defaultValue "")
                        then
                            dispatch (ClientAction.VisitSession(id, destination))
                        else
                            dispatch destination)
                ))

        followUpParent
        |> Option.iter (fun selected ->
            let parent = selected.parent.Value

            rows.Add(
                button "Follow up in parent" (fun () ->
                    dispatch (ClientAction.SelectSession parent)
                    append parent ("Regarding child Session " + selected.session + ": "))
            ))

        if cursor <> "" then
            rows.Add(button "More sessions" (fun () -> fetch (Some cursor)))

    let renderSessionsPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let width = frame.width
        let height = frame.height
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let pageModel = renderPageModel frame
        let changePage = renderChangePage frame

        let sessionRows =
            panel.sessionPage |> Option.map _.entries |> Option.defaultValue []

        let expandedSessions = panel.view.expandedSessions
        let sessionQuery = ClientEditors.pageText panel PanelField.SessionQuery "" state

        let directoryFilter =
            ClientEditors.pageText panel PanelField.DirectoryFilter "" state

        let stateFilter = panel.view.stateFilter
        let metricName = renderMetricName frame
        let button = renderButton frame
        let pageEntry = renderPageEntry frame
        let sessionPage = panel.sessionPage



        rows.Add(pageEntry "Search" PanelField.SessionQuery sessionQuery)

        rows.Add(
            button
                (if panel.view.attentionOnly then
                     "Attention only: on"
                 else
                     "Attention only: off")
                (fun () ->
                    changePage (PanelAction.SetAttentionOnly(not (pageModel ()).attentionOnly))
                    dispatch (ClientAction.QuerySessions(renderSessionQuery frame ())))
        )

        rows.Add(pageEntry "Directory (exact)" PanelField.DirectoryFilter directoryFilter)

        rows.Add(
            button ("State: " + (stateFilter |> Option.map _.key |> Option.defaultValue "all")) (fun () ->
                let choices =
                    [ None
                      Some SessionRunState.Blocked
                      Some SessionRunState.Running
                      Some SessionRunState.Runnable
                      Some SessionRunState.Paused
                      Some SessionRunState.Stopped
                      Some SessionRunState.Waiting
                      Some SessionRunState.Idle
                      Some SessionRunState.Ended ]

                let index = choices |> List.findIndex ((=) (pageModel ()).stateFilter)
                changePage (PanelAction.SetStateFilter choices[(index + 1) % choices.Length]))
        )

        let fetch (cursor: string option) =

            dispatch (
                ClientAction.QuerySessions
                    { renderSessionQuery frame () with
                        cursor = cursor }
            )

        frame.enterAction <- (fun () -> fetch None)

        rows.Add(
            buttons
                [ button "Search" (fun () -> fetch None)
                  button "New session" (fun () -> dispatch (ClientAction.NewSession(Guid.NewGuid().ToString("N")))) ]
        )

        // The retained set records disclosures the user has opened.
        let values =
            SessionListPresentation.rowsWithSymbols (preferences ()).simpleSymbols state sessionRows expandedSessions
            |> List.map (fun row ->
                { row with
                    label = safeDisplay row.label })

        let valueIds = values |> List.map _.id |> Set.ofList

        let focusedSessionId =
            panel.view.focusedSessionId
            |> Option.orElseWith (fun () ->
                ClientState.selectedSession state
                |> Option.map _.session
                |> Option.filter valueIds.Contains
                |> Option.orElseWith (fun () -> values |> List.tryHead |> Option.map _.id))

        let selectedRow =
            focusedSessionId
            |> Option.bind (fun id -> values |> List.tryFind (fun row -> row.id = id))

        let showChildren = selectedRow |> Option.exists _.hasChildren

        let followUpParent =
            ClientState.selectedSession state
            |> Option.filter (fun selected -> selected.parent.IsSome && selected.state = SessionRunState.Ended)

        let cursor = sessionPage |> Option.bind _.cursor |> Option.defaultValue ""

        let selectedDetails = renderSessionDetails frame focusedSessionId valueIds

        let footerRows =
            (if showChildren then 1 else 0)
            + (if followUpParent.IsSome then 1 else 0)
            + (if cursor <> "" then 1 else 0)

        let noticeRows = if panel.notice.IsSome || panel.request.IsSome then 1 else 0

        let availableRows = defaultArg height 18 - 7 - footerRows - noticeRows

        let detailRows =
            match selectedDetails with
            | Some(_, count) when width < 100 && availableRows - count >= 4 -> count
            | _ -> 0

        let sessionListHeight = max 1 (availableRows - detailRows)

        let unavailable =
            match focusedSessionId with
            | Some id when not (Set.contains id valueIds) ->
                [ { id = ""
                    label = "Selected Session is unavailable. Move to a Session to continue."
                    hasChildren = false } ]
            | _ -> []

        let displayedValues = unavailable @ values

        let focusedIndex =
            match focusedSessionId with
            | Some id when not (Set.contains id valueIds) -> 0
            | Some id ->
                values
                |> List.tryFindIndex (fun row -> row.id = id)
                |> Option.map (fun index -> index + unavailable.Length)
                |> Option.defaultValue 0
            | None -> 0


        let sessionList =
            renderSessionList frame displayedValues focusedIndex sessionListHeight focusedSessionId

        match selectedDetails with
        | Some(details, _) when width >= 100 ->
            let listWidth = max 44 (width / 2)

            rows.Add(
                Ui.horizontal
                    [ sessionList |> Ui.fixedWidth listWidth
                      details
                      |> Ui.scroll
                      |> Ui.key (metricName "scroll" "session-details")
                      |> Ui.fillWidth ]
                |> Ui.fixedHeight sessionListHeight
            )
        | Some(details, _) when detailRows > 0 ->
            rows.Add(sessionList)
            rows.Add(details.FixedHeight detailRows)
        | _ -> rows.Add sessionList

        renderSessionFooter frame values focusedSessionId followUpParent cursor fetch

    let renderSearchPanel (frame: PanelRenderFrame) =
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let queryText = ClientEditors.pageText panel PanelField.Query "" frame.state
        let button = renderButton frame
        let pageEntry = renderPageEntry frame
        let list = renderList frame
        let query = renderQuery frame

        let search cursor =
            query (
                ClientState.queryHistory
                    { ConversationQuery.empty with
                        query = Some(ClientEditors.pageText (renderLivePage frame ()) PanelField.Query "" (current ()))
                        cursor = cursor }
            )

        frame.enterAction <- (fun () -> search None)
        rows.Add(pageEntry "Find in conversation" PanelField.Query queryText)
        rows.Add(button "Search" (fun () -> search None))

        let page =
            panel.data
            |> Option.bind (function
                | ClientPanelData.History page -> Some page
                | _ -> None)

        if page |> Option.exists (fun page -> page.entries.IsEmpty && page.cursor.IsSome) then
            rows.Add(text "Search incomplete. Continue to search older history.")

        rows.Add(
            list (
                page
                |> Option.map _.entries
                |> Option.defaultValue []
                |> List.map (fun result ->
                    result.id,
                    result.label + " · " + defaultArg result.text "",
                    fun () ->
                        match result.record with
                        | Some record -> actions.revealResult (HistoryTarget.displayed record result.id)
                        | None ->
                            dispatch (
                                ClientAction.ValidationFailed(
                                    ClientOperation.History,
                                    "This search result has no retained record identity."
                                )
                            ))
            )
        )

        page
        |> Option.bind _.cursor
        |> Option.iter (fun cursor -> rows.Add(button "More results" (fun () -> search (Some cursor))))

    let renderReferencesPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let list = renderList frame

        let references = (ClientState.conversation state).references
        rows.Add(text (sprintf "%d retained reference(s)" references.Length))

        rows.Add(
            (list (
                references
                |> List.map (fun reference ->
                    let media = reference.media_type
                    let size = reference.byte_length

                    reference.token,
                    sprintf "%s · %s · %d bytes" reference.label media size,
                    fun () -> dispatch (ClientAction.InspectReference reference.token))
            ))
                .FixedHeight(min 8 (max 2 references.Length))
        )

    let renderReaderPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatchMany = renderDispatchMany frame
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let readerActions = panel.name = PanelKind.ReaderActions
        let inspected = (ClientState.conversation state).reader

        let payload =
            if readerActions then
                ClientState.readerPanel state |> Option.bind _.data
            else
                panel.data

        let workspaceReply = payload |> Option.bind ClientPanelData.workspace

        let capturedContent =
            workspaceReply
            |> Option.bind (function
                | WorkspaceReply.Capture capture -> Some capture
                | _ -> None)

        let display = renderDisplay frame

        match capturedContent with
        | None -> rows.Add(text "Retained reference is unavailable.")
        | Some capture ->
            let preview = defaultArg capture.preview ""

            if readerActions then
                rows.Add(text (sprintf "%s · %d bytes" (capture.media_type) (capture.byte_length)))

                if preview <> "" then
                    rows.Add(
                        button "Copy" (fun () ->
                            let selected =
                                match savedReader (ReaderKey.Panel(state.selected, PanelKind.Reader, None)) with
                                | Some reader when reader.SelectedText <> "" -> reader.SelectedText
                                | _ -> preview

                            dispatch (ClientAction.Copy selected))
                    )

                let token = capture.token

                if
                    (ClientState.conversation state).references
                    |> List.exists (fun reference -> reference.token = token)
                then
                    rows.Add(
                        button "Remove reference" (fun () ->
                            dispatchMany
                                [ ClientAction.RemoveReference token
                                  ClientAction.ClosePanel
                                  ClientAction.CloseReader ])
                    )
            elif preview <> "" then
                if capture.preview_truncated then
                    rows.Add(text "Preview truncated; the retained reference is unchanged.")

                rows.Add(
                    display
                        ReaderSlot.Reference
                        (inspected |> Option.map _.path |> Option.defaultValue "Reference")
                        preview
                )
            else
                rows.Add(text "This retained reference has no text preview.")

    let renderDirectoryChange (frame: PanelRenderFrame) action =
        let state = frame.state
        let dispatch = renderDispatch frame

        state.activePanel
        |> Option.iter (fun id -> dispatch (ClientAction.UpdateDirectory(id, action)))

    let renderDirectory (frame: PanelRenderFrame) name cursor =
        let panel = frame.panel
        let showIgnored = panel.view.showIgnored
        let workspace = renderWorkspace frame

        workspace (WorkspaceAction.List(name, cursor, 128, showIgnored))

    let renderOpenDirectory (frame: PanelRenderFrame) name =
        let changeDirectory = renderDirectoryChange frame
        let directory = renderDirectory frame

        changeDirectory (DirectoryAction.Expand name)
        directory name None

    let renderWorkspaceToolbar (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let ellipsis = frame.ellipsis
        let dispatch = renderDispatch frame
        let actions = renderActions frame
        let pageModel = renderPageModel frame
        let changePage = renderChangePage frame
        let directoryRoot = panel.tree.root

        let path = ClientEditors.pageText panel PanelField.Path "." frame.state
        let fileSearch = panel.view.fileSearch
        let fileSearchDirectory = panel.view.fileSearchDirectory
        let fileSearchResult = panel.searchSource
        let showIgnored = panel.view.showIgnored
        let workspaceOptions = panel.view.workspaceOptions
        let button = renderButton frame
        let pageEntry = renderPageEntry frame
        let workspace = renderWorkspace frame
        let reading = panel.name = PanelKind.Reader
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

        let refresh = renderRefresh frame

        let changeDirectory = renderDirectoryChange frame
        let openDirectory = renderOpenDirectory frame

        if panel.name = PanelKind.Files then
            rows.Add(pageEntry "Path or name" PanelField.Path path)

        if not reading && not readerActions then
            frame.enterAction <- (fun () -> dispatch (ClientAction.SearchReferences actions.target))

            if panel.name = PanelKind.Files && (searchPage.IsSome) then
                let source =
                    fileSearchResult
                    |> Option.map (fun (query, directory) -> "“" + query + "” in " + directory)
                    |> Option.defaultValue "an earlier search"

                let stale =
                    fileSearchResult
                    |> Option.exists (fun (query, directory) -> query <> fileSearch || directory <> fileSearchDirectory)

                rows.Add(
                    text (
                        (if stale then
                             "Previous search results for "
                         else
                             "Search results for ")
                        + source
                    )
                )

                if stale then
                    let requested = "“" + fileSearch + "” in " + fileSearchDirectory

                    if panel.request.IsSome then
                        rows.Add(text ("Searching " + requested + ellipsis))
                    elif panel.notice.IsSome then
                        rows.Add(text ("Search for " + requested + " failed; previous results remain visible."))

            rows.Add(
                buttons
                    [ if panel.name = PanelKind.Changes then
                          button "Files" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Files))
                          button "Refresh" refresh
                      else
                          if searchPage.IsSome then
                              button "Files" (fun () ->
                                  openDirectory (if directoryRoot = "" then "." else directoryRoot))

                          button "Changes" (fun () ->
                              changePage (PanelAction.SetWorkspaceOptions false)
                              dispatch (ClientAction.OpenPanel PanelKind.Changes))

                          button (if workspaceOptions then "Hide options" else "Options") (fun () ->
                              changePage (PanelAction.SetWorkspaceOptions(not (pageModel ()).workspaceOptions))) ]
            )

            if workspaceOptions && panel.name <> PanelKind.Changes then
                rows.Add(
                    buttons
                        [ button "Refresh" refresh
                          button (if showIgnored then "Hide ignored" else "Show ignored") (fun () ->
                              changePage (PanelAction.SetShowIgnored(not (pageModel ()).showIgnored))
                              changeDirectory DirectoryAction.Clear
                              openDirectory (if directoryRoot = "" then "." else directoryRoot))

                          button "Browse path" (fun () ->
                              changeDirectory (DirectoryAction.SetRoot "")

                              openDirectory path)
                          if panel.name = PanelKind.Files then
                              button "Create directory" (fun () -> workspace (WorkspaceAction.Mkdir(path)))

                              button "Use directory" (fun () ->
                                  dispatch (ClientAction.SetBinding(Some path, None, None))) ]
                )

    let renderWorkspacePosition (frame: PanelRenderFrame) file =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame

        let lineValue = ClientEditors.panelText actions.target PanelField.Line "" state
        let button = renderButton frame
        let entry = renderEntry frame
        let workspace = renderWorkspace frame

        let offsetField = PanelField.ByteOffset file
        let offsetDraft () = fieldText offsetField ""
        rows.Add(entry "Go to byte" offsetField (offsetDraft ()))

        rows.Add(
            button "Go" (fun () ->
                match Int32.TryParse(offsetDraft ()) with
                | true, position when position >= 0 ->
                    workspace (WorkspaceAction.Preview(file, PreviewPosition.Offset((int64 position)), 8192))
                | _ ->
                    dispatch (
                        ClientAction.ValidationFailed(
                            (ClientOperation.Workspace WorkspaceOperation.Preview),
                            "Enter a nonnegative byte offset."
                        )
                    ))
        )

        rows.Add(entry "Go to line" PanelField.Line lineValue)

        rows.Add(
            button "Go to line" (fun () ->
                match Int32.TryParse(fieldText PanelField.Line "") with
                | true, position when position > 0 ->
                    workspace (WorkspaceAction.Preview(file, PreviewPosition.Line position, 8192))
                | _ ->
                    dispatch (
                        ClientAction.ValidationFailed(
                            (ClientOperation.Workspace WorkspaceOperation.Preview),
                            "Enter a positive line number."
                        )
                    ))
        )

    let renderWorkspacePreview (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let button = renderButton frame
        let workspace = renderWorkspace frame
        let loadDiff = renderLoadDiff frame
        let reading = panel.name = PanelKind.Reader
        let readerActions = panel.name = PanelKind.ReaderActions

        let payload =
            if readerActions then
                ClientState.readerPanel state |> Option.bind _.data
            else
                panel.data

        let workspaceText = payload |> Option.bind ClientPanelData.workspaceText

        let display = renderDisplay frame

        match workspaceText with
        | None -> ()
        | Some page ->
            let isDiff = page.comparison.IsSome
            let file = page.path
            let sourceText = defaultArg page.text ""
            let offset = page.rangeStart
            let ending = page.rangeEnd
            let total = page.totalBytes
            let comparison = defaultArg (page.comparison |> Option.map _.key) ""
            let line = defaultArg page.lineStart 0L

            if not reading then
                rows.Add(
                    text (
                        if isDiff then
                            sprintf
                                "%s · %s · bytes %d / %d%s"
                                file
                                comparison
                                ending
                                total
                                (if ending < total then
                                     " · more available"
                                 else
                                     " · complete")
                        else
                            sprintf
                                "%s · %s · bytes %d–%d / %d%s"
                                file
                                (defaultArg page.mediaType "")
                                offset
                                ending
                                total
                                (if line > 0L then sprintf " · line %d" line else "")
                    )
                )

            let source = ItemCaptureSource.fromWorkspace page

            if not reading then
                rows.Add(
                    buttons
                        [ button "Add to message" (fun () ->
                              let selection =
                                  match savedReader (ReaderKey.Panel(state.selected, PanelKind.Reader, None)) with
                                  | Some reader -> reader.Selection |> Option.filter (fun (a, b) -> a <> b)
                                  | _ -> None

                              let fields =
                                  match selection with
                                  | Some(a, b) ->
                                      let start = min a.Offset b.Offset
                                      let finish = max a.Offset b.Offset
                                      let captured = sourceText.Substring(start, finish - start)

                                      let byteStart =
                                          Encoding.UTF8.GetByteCount(sourceText.Substring(0, start)) |> int64

                                      let byteEnd = byteStart + int64 (Encoding.UTF8.GetByteCount captured)

                                      let provenance =
                                          ItemCaptureSource.fromWorkspace
                                              { page with
                                                  rangeStart = offset + byteStart
                                                  rangeEnd = offset + byteEnd }

                                      WorkspaceAction.CaptureText(captured, provenance)
                                  | None when isDiff -> WorkspaceAction.CaptureText(sourceText, source)
                                  | None ->
                                      WorkspaceAction.CaptureFile(
                                          file,
                                          offset,
                                          Some(int (max 1L (ending - offset))),
                                          Some page.version
                                      )

                              if sourceText <> "" then
                                  workspace fields
                              else
                                  dispatch (
                                      ClientAction.ValidationFailed(
                                          (ClientOperation.Workspace WorkspaceOperation.Capture),
                                          "This preview has no text to attach."
                                      )
                                  ))
                          button "Previous" (fun () ->
                              if not isDiff then
                                  workspace (
                                      WorkspaceAction.Preview(
                                          file,
                                          PreviewPosition.Offset((max 0L (offset - 8192L))),
                                          8192
                                      )
                                  ))
                          button "Next" (fun () ->
                              if not isDiff then
                                  workspace (WorkspaceAction.Preview(file, PreviewPosition.Offset(ending), 8192))) ]
                )

                if isDiff && ending < total then
                    rows.Add(button "More diff" (fun () -> loadDiff file ending))

                if not isDiff then
                    renderWorkspacePosition frame file

            if not readerActions then
                if sourceText <> "" then
                    rows.Add(display ReaderSlot.Source file sourceText)
                else
                    rows.Add(
                        text
                            "Binary or empty preview; text is unavailable. Open the file in an external editor for full content."
                    )

    let rec renderDirectoryTree (frame: PanelRenderFrame) depth directoryPath =
        let panel = frame.panel
        let changePage = renderChangePage frame
        let directories = panel.tree.pages

        let expandedDirectories = panel.tree.expanded
        let workspace = renderWorkspace frame

        let changeDirectory = renderDirectoryChange frame
        let directory = renderDirectory frame
        let openDirectory = renderOpenDirectory frame


        if depth > 12 then
            []
        else
            match directories.TryFind directoryPath with
            | None -> []
            | Some page ->
                let items = page.items
                let cursor = defaultArg page.cursor ""

                let listed =
                    items
                    |> List.collect (fun item ->
                        let file = item.path
                        let isDirectory = item.directory
                        let git = item.git

                        let marks =
                            [ if (git |> Option.exists _.staged) then
                                  "S"
                              if (git |> Option.exists _.unstaged) then
                                  "M"
                              if (git |> Option.exists _.untracked) then
                                  "?"
                              if (git |> Option.exists _.conflicted) then
                                  "!" ]
                            |> String.concat ""

                        let prefix =
                            String.replicate depth "  "
                            + (if isDirectory then
                                   (if (preferences ()).simpleSymbols then
                                        if expandedDirectories.Contains file then "[-] " else "[+] "
                                    elif expandedDirectories.Contains file then
                                        "▾ "
                                    else
                                        "▸ ")
                               else
                                   "  ")

                        let label = prefix + item.name + (if marks = "" then "" else " [" + marks + "]")

                        let action () =
                            changePage (PanelAction.SetFieldText(PanelField.Path, file))

                            if isDirectory then
                                if
                                    (current ()).panel
                                    |> Option.exists (fun panel -> panel.tree.expanded.Contains file)
                                then
                                    changeDirectory (DirectoryAction.Collapse file)
                                else
                                    openDirectory file

                            else
                                workspace (WorkspaceAction.Preview(file, PreviewPosition.Offset 0L, 8192))

                        (file, label, action)
                        :: (if isDirectory && expandedDirectories.Contains file then
                                renderDirectoryTree frame (depth + 1) file
                            else
                                []))

                listed
                @ (if cursor = "" then
                       []
                   else
                       [ "more:" + directoryPath,
                         String.replicate depth "  " + "More in " + directoryPath,
                         fun () -> directory directoryPath (Some cursor) ])

    let renderWorkspaceListing (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let pageModel = renderPageModel frame
        let changePage = renderChangePage frame
        let fileBrowser = TerminalLayout.isFileBrowser panel.name

        let gitStatusEntries =
            panel.gitStatus |> Option.map _.entries |> Option.defaultValue []

        let directoryRoot = panel.tree.root

        let gitStatusCursor =
            panel.gitStatus |> Option.bind _.cursor |> Option.defaultValue ""

        let fileSearch = panel.view.fileSearch
        let fileSearchDirectory = panel.view.fileSearchDirectory
        let staged = panel.view.staged

        let button = renderButton frame
        let list = renderList frame
        let workspace = renderWorkspace frame
        let loadDiff = renderLoadDiff frame
        let reading = panel.name = PanelKind.Reader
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


        let tree = renderDirectoryTree frame

        if not reading && not readerActions then
            let values =
                if panel.name = PanelKind.Changes then
                    gitStatusEntries
                    |> List.sortBy _.path
                    |> List.map (fun item ->
                        let file = item.path

                        file,
                        item.index + item.worktree + " " + file,
                        fun () ->
                            changePage (PanelAction.SetFieldText(PanelField.Path, file))
                            loadDiff file 0L)
                elif searchPage.IsSome then
                    (searchPage |> Option.map _.hits |> Option.defaultValue [])
                    |> List.map (fun item ->
                        let file = item.path

                        (String.concat
                            "\u0000"
                            [ file
                              item.kind.key
                              string (defaultArg item.line 0L)
                              string (defaultArg item.column 0L) ]),
                        file + " " + defaultArg item.preview "",
                        fun () ->
                            changePage (PanelAction.SetFieldText(PanelField.Path, file))

                            workspace (WorkspaceAction.Preview(file, PreviewPosition.Offset 0L, 8192)))
                elif directoryRoot = "" then
                    []
                else
                    tree 0 directoryRoot

            if panel.name = PanelKind.Changes then
                rows.Add(
                    button
                        (if staged then
                             "Diff: HEAD → index"
                         else
                             "Diff: index → working tree")
                        (fun () -> changePage (PanelAction.SetStaged(not (pageModel ()).staged)))
                )

            if fileBrowser then
                rows.Add(list values)

            elif not values.IsEmpty then
                rows.Add(list values)

            if panel.name = PanelKind.Changes then
                if gitStatusCursor <> "" then
                    rows.Add(
                        button "More changes" (fun () ->

                            workspace (WorkspaceAction.GitStatus(".", Some gitStatusCursor, 50)))
                    )

            let continuation =
                searchPage |> Option.bind _.continuation |> Option.defaultValue ""

            if continuation <> "" then
                rows.Add(
                    button "More matches" (fun () ->
                        workspace (
                            WorkspaceAction.Search(
                                fileSearchDirectory,
                                fileSearch,
                                WorkspaceSearchMode.Paths,
                                Some continuation,
                                50
                            )
                        ))
                )

    let renderFilesPanel (frame: PanelRenderFrame) =
        renderWorkspaceToolbar frame
        renderWorkspacePreview frame
        renderWorkspaceListing frame

    let renderModelPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let view = ClientState.conversation state
        let settings = panel.data |> Option.bind ClientPanelData.settings

        let setDraft = renderSetDraft frame
        let button = renderButton frame
        let entry = renderEntry frame
        let listNamed = renderListNamed frame
        let settingsChoices = renderSettingsChoices frame

        let currentModel =
            view.model
            |> Option.defaultValue (settings |> Option.map _.effective.model |> Option.defaultValue "")

        let currentEffort = view.effort |> Option.defaultValue ""
        let saved = settings |> Option.map _.saved

        let candidate field fallback = fieldText field fallback

        let chosenModel = candidate PanelField.Model currentModel
        let chosenEffort = candidate PanelField.ReasoningEffort currentEffort

        let apply () =
            let latest = current ()
            let current = ClientState.conversation latest
            let modelName = candidate PanelField.Model (current.model |> Option.defaultValue "")

            let effort =
                candidate PanelField.ReasoningEffort (current.effort |> Option.defaultValue "")

            let modelChanged = current.model <> Some modelName
            let effortChanged = current.effort <> (if effort = "" then None else Some effort)

            if String.IsNullOrWhiteSpace modelName then
                dispatch (ClientAction.ValidationFailed(ClientOperation.Binding, "Choose a model before applying it."))
            elif not modelChanged && not effortChanged then
                dispatch (
                    ClientAction.ValidationFailed(
                        ClientOperation.Binding,
                        "This model and reasoning effort are already in use."
                    )
                )
            elif current.session.IsNone then
                dispatch (
                    ClientAction.SetBinding(
                        None,
                        (if modelChanged then Some modelName else None),
                        (if effortChanged && effort <> "" then Some effort else None)
                    )
                )

                if effortChanged && effort = "" then
                    dispatch ClientAction.ClearEffort
            else
                let change =
                    { BindingRequest.empty with
                        model = if modelChanged then Some modelName else None
                        reasoning_effort =
                            if effortChanged then
                                Some(if effort = "" then None else Some effort)
                            else
                                None }

                dispatch (ClientState.control (fun session -> ControlRequest.Bind(session, change)) latest)

        rows.Add(
            text (
                if view.session.IsSome then
                    "Current Session · "
                    + (ClientState.selectedSession state
                       |> Option.map SessionDisplay.snapshot
                       |> Option.defaultValue "New session")
                else
                    "New conversation · local choice until the first message"
            )
        )

        rows.Add(text ("Current model: " + (if currentModel = "" then "unspecified" else currentModel)))

        rows.Add(
            text (
                "Current reasoning: "
                + (if currentEffort = "" then "default" else currentEffort)
            )
        )

        rows.Add(text ("Saved default: " + SettingFields.field SettingField.Model saved))
        rows.Add(text ("Candidate: " + (if chosenModel = "" then "none" else chosenModel)))
        rows.Add(entry "Model" PanelField.Model chosenModel)

        rows.Add(
            listNamed
                PanelListSlot.ModelChoices
                (settingsChoices _.model_choices
                 |> List.map (fun name -> name, name, fun () -> setDraft PanelField.Model name))
        )

        rows.Add(entry "Reasoning effort" PanelField.ReasoningEffort chosenEffort)

        rows.Add(
            listNamed
                PanelListSlot.ReasoningChoices
                (("", "Default reasoning", fun () -> setDraft PanelField.ReasoningEffort "")
                 :: (settingsChoices _.reasoning_choices
                     |> List.map (fun name -> name, name, fun () -> setDraft PanelField.ReasoningEffort name)))
        )

        rows.Add(text "The backend checks model and reasoning choices when applied.")
        frame.enterAction <- apply

        rows.Add(
            buttons
                [ button
                      (if view.session.IsSome then
                           "Use in this Session"
                       else
                           "Use for this conversation")
                      apply
                  button "More settings" (fun () -> dispatch ClientAction.OpenSettings) ]
        )

    let renderSettingsPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let view = ClientState.conversation state
        let panelState = ClientState.panelModel state

        let settings = panel.data |> Option.bind ClientPanelData.settings

        let settingsVersion = settings |> Option.map _.version |> Option.defaultValue ""
        let defaultsDraft = panelState.defaultsDraft
        let savingDefaults = ClientRequests.savingDefaults state

        let selectedField =
            if panelState.settingsScope = SettingsScope.Defaults then
                defaultsDraft |> Option.bind _.selectedField
            else
                panelState.selectedSessionField

        let settingsScope = panelState.settingsScope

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

        let liveDraft = renderLiveDraft frame
        let setFieldValue = renderSetFieldValue frame
        let button = renderButton frame
        let entry = renderEntry frame
        let listNamed = renderListNamed frame
        let control = renderControl frame
        let defaultDraftControls = renderDefaultDraftControls frame
        let settingsChoices = renderSettingsChoices frame

        if settingsScope = SettingsScope.Defaults then
            defaultDraftControls ()

        rows.Add(
            buttons
                [ button "Current Session" (fun () -> change (PanelAction.SetSettingsScope SettingsScope.Session))
                  button "New Session defaults" (fun () -> change (PanelAction.SetSettingsScope SettingsScope.Defaults))
                  button "Tools and access" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Tools))
                  button "Interface" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Preferences)) ]
        )

        rows.Add(
            text (
                if settingsScope = SettingsScope.Defaults then
                    "Saved defaults; backend restart required. Running Sessions are unchanged."
                else
                    "Current Session. Changes are refused while a model request is running."
            )
        )

        if settings |> Option.exists _.restart_required then
            rows.Add(text "Saved and effective configuration differ. Restart the backend when its work permits.")

        if selectedField.IsSome then
            rows.Add(entry selectedField.Value.key fieldKey.Value (liveDraft ()))

            if settingsScope = SettingsScope.Session || not savingDefaults then
                rows.Add(
                    button "Apply" (fun () ->
                        if settingsScope = SettingsScope.Session then
                            match selectedField.Value with
                            | SettingField.Model -> dispatch (ClientAction.SetBinding(None, Some(liveDraft ()), None))
                            | SettingField.Workdir ->
                                dispatch (ClientAction.SetBinding(Some(liveDraft ()), None, None))
                            | SettingField.ReasoningEffort when (liveDraft ()) = "" ->
                                dispatch ClientAction.ClearEffort
                            | SettingField.ReasoningEffort ->
                                dispatch (ClientAction.SetBinding(None, None, Some(liveDraft ())))
                            | _ ->
                                let values =
                                    (liveDraft ()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                    |> Array.toList
                                    |> Some

                                let change =
                                    match selectedField.Value with
                                    | SettingField.Tools ->
                                        { BindingRequest.empty with
                                            tools = values }
                                    | _ -> invalidOp "Unknown binding field."

                                control (fun session -> ControlRequest.Bind(session, change))
                        else
                            dispatch ClientAction.ApplyDefaults)
                )

        if selectedField = Some SettingField.Model then
            rows.Add(text "Model choices (or enter a model name):")

            rows.Add(
                listNamed
                    PanelListSlot.ModelChoices
                    (settingsChoices _.model_choices
                     |> List.map (fun name -> name, name, fun () -> setFieldValue name))
            )

        if selectedField = Some SettingField.ReasoningEffort then
            rows.Add(text "Reasoning choices (or enter a value):")

            rows.Add(
                listNamed
                    PanelListSlot.ReasoningChoices
                    (("", "clear", fun () -> setFieldValue "")
                     :: (settingsChoices _.reasoning_choices
                         |> List.map (fun name -> name, name, fun () -> setFieldValue name)))
            )

        let current = ClientState.selectedSession state

        let settingFields =
            if settingsScope = SettingsScope.Defaults then
                [ SettingField.Kind
                  SettingField.Model
                  SettingField.ReasoningEffort
                  SettingField.KeyEnvironment
                  SettingField.AuthFile
                  SettingField.BaseUrl
                  SettingField.ContextWindow
                  SettingField.MaxTokens
                  SettingField.LocalEnabled
                  SettingField.LocalRoot ]
                |> List.map (fun name -> name, SettingFields.savedField name settings)
            else
                [ SettingField.Model, defaultArg view.model ""
                  SettingField.ReasoningEffort, defaultArg view.effort ""
                  SettingField.Workdir, view.workdir
                  SettingField.Tools,
                  current
                  |> Option.map (fun s -> String.concat "\n" s.binding.tools)
                  |> Option.defaultValue "" ]

        rows.Add(
            listNamed
                PanelListSlot.SettingsFields
                (settingFields
                 |> List.map (fun (name, value) ->
                     name.key,
                     name.key + " · " + value.Replace("\n", ", "),
                     fun () ->
                         change (
                             if settingsScope = SettingsScope.Defaults then
                                 PanelAction.SelectDefaultField(name, value, settingsVersion)
                             else
                                 PanelAction.SelectSessionField(name, value)
                         )))
        )

        rows.Add(button "Connection setup" (fun () -> dispatch (ClientAction.OpenPanel PanelKind.Setup)))

    let renderSetupPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let settings = panel.data |> Option.bind ClientPanelData.settings

        let savingDefaults = ClientRequests.savingDefaults state

        let editDefault = renderEditDefault frame
        let defaultValue = renderDefaultValue frame
        let button = renderButton frame
        let entry = renderEntry frame
        let list = renderList frame
        let defaultDraftControls = renderDefaultDraftControls frame

        defaultDraftControls ()
        let saved = settings |> Option.map _.saved

        for name in
            [ SettingField.Kind
              SettingField.Model
              SettingField.KeyEnvironment
              SettingField.AuthFile
              SettingField.BaseUrl ] do
            let value = defaultValue name (SettingFields.field name saved)

            rows.Add(entry name.key (PanelField.Default name) value)

        rows.Add(
            buttons (
                [ "stub"
                  "openai-responses"
                  "openai-chat"
                  "openai-chatgpt"
                  "anthropic"
                  "deepseek-chat"
                  "deepseek-responses" ]
                |> List.map (fun kind -> button kind (fun () -> editDefault SettingField.Kind kind))
            )
        )

        let choices = settings |> Option.map _.model_choices |> Option.defaultValue []

        rows.Add(
            list (
                choices
                |> List.map (fun name -> name, name, fun () -> editDefault SettingField.Model name)
            )
        )

        rows.Add(text "Enter environment variable names or authentication file paths. Never paste a secret here.")

        if not savingDefaults then
            rows.Add(button "Save defaults" (fun () -> dispatch ClientAction.ApplyDefaults))

    let renderRewindPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let view = ClientState.conversation state
        let button = renderButton frame
        let list = renderList frame
        let display = renderDisplay frame

        let pending = ClientState.pendingRewind state

        rows.Add(
            text (
                if pending.IsSome then
                    "Confirm the pending prompt edit. Enter continues; Esc leaves it pending."
                else
                    "Select a prompt to edit. Enter rewinds before that turn; Esc cancels."
            )
        )

        rows.Add(text "Files and external resources are not reverted.")

        let candidates =
            match pending with
            | Some(_, draft) -> [ draft.input, draft.text ]
            | None ->
                ClientState.rewindCandidates state
                |> List.map (fun item -> item.record.Value.value, item.text)

        rows.Add(
            list (
                candidates
                |> List.map (fun (input, text) ->
                    input, text.Replace("\n", " "), fun () -> dispatch (ClientAction.RewindPrompt input))
            )
        )

        match view.cursor with
        | Some cursor when pending.IsNone ->
            rows.Add(button "Load older turns" (fun () -> dispatch (ClientAction.LoadHistory(Some cursor, None))))
        | _ -> ()

        let selected =
            panel.view.listSelections.TryFind
                { panel = PanelKind.Rewind
                  slot = PanelListSlot.Main }

        candidates
        |> List.tryFind (fun (input, _) -> Some input = selected || (selected.IsNone && input = fst candidates.Head))
        |> Option.iter (fun (_, text) -> rows.Add(display ReaderSlot.Help "Selected prompt" text))

    let renderClosePanel (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let button = renderButton frame
        let control = renderControl frame

        rows.Add(text (sprintf "Close Session · %s" state.selected))
        rows.Add(text "This ends the selected Session and stops its work and descendants.")
        rows.Add(button "Close Session" (fun () -> control ControlRequest.Close))

    let renderCallPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let view = ClientState.conversation state
        let panelState = ClientState.panelModel state

        let selectedCall = panelState.selectedCall
        let display = renderDisplay frame

        let call = state.calls.TryFind selectedCall

        let retained =
            view.toolDetails.TryFind selectedCall
            |> Option.defaultValue []
            |> List.sortByDescending (fun record -> record.recordPosition |> Option.defaultValue 0L)

        let blockedBySession =
            ClientState.selectedSession state
            |> Option.exists (fun selected -> List.contains selectedCall selected.blocked_calls)

        let blocked =
            match call with
            | Some current -> current.state = CallRunState.Blocked
            | None -> blockedBySession

        let facts =
            [ "Call: " + selectedCall
              "Target: "
              + (call |> Option.map _.target.name |> Option.defaultValue "Unavailable")
              "State: "
              + (call
                 |> Option.map _.state.key
                 |> Option.defaultValue (
                     if blocked then
                         "blocked (Session snapshot)"
                     else
                         "Unavailable"
                 ))
              "Session: "
              + (call
                 |> Option.map _.session
                 |> Option.defaultValue (
                     ClientState.selectedSession state
                     |> Option.map _.session
                     |> Option.defaultValue "Unavailable"
                 ))
              "Problem: "
              + (call |> Option.bind _.problem |> Option.defaultValue "Unavailable")
              "Result: " + (call |> Option.bind _.result |> Option.defaultValue "Unavailable") ]

        let retainedText =
            retained
            |> List.map (fun item -> item.label + " · " + item.state.key + "\n" + item.text)

        rows.Add(display ReaderSlot.Call "Call" (String.concat "\n" (facts @ retainedText)))

        if call.IsNone && retained.IsEmpty then
            rows.Add(text "Loading retained Call details, or the source is unavailable.")

        if blocked then
            rows.Add(
                text
                    "The original outcome remains unknown. Describe new observations in a message or request a new inspection tool call."
            )

    let renderGoalPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let panelState = ClientState.panelModel state

        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let entry = renderEntry frame
        let control = renderControl frame
        let display = renderDisplay frame

        let snapshot = ClientState.selectedSession state
        let goal = snapshot |> Option.bind _.goal

        let content =
            match goal with
            | None when selectedMetadataMissing -> "Goal information is unavailable until Session details load."
            | None -> "No goal is recorded for this Session."
            | Some goal ->
                String.concat
                    "\n"
                    [ "Objective: " + goal.objective
                      "Revision: " + string goal.revision
                      "State: " + goal.state.key
                      "Reason: " + (if goal.reason = "" then "Unavailable" else goal.reason)
                      "Observations: "
                      + (if goal.evidence.IsEmpty then
                             "None"
                         else
                             goal.evidence |> List.map _.value |> String.concat ", ") ]

        rows.Add(display ReaderSlot.Goal "Goal" content)

        goal
        |> Option.iter (fun currentGoal ->
            if not currentGoal.evidence.IsEmpty then
                rows.Add(text "Observations")

                for source in currentGoal.evidence do
                    rows.Add(
                        button ("Open evidence · " + source.value) (fun () ->
                            dispatch (ClientAction.OpenEvidence source))
                    ))

        let editable =
            snapshot
            |> Option.exists (fun selected -> selected.parent.IsNone && selected.state <> SessionRunState.Ended)

        if editable then
            if panelState.goalEdit.isEditing then
                let liveRevision = goal |> Option.map _.revision

                if panelState.goalEdit.NeedsReview liveRevision then
                    rows.Add(
                        text
                            "The recorded goal changed while this draft was open. Review the current definition above before applying your draft."
                    )

                rows.Add(entry "Objective" PanelField.GoalObjective (draftFor PanelField.GoalObjective))

                if panelState.goalEdit.baseRevision <> liveRevision then
                    rows.Add(button "Review current definition" (fun () -> dispatch ClientAction.ReviewGoalEdit))
                else
                    rows.Add(button "Apply goal" (fun () -> dispatch ClientAction.ApplyGoalEdit))

                rows.Add(button "Keep current goal" (fun () -> change (PanelAction.CancelGoalEdit)))
            else
                rows.Add(
                    button (if goal.IsSome then "Edit goal" else "Set goal") (fun () ->
                        dispatch ClientAction.BeginGoalEdit)
                )

            if goal.IsSome then
                rows.Add(text "Clear goal stops automatic continuation; it does not cancel admitted actions.")

                rows.Add(
                    button "Clear goal" (fun () ->
                        control (fun session ->
                            ControlRequest.Goal
                                { session = session
                                  expected_revision = goal.Value.revision
                                  definition = None }))
                )

                rows.Add(text "Stop work cancels this Session and its descendants; effects may be uncertain.")
                rows.Add(button "Stop work" (fun () -> dispatch (ClientAction.StopAgent)))
        elif snapshot |> Option.exists (fun selected -> selected.parent.IsSome) then
            rows.Add(
                text "This child goal is part of its parent assignment. Change the assignment from the parent Session."
            )

    let renderBudgetPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let entry = renderEntry frame
        let control = renderControl frame
        let display = renderDisplay frame

        match ClientState.selectedSession state with
        | None when selectedMetadataMissing ->
            rows.Add(text "Budget information is unavailable until Session details load.")
        | None -> rows.Add(text "No Session budget exists for this local draft.")
        | Some selected ->
            let owner = selected.budget_owner
            let isRoot = owner = selected.session
            let metadataKnown = not (String.IsNullOrEmpty owner)

            let limit =
                if metadataKnown then
                    selected.budget_limit
                    |> Option.map string
                    |> Option.defaultValue "No configured budget"
                else
                    "Unavailable"

            let balance =
                if metadataKnown then
                    selected.balance
                    |> Option.map string
                    |> Option.defaultValue "No configured budget"
                else
                    "Unavailable"

            rows.Add(
                display
                    ReaderSlot.Budget
                    "Budget"
                    (String.concat
                        "\n"
                        [ "Budget owner: " + (if metadataKnown then owner else "Unavailable")
                          "Scope: "
                          + (if not metadataKnown then
                                 "Unavailable"
                             elif isRoot then
                                 "root and descendants"
                             else
                                 "shared root budget; this child has no separate allocation")
                          "Current total token limit: " + limit
                          "Reported charged tokens: " + string selected.tokens_charged
                          "Reported remaining balance: " + balance
                          "Charges include reservations and descendant work. This token limit is not a monetary spending guarantee." ])
            )

            if metadataKnown && not isRoot then
                rows.Add(
                    button "Open root budget" (fun () ->
                        dispatch (ClientAction.VisitSession(owner, ClientAction.OpenPanel PanelKind.Budget)))
                )
            elif metadataKnown && selected.state <> SessionRunState.Ended then
                rows.Add(
                    text
                        "Enter a new total token budget. It must be nonnegative and can only increase; the backend checks the current limit."
                )

                rows.Add(entry "New total token budget" PanelField.TokenBudget (draftFor PanelField.TokenBudget))

                let pending =
                    state.pending
                    |> Map.exists (fun _ request ->
                        request.target = state.selected
                        && (match request.request with
                            | Request.Control(_, ControlRequest.Budget _) -> true
                            | _ -> false))

                if pending then
                    rows.Add(text "Budget change pending; the balance above is the last recorded value.")

                rows.Add(
                    button "Apply new total" (fun () ->
                        let proposed = fieldText PanelField.TokenBudget (draftFor PanelField.TokenBudget)

                        match Int64.TryParse proposed with
                        | true, value when value >= 0L ->
                            control (fun session -> ControlRequest.Budget(session, value))
                        | _ ->
                            dispatch (
                                ClientAction.ValidationFailed(
                                    ClientOperation.Budget,
                                    "Enter a nonnegative integer total token budget."
                                )
                            ))
                )

    let renderToolsPanel (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let rows = frame.rows
        let dispatch = renderDispatch frame
        let change = renderChange frame
        let view = ClientState.conversation state
        let listSelections = panel.view.listSelections

        let draftFor = renderDraftFor frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame
        let entry = renderEntry frame
        let listNamed = renderListNamed frame
        let display = renderDisplay frame

        let snapshot = ClientState.selectedSession state
        let inspection = state.capabilities.TryFind state.selected

        let binding = snapshot |> Option.map (fun selected -> selected.binding)

        rows.Add(
            display
                ReaderSlot.Tools
                "Tools and access"
                (match binding with
                 | Some current ->
                     String.concat
                         "\n"
                         [ "Session: " + snapshot.Value.session
                           "Working directory: " + current.workdir
                           "Selected tools: "
                           + (if current.tools.IsEmpty then
                                  "None"
                              else
                                  String.concat ", " current.tools)
                           "Working directory and access are separate settings. Availability below is a host inspection, not a model request offer." ]
                 | None ->
                     if selectedMetadataMissing then
                         "Session tool binding is unavailable until Session details load."
                     else
                         String.concat
                             "\n"
                             [ "Local conversation draft; no Session-specific tool availability is known."
                               "Candidate directory: " + view.workdir
                               "Candidate model: " + (view.model |> Option.defaultValue "Backend default")
                               "Saved defaults require an admitted Session before capability inspection." ])
        )

        rows.Add(
            button "Edit access" (fun () ->
                change (PanelAction.SetSettingsScope SettingsScope.Session)
                dispatch ClientAction.OpenSettings)
        )

        let search = draftFor PanelField.CapabilityQuery

        frame.enterAction <-
            (fun () -> dispatch (ClientAction.RefreshCapabilities(draftFor PanelField.CapabilityQuery, None)))

        rows.Add(entry "Search capabilities" PanelField.CapabilityQuery search)
        rows.Add(button "Search" frame.enterAction)

        rows.Add(
            button "Refresh" (fun () ->
                dispatch (
                    ClientAction.RefreshCapabilities(
                        inspection |> Option.map _.query |> Option.defaultValue search,
                        None
                    )
                ))
        )

        match inspection with
        | None -> rows.Add(text "Capability inspection has not loaded.")
        | Some capabilities ->
            let freshness =
                if state.connected then
                    "Inspection snapshot"
                else
                    "Last known inspection (disconnected)"

            rows.Add(
                text (
                    freshness
                    + " · Session "
                    + (if capabilities.sessionId = "" then
                           "unavailable"
                       else
                           capabilities.sessionId)
                )
            )

            rows.Add(text ("Inspection: " + capabilities.status.label))
            capabilities.notice |> Option.iter (fun notice -> rows.Add(text notice))

            let entries = capabilities.entries |> List.sortBy (fun item -> item.kind, item.name)

            if capabilities.status = CapabilityStatus.Ready && entries.IsEmpty then
                rows.Add(text "No capabilities match this search.")

            let label (entry: CapabilityEntry) =
                let selected =
                    match entry.selected with
                    | Some true -> "selected"
                    | Some false -> "not selected"
                    | None -> "selection unavailable"

                let state =
                    match entry.available with
                    | Some true -> "available"
                    | Some false -> "unavailable"
                    | None -> entry.activation |> Option.map _.key |> Option.defaultValue "state unavailable"

                entry.kind.key + " · " + entry.name + " · " + selected + " · " + state

            rows.Add(
                listNamed PanelListSlot.Capabilities (entries |> List.map (fun item -> item.id, label item, ignore))
            )

            let selectedId =
                listSelections.TryFind
                    { panel = panel.name
                      slot = PanelListSlot.Capabilities }

            selectedId
            |> Option.bind (fun id -> entries |> List.tryFind (fun item -> item.id = id))
            |> Option.iter (fun item ->
                let optional =
                    Option.filter (String.IsNullOrWhiteSpace >> not)
                    >> Option.defaultValue "Unavailable"

                rows.Add(
                    text (
                        String.concat
                            "\n"
                            [ "Description: " + optional (Some item.description)
                              "Source: " + optional item.source
                              "Contract key: " + optional item.contract_key
                              "Activation: " + optional (item.activation |> Option.map _.key)
                              "Reason: " + optional item.reason
                              if item.shortened then
                                  "Description shortened by the backend." ]
                    )
                ))

            capabilities.cursor
            |> Option.iter (fun cursor ->
                rows.Add(
                    button "More capabilities" (fun () ->
                        dispatch (ClientAction.RefreshCapabilities(capabilities.query, Some cursor)))
                ))

    let renderUnknownPanel (frame: PanelRenderFrame) =
        let rows = frame.rows

        rows.Add(text "Type / in the message editor to find actions.")

    member _.ClearToolDetailsCache() = toolDetailsCache <- None

    member _.ClearReaderSelection(target) =
        match savedReader (ReaderKey.Panel(target, PanelKind.Reader, None)) with
        | Some reader when reader.Selection.IsSome ->
            dispatch (ClientAction.SetReader(ReaderKey.Panel(target, PanelKind.Reader, None), reader.ClearSelection()))
            true
        | _ -> false

    member _.SetContext(id, text, selected) =
        change (PanelAction.SetContext(id, text, selected))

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
            toolDetailsCache <- None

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


        match panel.name with
        | PanelKind.Reference -> renderReferencePanel frame
        | PanelKind.Question -> renderQuestionPanel frame
        | PanelKind.Preferences -> renderPreferencesPanel frame
        | PanelKind.Item
        | PanelKind.Diagnostics -> renderItemPanel frame
        | PanelKind.Notice
        | PanelKind.Status -> renderNoticePanel frame
        | PanelKind.Help -> renderHelpPanel frame
        | PanelKind.Rename -> renderRenamePanel frame
        | PanelKind.Sessions -> renderSessionsPanel frame
        | PanelKind.Search -> renderSearchPanel frame
        | PanelKind.References -> renderReferencesPanel frame
        | PanelKind.Reader
        | PanelKind.ReaderActions when captured -> renderReaderPanel frame
        | PanelKind.Files
        | PanelKind.Changes
        | PanelKind.Reader
        | PanelKind.ReaderActions -> renderFilesPanel frame
        | PanelKind.Model -> renderModelPanel frame
        | PanelKind.Settings -> renderSettingsPanel frame
        | PanelKind.Setup -> renderSetupPanel frame
        | PanelKind.Rewind -> renderRewindPanel frame
        | PanelKind.Close -> renderClosePanel frame
        | PanelKind.Call -> renderCallPanel frame
        | PanelKind.Goal -> renderGoalPanel frame
        | PanelKind.Budget -> renderBudgetPanel frame
        | PanelKind.Tools -> renderToolsPanel frame
        | _ -> renderUnknownPanel frame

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
