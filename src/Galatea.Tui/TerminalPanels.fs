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
      current: unit -> ClientState
      dispatch: ClientAction -> unit
      append: string -> string -> unit
      palette: unit -> TerminalPalette
      reconnect: unit -> unit
      openLink: string -> unit
      revealResult: string -> unit }

type SessionListRow =
    { id: string
      label: string
      hasChildren: bool }

    override this.ToString() = this.label

module TerminalHelp =
    let content preferences =
        let configured action =
            match ClientPreferences.bindingsFor preferences action with
            | [] -> "unbound"
            | keys -> String.concat ", " keys

        let shortcuts =
            ClientPreferences.actions
            |> List.filter (fun action -> ClientPreferences.bindingsFor preferences action.id |> List.isEmpty |> not)
            |> List.groupBy _.scope
            |> List.map (fun (scope, actions) ->
                scope.Substring(0, 1).ToUpperInvariant()
                + scope.Substring(1)
                + "\n"
                + (actions
                   |> List.map (fun action -> action.label + ": " + configured action.id)
                   |> String.concat "\n"))
            |> String.concat "\n\n"

        "Send or execute: "
        + configured "composer.send"
        + ". Insert a newline: "
        + configured "composer.newline"
        + ". A trailing backslash also adds a line.\n\n"
        + "Interrupt, clear input, or quit: "
        + configured "composer.interrupt"
        + ". In a picker or Settings, this returns without applying edits or interrupting the agent. In the conversation, active work and pending interruption keep the draft. When idle, a nonempty composer draft is cleared with undo; an empty composer exits only when no panel or unsent reference remains.\n\n"
        + "Exit or delete forward: "
        + configured "composer.exit"
        + ". An empty composer exits only when no panel or unsent reference remains; otherwise it deletes forward. /quit exits explicitly.\n\n"
        + "Move between controls and reading areas: "
        + configured "panel.next-control"
        + " / "
        + configured "panel.previous-control"
        + ". Dismiss a panel or selection: "
        + configured "panel.dismiss"
        + ".\n\n"
        + "Type / at the start of the message editor to find actions above it. Keep typing to filter; Up/Down select and Tab completes without running. "
        + configured "composer.send"
        + " runs the selected action; "
        + configured "panel.dismiss"
        + " hides suggestions and keeps the text. Actions also include the selected message and open file; readers have an Actions button.\n\n"
        + "Direct commands: "
        + (ClientCommands.registry |> List.choose _.slash |> String.concat ", ")
        + ". /clear starts a new conversation; previous Sessions and their work remain.\n\n"
        + "Conversation selection: "
        + configured "conversation.select"
        + " starts or finishes; "
        + configured "conversation.clear-selection"
        + " clears. Reading controls (fixed): arrows move the reader; PageUp/Down scroll; Ctrl+Home/End move to the ends; Shift+arrows extend selection. In the composer, Up/Down browse inputs from this Session and mode when empty or already browsing, and otherwise move through multiline text.\n\n"
        + "Type ! at the start to enter Shell mode. Use the Message button or Backspace on an empty shell draft to return. Commands run locally without interactive input while this client stays usable; Ctrl+C cancels a running command. Sharing records the captured result without waking the agent. @ finds files to attach. Pasting never executes commands.\n\n"
        + "Effective key bindings\n"
        + shortcuts

module SessionListPresentation =
    let rowsWithSymbols simpleSymbols (state: ClientState) (loaded: JsonElement list) (expanded: Set<string>) =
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

        let liveEntry item =
            let id = ClientJson.text "session" item

            match state.sessions |> Map.tryFind id with
            | None -> item
            | Some snapshot ->
                let sessionCalls = callsBySession.TryFind id |> Option.defaultValue []

                let active =
                    sessionCalls
                    |> Seq.filter (fun call -> call.state = "blocked" || call.state = "running")
                    |> Seq.sortBy (fun call -> (if call.state = "blocked" then 0 else 1), -call.sequence)
                    |> Seq.tryHead

                let priority, activity =
                    match active with
                    | Some call when call.state = "blocked" -> 0L, "Needs resolution: " + call.target
                    | _ when snapshot.state = "blocked" -> 0L, "Needs resolution"
                    | _ when snapshot.state = "paused" -> 0L, "Paused"
                    | _ when snapshot.goal |> Option.exists (fun goal -> goal.state = "waiting") ->
                        0L,
                        "Goal waiting: "
                        + (snapshot.goal.Value.waiting_for
                           |> List.tryHead
                           |> Option.defaultValue snapshot.goal.Value.reason)
                    | _ when snapshot.state = "ended" -> 2L, "Ended"
                    | Some call -> 1L, "Running " + call.target
                    | _ when snapshot.state = "running" -> 1L, "Running model request"
                    | _ when snapshot.state = "runnable" -> 1L, "Ready to respond"
                    | _ -> 2L, "Idle"

                let lastActivity =
                    sessionCalls
                    |> List.fold
                        (fun latest call -> max latest call.sequence)
                        (max (ClientJson.number "last_activity" item) (latestItems.TryFind id |> Option.defaultValue 0L))

                let baseFields =
                    item.EnumerateObject()
                    |> Seq.filter (fun field ->
                        not (
                            List.contains
                                field.Name
                                [ "state"; "priority"; "activity"; "last_activity"; "title"; "preview" ]
                        ))
                    |> Seq.map (fun field -> field.Name, field.Value.Clone())
                    |> Seq.toList

                ClientJson.objectValue (
                    [ "state", ClientJson.value snapshot.state
                      "title", ClientJson.value (snapshot.title |> Option.defaultValue "")
                      "preview", ClientJson.value snapshot.preview
                      "priority", ClientJson.integer priority
                      "activity", ClientJson.value activity
                      "last_activity", ClientJson.integer lastActivity ]
                    @ baseFields
                )

        // Keep the accepted page's order stable while live updates revise row labels.
        let entries = loaded

        let order item =
            ClientJson.number "priority" item, -(ClientJson.number "last_activity" item), ClientJson.text "session" item

        let known = entries |> List.map (ClientJson.text "session") |> Set.ofList

        let childrenByParent =
            entries
            |> List.groupBy (ClientJson.text "parent")
            |> Map.ofList
            |> Map.map (fun _ children -> List.sortBy order children)

        let children parent =
            childrenByParent.TryFind parent |> Option.defaultValue []

        let familyOrders = Dictionary<string, int64 * int64 * string>()

        let rec groupOrder item =
            let id = ClientJson.text "session" item

            match familyOrders.TryGetValue id with
            | true, value -> value
            | _ ->
                let priority, activity =
                    children id
                    |> List.fold
                        (fun (priority, activity) child ->
                            let childPriority, childActivity, _ = groupOrder child
                            min priority childPriority, min activity childActivity)
                        (ClientJson.number "priority" item, -(ClientJson.number "last_activity" item))

                let value = priority, activity, id
                familyOrders.Add(id, value)
                value

        let rec visibleChildren parent =
            children parent
            |> List.collect (fun item ->
                let id = ClientJson.text "session" item

                if Set.contains id expanded then
                    item :: visibleChildren id
                else
                    [ item ])

        entries
        |> List.filter (fun item ->
            let parent = ClientJson.text "parent" item
            parent = "" || not (Set.contains parent known))
        |> List.sortBy groupOrder
        |> List.collect (fun item ->
            let id = ClientJson.text "session" item

            if Set.contains id expanded then
                item :: visibleChildren id
            else
                [ item ])
        |> List.map liveEntry
        |> List.map (fun item ->
            let id = ClientJson.text "session" item
            let parent = ClientJson.text "parent" item

            let binding =
                ClientJson.field "binding" item |> Option.defaultValue ClientJson.empty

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
                + ClientJson.text "activity" item
                + (if simpleSymbols then "; " else " · ")
                + ClientJson.text "workdir" binding
              hasChildren = childCount > 0 })

    let rows state loaded expanded =
        rowsWithSymbols false state loaded expanded

/// Reconcile accepted reader source changes before constructing the view.
module TerminalPanelState =
    let reconcileReaders (state: ClientState) =
        let readers =
            (state.interaction.readers, state.conversations |> Map.toList)
            ||> List.fold (fun readers (target, conversation) ->
                match
                    conversation.reader
                    |> Option.bind (fun reader -> reader.data |> Option.map (fun data -> reader, data))
                with
                | None -> readers
                | Some(reader, data) ->
                    let model =
                        state.panelModels.TryFind target |> Option.defaultValue TerminalPanelModel.empty

                    let title, text =
                        if reader.kind = "reference" then
                            reader.path, ClientJson.text "preview" data
                        elif ClientJson.field "text" data |> Option.isSome then
                            ClientJson.text "path" data, ClientJson.text "text" data
                        else
                            ClientJson.text "path" data, model.gitDiffText

                    let key = target + ":reader"
                    let saved = readers.TryFind key |> Option.defaultWith (fun () -> TranscriptState())

                    let changedTitle =
                        saved.Entries |> List.tryHead |> Option.forall (fun entry -> entry.id <> title)

                    let next =
                        saved.SetEntries
                            [ { id = title
                                kind = TranscriptKind.Source
                                label = ""
                                text = text
                                complete = true
                                state = "complete"
                                target = None
                                expanded = true } ]

                    let next = if changedTitle then next.Reveal title else next
                    readers.Add(key, next))

        { state with
            interaction =
                { state.interaction with
                    readers = readers } }

type private ToolDetailsRenderCache =
    { detailsTarget: string
      detailsItem: ClientItem
      detailsCall: CallSnapshot option
      detailsRecords: ClientItem list
      detailsRecordsLoaded: bool
      detailsProjection: ToolDetailsProjection
      renderedBody: string }

module ItemCaptureSource =
    let fromContext (contextId: string) (previewSource: JsonElement) selected toolItem =
        let str name value = name, ClientJson.value value

        if contextId <> "" && contextId = ClientJson.text "path" previewSource then
            let comparison = ClientJson.text "comparison" previewSource

            if comparison <> "" then
                let baseName, targetName =
                    match comparison with
                    | "HEAD to index" -> "HEAD", "index"
                    | "empty to working tree" -> "empty", "working tree"
                    | _ -> "index", "working tree"

                ClientJson.objectValue
                    [ str "kind" "diff"
                      str "id" (contextId + ":" + comparison)
                      str "path" contextId
                      str "base" baseName
                      str "target" targetName ]
            else
                ClientJson.objectValue
                    [ str "kind" "text"
                      str "id" contextId
                      str "path" contextId
                      str "version" (ClientJson.text "source_version" previewSource) ]
        else
            ClientJson.objectValue
                [ str
                      "kind"
                      (if selected || toolItem then
                           "text"
                       elif contextId.StartsWith("call:", StringComparison.Ordinal) then
                           "log"
                       else
                           "message")
                  str "id" contextId ]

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

    let readableToolDetails target item call records recordsLoaded =
        match toolDetailsCache with
        | Some cached when
            cached.detailsTarget = target
            && obj.ReferenceEquals(cached.detailsItem, item)
            && sameCall cached.detailsCall call
            && obj.ReferenceEquals(cached.detailsRecords, records)
            && cached.detailsRecordsLoaded = recordsLoaded
            ->
            cached.detailsProjection, cached.renderedBody
        | _ ->
            let projection = ToolPresentation.detailProjection target item records

            let text =
                ToolPresentation.detailText
                    target
                    item
                    projection
                    recordsLoaded
                    (call |> Option.bind _.result)
                    (call |> Option.bind _.problem)

            toolDetailsCache <-
                Some
                    { detailsTarget = target
                      detailsItem = item
                      detailsCall = call
                      detailsRecords = records
                      detailsRecordsLoaded = recordsLoaded
                      detailsProjection = projection
                      renderedBody = text }

            projection, text

    let updateInteraction transform =
        dispatch (ClientAction.UpdateInteraction(transform (current ()).interaction))

    let panelEditor key =
        (current ()).interaction.editors.TryFind key
        |> Option.defaultWith (fun () -> TextEditor())

    let setPanelEditor key editor =
        updateInteraction (fun interaction ->
            { interaction with
                editors = interaction.editors.Add(key, editor) })

    let configurePanelEditor editor onChange (bindings: Bindings) =
        let dismiss () =
            let state = current ()

            if state.panel.IsSome then
                dispatch ClientAction.ClosePanel
            elif state.workView = ClientWorkView.Settings then
                dispatch ClientAction.CloseSettings

        TerminalKeys.configureEditing
            (preferences ())
            editor
            onChange
            dismiss
            (fun () -> onChange (editor.DeleteForward()))
            dismiss
            bindings

    let savedReader key =
        (current ()).interaction.readers.TryFind key

    let replaceReader key reader =
        updateInteraction (fun interaction ->
            { interaction with
                readers = interaction.readers.Add(key, reader) })

    let model () =
        (current ()).panelModels.TryFind actions.target
        |> Option.defaultValue TerminalPanelModel.empty

    let change action =
        if (current ()).selected = actions.target then
            dispatch (ClientAction.UpdatePanel(actions.target, action))

    let safeDisplay (value: string) =
        let output = StringBuilder(value.Length)

        for character in value do
            if character = '\n' || character = '\t' || not (Char.IsControl character) then
                output.Append character |> ignore
            else
                output.Append '�' |> ignore

        output.ToString()

    member _.ClearToolDetailsCache() = toolDetailsCache <- None

    member _.ClearReaderSelection(target) =
        match savedReader (target + ":reader") with
        | Some reader when reader.Selection.IsSome ->
            replaceReader (target + ":reader") (reader.ClearSelection())
            true
        | _ -> false

    member _.SetContext(id, text, selected) =
        change (TerminalPanelAction.SetContext(id, text, selected))

    member _.ReferenceQuery
        with get () = (model ()).referenceQuery
        and set value = change (TerminalPanelAction.SetReferenceQuery value)

    member _.SearchReference() =
        let state = current ()

        if state.selected = actions.target then
            let value = model ()

            let fileSearch =
                if state.panel |> Option.exists (fun panel -> panel.name = "reference") then
                    value.referenceQuery
                else
                    value.path

            let owner = state.selected + "\u0000" + (ClientState.conversation state).workdir

            let fileSearchDirectory =
                if value.workspaceOwner <> owner || value.directoryRoot = "" then
                    "."
                else
                    value.directoryRoot

            change (TerminalPanelAction.SetFileSearch(fileSearch, fileSearchDirectory))

            dispatch (
                ClientState.query
                    (RequestOperation.Workspace WorkspaceOperation.Search)
                    "search"
                    [ "path", ClientJson.value fileSearchDirectory
                      "query", ClientJson.value fileSearch ]
                    state
            )

    member this.Render
        (
            state: ClientState,
            ?width: int,
            ?height: int,
            ?unread: bool,
            ?capabilities: TerminalCapabilities,
            ?persistPreferences: bool
        ) : Element =
        let panel = state.panel.Value

        if panel.name <> "diagnostics" then
            toolDetailsCache <- None

        let width = max 1 (defaultArg width 68)
        let fileBrowser = TerminalLayout.isFileBrowser panel.name
        let ellipsis = if (preferences ()).simpleSymbols then "..." else "…"

        let listHeight =
            match panel.name with
            | "sessions" -> max 1 (defaultArg height 18 - 7)
            | "search" -> max 1 (defaultArg height 18 - 4)
            | _ -> max 1 (min 10 (defaultArg height 18 - 4))

        let view = ClientState.conversation state
        let panelState = ClientState.panelModel state

        let fields = panelState.fields
        let fieldDrafts = panelState.fieldDrafts
        let listSelections = panelState.listSelections
        let sessionRows = panelState.sessionRows
        let expandedSessions = panelState.expandedSessions
        let directories = panelState.directories
        let gitStatusEntries = panelState.gitStatusEntries
        let expandedDirectories = panelState.expandedDirectories
        let directoryRoot = panelState.directoryRoot
        let gitStatusCursor = panelState.gitStatusCursor
        let gitDiffText = panelState.gitDiffText
        let gitDiffEnd = panelState.gitDiffEnd
        let gitDiffTotal = panelState.gitDiffTotal
        let contextText = panelState.contextText
        let contextId = panelState.contextId
        let contextSelected = panelState.contextSelected
        let selectedPartIndex = panelState.selectedPartIndex
        let queryText = panelState.queryText
        let sessionQuery = panelState.sessionQuery
        let directoryFilter = panelState.directoryFilter
        let stateFilter = panelState.stateFilter
        let path = panelState.path
        let referenceQuery = panelState.referenceQuery
        let fileSearch = panelState.fileSearch
        let fileSearchDirectory = panelState.fileSearchDirectory
        let fileSearchResult = panelState.fileSearchResult
        let showIgnored = panelState.showIgnored
        let workspaceOptions = panelState.workspaceOptions
        let staged = panelState.staged
        let selectedField = panelState.selectedField
        let lineValue = panelState.lineValue
        let selectedCall = panelState.selectedCall
        let settingsScope = panelState.settingsScope
        let settingsVersion = panelState.settingsVersion
        let previewSource = panelState.previewSource
        let contextCode = panelState.contextCode

        let metricName kind label =
            if label = "" then
                panel.name + ":" + kind
            else
                panel.name + ":" + kind + ":" + label

        let draftKey field =
            let scope =
                if panel.name = "settings" || panel.name = "model" then
                    settingsScope
                elif panel.name = "call" then
                    selectedCall
                else
                    ""

            state.selected, panel.name, scope, field

        let draftFor field =
            let key = draftKey field

            fieldDrafts.TryFind key
            |> Option.defaultWith (fun () ->
                if panel.name = "rename" then
                    ClientState.selectedSession state
                    |> Option.bind _.title
                    |> Option.defaultValue ""
                elif panel.name = "budget" && field = "New total token budget" then
                    ClientState.selectedSession state
                    |> Option.bind _.budget_limit
                    |> Option.map string
                    |> Option.defaultValue ""
                else
                    "")

        let setDraft field value =
            change (TerminalPanelAction.SetDraft(draftKey field, value))

        let fieldName =
            (match panel.name with
             | "settings"
             | "model" -> selectedField
             | "files"
             | "changes" -> path
             | "pause"
             | "resume"
             | "cancel"
             | "end"
             | "compact"
             | "call" -> selectedCall
             | _ -> "")

        let fieldValue = draftFor fieldName

        let liveDraft () =
            (model ()).fieldDrafts.TryFind(draftKey fieldName)
            |> Option.defaultValue fieldValue

        let setFieldValue value = setDraft fieldName value

        let rows = ResizeArray<Element>()
        let palette = actions.palette ()

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let text value = Ui.text (safeDisplay value)

        let button label action =
            Ui.button (safeDisplay label) action
            |> Ui.key (metricName "button" label)
            |> Ui.bind (TerminalKeys.configureControl (preferences ()))

        let buttons values = Ui.flow values

        if
            selectedMetadataMissing
            && List.contains panel.name [ "status"; "goal"; "budget"; "tools" ]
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

        let mutable enterAction: unit -> unit = ignore

        let entry (label: string) (value: string) (changed: string -> unit) =
            let multiline = panel.name = "goal" && label = "Requirements"

            let key = draftKey label

            let editor =
                state.interaction.panelEditors.TryFind key
                |> Option.map (fun existing ->
                    if existing.Text = value then
                        existing
                    else
                        existing.Replace value)
                |> Option.defaultWith (fun () -> TextEditor value)

            let onChange (next: TextEditor) =
                updateInteraction (fun interaction ->
                    { interaction with
                        panelEditors = interaction.panelEditors.Add(key, next) })

                if next.Text <> value then
                    changed next.Text

            Ui.horizontal
                [ (text (label + ": ")).FixedWidth(min (label.Length + 2) (max 1 (width / 3)))
                  Ui.editor
                      { Editor = editor
                        OnChange = onChange
                        Prompt = ""
                        PromptStyle = Style.Default
                        Placeholder = ""
                        Wrap = multiline
                        Multiline = multiline
                        MaximumRows = if multiline then 4 else 1 }
                  |> Ui.key (metricName "entry" label)
                  |> Ui.fixedHeight (if multiline then 4 else 1)
                  |> Ui.bind (fun bindings ->
                      configurePanelEditor editor onChange bindings

                      if not multiline then
                          TerminalKeys.configureEditorAccept (preferences ()) (fun () -> enterAction ()) bindings

                      if panel.name = "reference" then
                          bindings.Bind(KeyPress.Of Key.Down, bindings.Focus.FocusNext)) ]
            |> Ui.fixedHeight (if multiline then 4 else 1)

        let listNamed name (values: (string * string * (unit -> unit)) list) =
            let rows =
                if panel.name = "search" || panel.name = "reference" then
                    listHeight
                else
                    max 1 (min listHeight values.Length)

            if values.IsEmpty then
                (text "No matching items.").FixedHeight(rows)
            else
                let key = metricName "list" (if name = "list" then "" else name)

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
                          Selected = selected
                          OnFocus =
                            fun index ->
                                if index >= 0 && index < values.Length then
                                    let id, _, _ = values[index]
                                    change (TerminalPanelAction.SelectList(key, id))
                          OnActivate =
                            fun index ->
                                if index >= 0 && index < values.Length then
                                    let _, _, activate = values[index]
                                    activate () }
                    |> Ui.key key
                    |> Ui.bind (TerminalKeys.configureControl (preferences ()))

                if fileBrowser then
                    widget.FillHeight()
                else
                    widget.FixedHeight(rows)

        let list values = listNamed "list" values

        let query kind operation data =
            let state = current ()

            if state.selected = actions.target then
                dispatch (ClientState.query kind operation data state)

        let workspace operation data =
            query operation (Request.operationName operation) data

        let str name value = name, ClientJson.value value

        let loadDiff file offset =
            if offset = 0L then
                change (TerminalPanelAction.PrepareGitDiff file)

            workspace
                (RequestOperation.Workspace WorkspaceOperation.GitDiff)
                ([ str "path" file
                   "staged", ClientJson.boolean staged
                   "offset", ClientJson.integer offset ]
                 @ (if offset = 0L then
                        []
                    else
                        [ str "expected_version" (model ()).gitDiffVersion ]))

        let control name data =
            let state = current ()

            if state.selected = actions.target then
                dispatch (ClientState.control name data state)

        let reading = panel.name = "reader"
        let readerActions = panel.name = "reader-actions"
        let inspected = (ClientState.conversation state).reader
        let captured = inspected |> Option.exists (fun reader -> reader.kind = "reference")

        let data =
            (if readerActions then
                 ClientState.readerPanel state |> Option.bind _.data
             else
                 panel.data)
            |> Option.defaultValue ClientJson.empty

        let close () =
            dispatch (
                if reading then ClientAction.CloseReader
                elif panel.name = "settings" then ClientAction.CloseSettings
                else ClientAction.ClosePanel
            )

        let refresh () =
            match panel.name with
            | "files"
            | "reference" when ClientJson.field "hits" data |> Option.isSome -> this.SearchReference()
            | "reference"
            | "files" ->
                let root = if directoryRoot = "" then path else directoryRoot
                change (TerminalPanelAction.PrepareDirectory(root, false))

                workspace
                    (RequestOperation.Workspace WorkspaceOperation.List)
                    [ str "path" root; "show_ignored", ClientJson.boolean showIgnored ]
            | "changes" ->
                change TerminalPanelAction.PrepareGitStatus
                workspace (RequestOperation.Workspace WorkspaceOperation.GitStatus) []
            | _ -> dispatch (ClientAction.OpenPanel panel.name)

        let display title content =
            let key = state.selected + ":" + panel.name

            let reader () =
                let saved =
                    savedReader key
                    |> Option.defaultWith (fun () -> TranscriptState())
                    |> fun value -> value.SetSimpleSymbols((preferences ()).simpleSymbols)

                let changedTitle =
                    saved.Entries |> List.tryHead |> Option.forall (fun entry -> entry.id <> title)

                let next =
                    saved.SetEntries
                        [ { id = title
                            kind =
                              if reading then
                                  TranscriptKind.Source
                              else
                                  TranscriptKind.Message
                            label = if reading then "" else safeDisplay title
                            text = content
                            complete = true
                            state = "complete"
                            target = None
                            expanded = true } ]

                if changedTitle then next.Reveal title else next

            ConversationView.element
                (panel.name + ":display")
                palette
                reader
                (replaceReader key)
                (preferences ()).mouseAutoCopy
                (ClientAction.Copy >> dispatch)
                (fun () -> dispatch (ClientAction.CopySelection key))
                ignore
                ignore
                (fun _ ->
                    let currentReader = reader ()
                    let selectedText = currentReader.SelectedText

                    change (
                        TerminalPanelAction.SetContext(
                            title,
                            (if selectedText <> "" then selectedText else content),
                            selectedText <> ""
                        )
                    )

                    dispatch (ClientAction.OpenPanel(if reading then "reader-actions" else "item")))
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
                          button "Files" (fun () -> dispatch (ClientAction.OpenPanel "files"))
                          button "Changes" (fun () -> dispatch (ClientAction.OpenPanel "changes"))
                      button "Actions" (fun () -> dispatch (ClientAction.OpenPanel "reader-actions"))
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
                            ClientJson.text "comparison" data
                    )
                )
            )
        elif panel.name = "preferences" then
            ()
        else
            let title = panel.name.Substring(0, 1).ToUpperInvariant() + panel.name.Substring(1)

            if fileBrowser then
                rows.Add(
                    Ui.horizontal
                        [ (TerminalTheme.line
                              [ TerminalTheme.strong palette (safeDisplay title)
                                TerminalTheme.secondary palette (safeDisplay (" · " + view.workdir)) ])
                              .FillWidth()
                          button "Back" close ]
                    |> Ui.fixedHeight 1
                )
            else
                rows.Add(
                    buttons
                        [ TerminalTheme.line [ TerminalTheme.strong palette (safeDisplay title) ]
                          button "Back" close ]
                )

            if panel.notice.IsSome || panel.request.IsSome then
                rows.Add(text (panel.notice |> Option.defaultValue ("Loading" + ellipsis)))

        if readerActions then
            rows.Add(
                buttons
                    [ button "Files" (fun () -> dispatch (ClientAction.OpenPanel "files"))
                      button "Changes" (fun () -> dispatch (ClientAction.OpenPanel "changes")) ]
            )

        match panel.name with
        | "preferences" ->
            let draft =
                state.interaction.preferencesDraft
                |> Option.defaultValue state.interaction.preferences

            let editPreferences change =
                updateInteraction (fun current ->
                    let latest = current.preferencesDraft |> Option.defaultValue current.preferences

                    { current with
                        preferencesDraft = Some(change latest) })


            let capabilities = defaultArg capabilities TerminalCapabilities.Unknown

            let previewPalette =
                TerminalTheme.createForPreferences draft capabilities.Output.ColorDepth capabilities.Background

            let keyEditor = panelEditor "$preferences.keys"

            let controls =
                [ button "Back" (fun () -> dispatch ClientAction.ClosePanel)
                  text (state.interaction.preferencesNotice |> Option.defaultValue "")
                  button ("Automatic copy: " + string draft.mouseAutoCopy) (fun () ->
                      editPreferences (fun draft ->
                          { draft with
                              mouseAutoCopy = not draft.mouseAutoCopy }))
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
                        Ui.text (
                            "Optional field order: "
                            + (if draft.statusFields.IsEmpty then
                                   "None"
                               else
                                   String.concat ", " draft.statusFields)
                        )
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
                  button "Discard changes" (fun () ->
                      updateInteraction (fun current -> { current with preferencesDraft = None }))
                  for name in ClientPreferences.statusOptions do
                      Ui.flow
                          [ button
                                (name
                                 + (if List.contains name draft.statusFields then
                                        " · shown"
                                    else
                                        " · hidden"))
                                (fun () ->
                                    editPreferences (fun draft ->
                                        { draft with
                                            statusFields =
                                                if List.contains name draft.statusFields then
                                                    draft.statusFields |> List.filter ((<>) name)
                                                else
                                                    draft.statusFields @ [ name ] }))
                            button "Move first" (fun () ->
                                editPreferences (fun draft ->
                                    { draft with
                                        statusFields = name :: (draft.statusFields |> List.filter ((<>) name)) }))
                            |> Ui.key ("preferences:button:first:" + name) ]
                  Ui.text "Key bindings (comma-separated keys)"
                  Ui.listBox
                      { Items = ClientPreferences.actions |> List.map _.label
                        Selected =
                          ClientPreferences.actions
                          |> List.tryFindIndex (fun action -> action.id = state.interaction.preferenceAction)
                          |> Option.defaultValue 0
                        OnFocus = ignore
                        OnActivate =
                          fun index ->
                              let action = ClientPreferences.actions[index].id

                              updateInteraction (fun interaction ->
                                  { interaction with
                                      preferenceAction = action })

                              let latest = current ()

                              let selected =
                                  latest.interaction.preferencesDraft
                                  |> Option.defaultValue latest.interaction.preferences

                              let text = String.concat ", " (ClientPreferences.bindingsFor selected action)
                              setPanelEditor "$preferences.keys" ((panelEditor "$preferences.keys").Replace text) }
                  |> Ui.key "preferences:list"
                  |> Ui.fixedHeight 5
                  |> Ui.bind (TerminalKeys.configureControl state.interaction.preferences)
                  Ui.text state.interaction.preferenceAction
                  Ui.editor
                      { Editor = keyEditor
                        OnChange = setPanelEditor "$preferences.keys"
                        Prompt = ""
                        PromptStyle = Style.Default
                        Placeholder = ""
                        Wrap = false
                        Multiline = false
                        MaximumRows = 1 }
                  |> Ui.key "preferences:entry:keys"
                  |> Ui.fixedHeight 1
                  |> Ui.bind (configurePanelEditor keyEditor (setPanelEditor "$preferences.keys"))
                  button "Apply keys" (fun () ->
                      let action = (current ()).interaction.preferenceAction

                      if action <> "" then
                          let keys =
                              (panelEditor "$preferences.keys")
                                  .Text.Split(
                                      ',',
                                      StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries
                                  )
                              |> Array.toList

                          editPreferences (fun draft ->
                              { draft with
                                  bindings = draft.bindings.Add(action, keys) }))
                  button "Restore defaults" (fun () -> editPreferences (fun _ -> ClientPreferences.defaults)) ]

            rows.AddRange controls
        | "item"
        | "diagnostics" ->
            let diagnostics = panel.name <> "item"

            if diagnostics then
                rows.Add(text contextId)

            let retained = ClientState.tryItem contextId view
            let wholeItem = retained.IsSome && not contextSelected
            let toolItem = retained |> Option.exists (fun item -> item.kind = "tool")

            retained
            |> Option.filter (fun _ -> diagnostics)
            |> Option.bind _.call
            |> Option.iter (fun callId ->
                rows.Add(button "Inspect Call" (fun () -> dispatch (ClientAction.OpenCall callId))))

            let sourceItem =
                retained
                |> Option.map (fun item ->
                    if item.kind = "tool" then
                        item.call
                        |> Option.bind view.toolDetails.TryFind
                        |> Option.defaultValue []
                        |> List.filter (fun record -> record.kind = "attempt")
                        |> List.sortByDescending (fun record -> record.recordPosition |> Option.defaultValue 0L)
                        |> List.tryHead
                        |> Option.defaultValue item
                    else
                        item)

            let sourceText =
                sourceItem
                |> Option.map (fun item ->
                    let value = item.fullText.TryFind "text" |> Option.defaultValue item.text

                    match item.metadata with
                    | Some metadata when
                        item.kind = "context"
                        && (ClientJson.field "output_offset" metadata |> Option.isSome)
                        && (ClientJson.field "output_length" metadata |> Option.isSome)
                        ->
                        let offset = ClientJson.number "output_offset" metadata
                        let length = ClientJson.number "output_length" metadata

                        if
                            offset >= 0L
                            && length >= 0L
                            && offset <= int64 value.Length
                            && length <= int64 value.Length - offset
                        then
                            value.Substring(int offset, int length)
                        else
                            "Output preview unavailable. Load the retained text to inspect it."
                    | _ -> value)
                |> Option.defaultValue contextText

            let shellSource (item: ClientItem) =
                item.kind = "shell"
                || (item.kind = "context"
                    && (item.metadata
                        |> Option.exists (fun metadata -> ClientJson.field "output_offset" metadata |> Option.isSome)))

            let toolDetails =
                retained
                |> Option.filter (fun item -> item.kind = "tool")
                |> Option.map (fun item ->
                    let target =
                        item.call
                        |> Option.bind state.calls.TryFind
                        |> Option.map _.target
                        |> Option.defaultValue item.label

                    let records =
                        item.call |> Option.bind view.toolDetails.TryFind |> Option.defaultValue []

                    let recordsLoaded = item.call |> Option.exists view.toolDetails.ContainsKey

                    target, item, records, recordsLoaded)

            if diagnostics && toolDetails.IsNone then
                toolDetailsCache <- None

            toolDetails
            |> Option.filter (fun _ -> diagnostics)
            |> Option.iter (fun (target, callItem, sourceRecords, recordsLoaded) ->
                let call = callItem.call |> Option.bind state.calls.TryFind

                let projection, formatted =
                    readableToolDetails target callItem call sourceRecords recordsLoaded

                let records =
                    projection.records |> List.filter (fun record -> record.id <> callItem.id)

                rows.Add(display "Diagnostics" formatted)

                let argumentSource =
                    callItem :: projection.records
                    |> List.tryFind (fun item -> item.arguments.IsSome || item.fullText.ContainsKey "arguments")

                argumentSource
                |> Option.iter (fun source ->
                    rows.Add(
                        buttons
                            [ if source.fullText.TryFind "arguments" |> Option.isNone then
                                  button "Load exact arguments" (fun () ->
                                      dispatch (ClientAction.LoadRecordText(source.id, "arguments")))
                              button "Copy exact arguments" (fun () ->
                                  dispatch (ClientAction.CopyItem(source.id, "arguments"))) ]
                    ))

                for record in records do
                    let outputField = "text"

                    if
                        record.availability = Some "chunked"
                        && record.fullText.TryFind outputField |> Option.isNone
                    then
                        rows.Add(
                            button ("Load exact output · " + record.id) (fun () ->
                                dispatch (ClientAction.LoadRecordText(record.id, outputField)))
                        )

                    if record.availability <> Some "unavailable" then
                        rows.Add(
                            button ("Copy exact output · " + record.id) (fun () ->
                                dispatch (ClientAction.CopyItem(record.id, outputField)))
                        )

                    for index, part in List.indexed record.parts do
                        let kind = part.kind

                        if kind = "text" then
                            let field = sprintf "part:%d" index

                            if record.availability <> Some "unavailable" then
                                rows.Add(
                                    buttons
                                        [ if record.fullText.TryFind field |> Option.isNone then
                                              button
                                                  (sprintf "Load exact part %d · %s" (index + 1) record.id)
                                                  (fun () -> dispatch (ClientAction.LoadRecordText(record.id, field)))
                                          button (sprintf "Copy exact part %d · %s" (index + 1) record.id) (fun () ->
                                              dispatch (ClientAction.CopyItem(record.id, field))) ]
                                )
                        elif (part.digest |> Option.defaultValue "") <> "" then
                            let complete =
                                record.contentSlices.TryFind index |> Option.exists (ClientJson.flag "complete")

                            if not complete then
                                rows.Add(
                                    button (sprintf "Load content part %d · %s" (index + 1) record.id) (fun () ->
                                        dispatch (ClientAction.LoadContentPart(record.id, index)))
                                ))

            if diagnostics && toolDetails.IsNone then
                retained
                |> Option.iter (fun item ->
                    let diagnostic =
                        [ "Record: " + (item.record |> Option.defaultValue item.id)
                          "Kind: " + item.kind
                          "State: " + (if item.state = "" then "unknown" else item.state)
                          "Availability: " + (item.availability |> Option.defaultValue "unspecified")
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

                    rows.Add(display "Diagnostics" diagnostic))

            let selectedText =
                if wholeItem && not toolItem then
                    sourceText
                else
                    contextText

            let chunked =
                sourceItem
                |> Option.exists (fun item ->
                    (item.availability = Some "chunked" || item.availability = Some "provisional")
                    && not (item.fullText.ContainsKey "text"))

            if diagnostics && chunked then
                rows.Add(text "Preview shown. Copy loads the complete retained text.")

                sourceItem
                |> Option.iter (fun item ->
                    rows.Add(
                        button "View full content" (fun () -> dispatch (ClientAction.LoadRecordText(item.id, "text")))
                    ))

            let openDiagnostics () =
                dispatch (ClientAction.OpenPanel "diagnostics")

                retained
                |> Option.bind _.call
                |> Option.iter (fun callId ->
                    let latest = current ()

                    if not ((ClientState.conversation latest).toolDetails.ContainsKey callId) then
                        dispatch (
                            ClientState.query
                                RequestOperation.Recall
                                "detail"
                                [ str "view" "conversation"; str "record" callId ]
                                latest
                        ))

            if diagnostics && toolDetails.IsNone then
                let sourceTitle =
                    match retained with
                    | Some item when item.kind = "user" || item.kind = "assistant" || item.kind = "reply" ->
                        "Retained Markdown"
                    | Some item when shellSource item -> "Literal output"
                    | Some item when item.kind = "tool" -> "Tool output"
                    | _ -> "Retained source"

                rows.Add(
                    buttons
                        [ match sourceItem with
                          | Some item when shellSource item ->
                              button "Copy output" (fun () -> dispatch (ClientAction.CopyItem(item.id, "output")))
                          | Some item when item.kind = "user" || item.kind = "assistant" || item.kind = "reply" ->
                              button "Copy retained Markdown" (fun () ->
                                  dispatch (ClientAction.CopyItem(item.id, "text")))
                          | Some item ->
                              button "Copy source" (fun () -> dispatch (ClientAction.CopyItem(item.id, "text")))
                          | None -> () ]
                )

                let readable =
                    match sourceItem with
                    | Some item when not item.parts.IsEmpty ->
                        ToolPresentation.readableParts (fun _ value -> value) item
                    | _ -> sourceText

                if readable <> "" then
                    rows.Add(display sourceTitle readable)
                elif (retained |> Option.exists (fun item -> item.availability = Some "unavailable")) then
                    rows.Add(text "Retained content is unavailable.")

                sourceItem
                |> Option.iter (fun item ->
                    for index, part in List.indexed item.parts do
                        let field = sprintf "part:%d" index
                        let kind = part.kind

                        let name = if kind = "text" then "Text attachment" else "Attachment"

                        if kind = "text" && (part.digest |> Option.defaultValue "") <> "" then
                            rows.Add(
                                button ("View full content · " + name) (fun () ->
                                    dispatch (ClientAction.LoadRecordText(item.id, field)))
                            )
                        elif kind <> "text" && (part.digest |> Option.defaultValue "") <> "" then
                            let slice = item.contentSlices.TryFind index

                            if not (slice |> Option.exists (ClientJson.flag "complete")) then
                                rows.Add(
                                    button
                                        ((if slice.IsSome then
                                              "More content · "
                                          else
                                              "View attachment · ")
                                         + name)
                                        (fun () -> dispatch (ClientAction.LoadContentPart(item.id, index)))
                                ))

            let links =
                Regex.Matches(
                    selectedText,
                    @"https?://[^\s<>()]+",
                    RegexOptions.IgnoreCase,
                    TimeSpan.FromMilliseconds 50.
                )
                |> Seq.cast<Match>
                |> Seq.map (fun matched -> matched.Value.TrimEnd('.', ',', ';', ':', '!', '?', '"', '\''))
                |> Seq.filter (fun value ->
                    match Uri.TryCreate(value, UriKind.Absolute) with
                    | true, uri ->
                        uri
                        |> Option.ofObj
                        |> Option.exists (fun found ->
                            found.Scheme = Uri.UriSchemeHttp || found.Scheme = Uri.UriSchemeHttps)
                    | _ -> false)
                |> Seq.distinct
                |> Seq.truncate 16
                |> Seq.toList

            let source =
                ItemCaptureSource.fromContext contextId previewSource contextSelected toolItem

            if panel.name = "item" then
                let copy action () =
                    close ()
                    dispatch action

                let copyAction =
                    if contextSelected then
                        ClientAction.Copy contextText
                    else
                        match sourceItem with
                        | Some item when shellSource item -> ClientAction.CopyItem(item.id, "output")
                        | Some item when not toolItem -> ClientAction.CopyItem(item.id, "text")
                        | _ -> ClientAction.Copy contextText

                let actionsList =
                    [ "copy",
                      (if contextSelected then "Copy selection"
                       elif toolItem then "Copy displayed output"
                       else "Copy message"),
                      copy copyAction
                      if not contextSelected then
                          match contextCode with
                          | Some code -> "copy-code", "Copy code", copy (ClientAction.Copy code)
                          | None -> ()
                      "add-selection",
                      "Add to message",
                      (fun () ->
                          if chunked && wholeItem then
                              dispatch (ClientAction.Notice "Open Details to load the full text before attaching it.")
                          elif selectedText <> "" then
                              workspace
                                  (RequestOperation.Workspace WorkspaceOperation.Capture)
                                  [ str "text" selectedText; "source", source ]
                          else
                              dispatch (ClientAction.Notice "Select text before adding a reference."))
                      if not contextSelected then
                          if
                              retained
                              |> Option.exists (fun item -> List.contains item.kind [ "tool"; "reasoning"; "shell" ])
                          then
                              "toggle-details",
                              "Expand or collapse",
                              (fun () ->
                                  close ()
                                  dispatch (ClientAction.ToggleDetails contextId))

                          "details", "Details", openDiagnostics ]

                rows.Add((list actionsList).FixedHeight(actionsList.Length))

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
                                      dispatch (ClientAction.LoadRecordText(contextId, "arguments")))
                                  button "Copy exact arguments" (fun () ->
                                      dispatch (ClientAction.CopyItem(contextId, "arguments"))) ]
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
                            "parts"
                            (item.parts
                             |> List.mapi (fun index part ->
                                 let kind = part.kind
                                 let media = part.media_type |> Option.defaultValue ""
                                 let size = part.byte_length |> Option.defaultValue 0L

                                 let label =
                                     if kind = "text" then
                                         sprintf "%d · text" (index + 1)
                                     else
                                         sprintf "%d · %s · %s · %d bytes" (index + 1) kind media size

                                 string index, label, fun () -> change (TerminalPanelAction.SetPart(Some index)))))
                            .FixedHeight(min 6 (max 2 item.parts.Length))
                    )

                match selectedPartIndex with
                | Some index when index >= 0 && index < item.parts.Length ->
                    let part = item.parts[index]
                    let kind = part.kind
                    let digest = part.digest |> Option.defaultValue ""

                    if kind = "text" then
                        let field = sprintf "part:%d" index

                        rows.Add(
                            buttons
                                [ button "Load exact part text" (fun () ->
                                      dispatch (ClientAction.LoadRecordText(contextId, field)))
                                  button "Copy exact part text" (fun () ->
                                      dispatch (ClientAction.CopyItem(contextId, field))) ]
                        )

                        let content =
                            item.fullText.TryFind field
                            |> Option.defaultValue ((part.text |> Option.defaultValue ""))

                        rows.Add(display (sprintf "Part %d" (index + 1)) content)
                    elif digest <> "" then
                        rows.Add(text ("Retained digest · " + digest))
                        let slice = item.contentSlices.TryFind index

                        if slice |> Option.exists (ClientJson.flag "complete") |> not then
                            rows.Add(
                                button (if slice.IsSome then "More content" else "Load content") (fun () ->
                                    dispatch (ClientAction.LoadContentPart(contextId, index)))
                            )

                        match slice with
                        | Some value ->
                            let start = ClientJson.number "range_start" value
                            let finish = ClientJson.number "range_end" value
                            let total = ClientJson.number "byte_length" value

                            rows.Add(
                                text (
                                    sprintf
                                        "Exact retained bytes %d–%d / %d%s"
                                        start
                                        finish
                                        total
                                        (if ClientJson.flag "complete" value then
                                             " · complete"
                                         else
                                             " · more available")
                                )
                            )

                            let chunk = ClientJson.field "text" value

                            if chunk |> Option.exists (fun element -> element.ValueKind = JsonValueKind.String) then
                                rows.Add(
                                    display
                                        (sprintf "Retained bytes %d–%d" start finish)
                                        (ClientJson.text "text" value)
                                )
                            else
                                rows.Add(
                                    display
                                        (sprintf "Base64 bytes %d–%d" start finish)
                                        (ClientJson.text "base64" value)
                                )
                        | None ->
                            let preview = part.preview |> Option.defaultValue ""

                            if preview <> "" then
                                rows.Add(display "Reference preview" preview)
                    else
                        rows.Add(text "This part has no retained content digest.")
                | _ -> ())

            if diagnostics && not links.IsEmpty then
                rows.Add(
                    (listNamed
                        "links"
                        (links
                         |> List.map (fun url -> url, "Open " + url, fun () -> actions.openLink url)))
                        .FixedHeight(min 3 links.Length)
                )

            let argumentPath =
                retained
                |> Option.bind _.arguments
                |> Option.bind (fun arguments ->
                    try
                        use parsed = JsonDocument.Parse arguments
                        ClientJson.text "path" parsed.RootElement |> Some |> Option.filter ((<>) "")
                    with :? JsonException ->
                        None)

            let fileLinks =
                Regex.Matches(selectedText, @"\[[^\]]+\]\(([^)]+)\)", RegexOptions.None, TimeSpan.FromMilliseconds 50.)
                |> Seq.cast<Match>
                |> Seq.map (fun matched -> matched.Groups[1].Value.Trim('<', '>'))
                |> Seq.append (Option.toList argumentPath)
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
                        "files"
                        (fileLinks
                         |> List.map (fun target ->
                             target, "View current file · " + target, fun () -> actions.openLink target))
                )
        | "notice"
        | "status" ->
            let content =
                if panel.name = "status" then
                    ClientChrome.details state
                else
                    ClientState.noticeDetails state

            rows.Add(
                buttons
                    [ button
                          (if panel.name = "status" then
                               "Copy full status"
                           else
                               "Copy full notice")
                          (fun () -> dispatch (ClientAction.Copy content))
                      if panel.name = "notice" then
                          button "Hide notice" (fun () -> dispatch ClientAction.DismissNotice) ]
            )

            rows.Add(display (if panel.name = "status" then "Status" else "Notice") content)

            if panel.name = "notice" then
                for KeyValue(id, recovered) in state.recoveredDrafts do
                    if recovered.target = state.selected then
                        rows.Add(display "Recovered message" recovered.text)

                        rows.Add(
                            text (
                                sprintf
                                    "Admission: %s · Request: %s · References: %d"
                                    recovered.admission
                                    id
                                    recovered.references.Length
                            )
                        )

                        for reference in recovered.references do
                            rows.Add(text ("Attached: " + reference.label))

                        rows.Add(
                            buttons
                                [ if recovered.admission <> "accepted" then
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
                                rows.Add(text ("Retry admission unavailable: reconnect first. Request: " + id))
                                rows.Add(button "Reconnect" actions.reconnect)
                        | _ -> ()

            if panel.name = "status" then
                rows.Add(
                    buttons
                        [ button "Goal" (fun () -> dispatch (ClientAction.OpenPanel "goal"))
                          button "Budget" (fun () -> dispatch (ClientAction.OpenPanel "budget"))
                          button "Tools and access" (fun () -> dispatch (ClientAction.OpenPanel "tools"))
                          button "Model" (fun () -> dispatch (ClientAction.OpenPanel "model"))
                          button "Compact context" (fun () -> dispatch (ClientAction.OpenPanel "compact"))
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
                            "blocked-calls"
                            (blocked
                             |> List.map (fun callId ->
                                 let target =
                                     state.calls.TryFind callId |> Option.map _.target |> Option.defaultValue "Call"

                                 callId, target + " · " + callId, fun () -> dispatch (ClientAction.OpenCall callId)))
                    )

                ClientState.selectedSession state
                |> Option.bind _.parent
                |> Option.iter (fun parent ->
                    rows.Add(
                        button "Open parent" (fun () ->
                            dispatch (ClientAction.VisitSession(parent, ClientAction.OpenPanel "status")))
                    ))

                if not state.connected then
                    rows.Add(button "Reconnect" actions.reconnect)
        | "help" -> rows.Add(display "Keyboard and commands" (TerminalHelp.content (preferences ())))
        | "rename" ->
            rows.Add(
                text (
                    "Current Session: "
                    + (ClientState.selectedSession state
                       |> Option.map SessionDisplay.snapshot
                       |> Option.defaultValue "New session")
                )
            )

            rows.Add(entry "Title" (liveDraft ()) (fun value -> setFieldValue value))
            enterAction <- (fun () -> dispatch (ClientAction.RenameSession(liveDraft ())))
            rows.Add(button "Rename" enterAction)
        | "sessions" ->
            rows.Add(entry "Search" sessionQuery (fun value -> change (TerminalPanelAction.SetSessionQuery value)))

            rows.Add(
                button
                    (if panelState.attentionOnly then
                         "Attention only: on"
                     else
                         "Attention only: off")
                    (fun () ->
                        change (TerminalPanelAction.SetAttentionOnly(not (model ()).attentionOnly))
                        change (TerminalPanelAction.PrepareSessions false)
                        let latest = model ()
                        dispatch (ClientAction.QuerySessions(ClientState.sessionQuery latest)))
            )

            rows.Add(
                entry "Directory (exact)" directoryFilter (fun value ->
                    change (TerminalPanelAction.SetDirectoryFilter value))
            )

            rows.Add(
                button ("State: " + (if stateFilter = "" then "all" else stateFilter)) (fun () ->
                    let choices = [ ""; "blocked"; "running"; "runnable"; "paused"; "idle"; "ended" ]
                    let index = choices |> List.findIndex ((=) (model ()).stateFilter)
                    change (TerminalPanelAction.SetStateFilter choices[(index + 1) % choices.Length]))
            )

            let fetch (cursor: string option) =
                change (TerminalPanelAction.PrepareSessions(cursor.IsSome))
                let latest = model ()

                dispatch (
                    ClientAction.QuerySessions
                        { ClientState.sessionQuery latest with
                            cursor = cursor }
                )

            enterAction <- (fun () -> fetch None)

            rows.Add(
                buttons
                    [ button "Search" (fun () -> fetch None)
                      button "New session" (fun () -> dispatch (ClientAction.NewSession(Guid.NewGuid().ToString("N")))) ]
            )

            // The retained set records disclosures the user has opened.
            let values =
                SessionListPresentation.rowsWithSymbols
                    (preferences ()).simpleSymbols
                    state
                    (sessionRows |> Map.toList |> List.map snd)
                    expandedSessions
                |> List.map (fun row ->
                    { row with
                        label = safeDisplay row.label })

            let valueIds = values |> List.map _.id |> Set.ofList

            let focusedSessionId =
                panelState.focusedSessionId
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
                |> Option.filter (fun selected -> selected.parent.IsSome && selected.state = "ended")

            let cursor = ClientJson.text "cursor" data

            let selectedDetails =
                focusedSessionId
                |> Option.filter valueIds.Contains
                |> Option.bind (fun id ->
                    sessionRows.TryFind id
                    |> Option.map (fun row ->
                        let snapshot = state.sessions.TryFind id

                        let binding = ClientJson.field "binding" row |> Option.defaultValue ClientJson.empty

                        let title =
                            snapshot
                            |> Option.bind _.title
                            |> Option.defaultValue (SessionDisplay.listed row)

                        let directory =
                            snapshot
                            |> Option.map (fun session -> session.binding.workdir)
                            |> Option.defaultValue (ClientJson.text "workdir" binding)

                        let activity =
                            ClientJson.text "activity" row
                            |> fun value ->
                                if value <> "" then
                                    value
                                else
                                    snapshot
                                    |> Option.map (fun session -> session.state)
                                    |> Option.defaultValue "Activity unavailable"

                        let parent =
                            snapshot
                            |> Option.bind _.parent
                            |> Option.defaultValue (ClientJson.text "parent" row)

                        let parent = if parent = "" then "None (top-level Session)" else parent

                        let preview =
                            snapshot
                            |> Option.map _.preview
                            |> Option.filter (String.IsNullOrWhiteSpace >> not)
                            |> Option.defaultValue (ClientJson.text "preview" row)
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
                                       ClientChrome.abbreviateWithSymbols
                                           (preferences ()).simpleSymbols
                                           columns
                                           preview

                                   [ "Excerpt: " + excerpt ])

                        text (String.concat "\n" details), details.Length))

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

            let rowsArray = List.toArray displayedValues

            let openSession id =
                let latest = current ()
                let model = ClientState.panelModel latest
                let currentFocus = model.focusedSessionId |> Option.orElse focusedSessionId

                if id <> "" && model.sessionRows.ContainsKey id && currentFocus = Some id then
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
                          Selected = focusedIndex
                          OnFocus =
                            fun index ->
                                if index >= 0 && index < rowsArray.Length && rowsArray[index].id <> "" then
                                    change (TerminalPanelAction.SetFocusedSession(Some rowsArray[index].id))
                          OnActivate =
                            fun index ->
                                if index >= 0 && index < rowsArray.Length then
                                    let choice = rowsArray[index]
                                    openSession choice.id }
                    |> Ui.key (metricName "list" "")
                    |> Ui.fixedHeight sessionListHeight
                    |> Ui.bind (TerminalKeys.configureControl (preferences ()))
                    |> Ui.bind (fun bindings ->
                        bindings.Bind(
                            KeyPress.Of Key.Right,
                            (fun () ->
                                let focused =
                                    (ClientState.panelModel (current ())).focusedSessionId
                                    |> Option.orElse focusedSessionId

                                focused |> Option.iter openSession),
                            "open-session"
                        ))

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
                        (fun () -> change (TerminalPanelAction.ToggleExpandedSession selected.id))
                )
            | _ -> ()

            focusedSessionId
            |> Option.iter (fun id ->
                let snapshot = state.sessions.TryFind id
                let listed = sessionRows.TryFind id

                let blocked =
                    snapshot
                    |> Option.bind (fun selected -> selected.blocked_calls |> List.tryHead)
                    |> Option.orElseWith (fun () ->
                        state.calls
                        |> Map.toSeq
                        |> Seq.map snd
                        |> Seq.tryFind (fun call -> call.session = id && call.state = "blocked")
                        |> Option.map _.call)

                let waiting =
                    snapshot
                    |> Option.bind _.goal
                    |> Option.exists (fun goal -> goal.state = "waiting")

                let needsAttention =
                    blocked.IsSome
                    || waiting
                    || (snapshot |> Option.exists (fun selected -> selected.state = "paused"))
                    || (listed |> Option.exists (fun row -> ClientJson.number "priority" row = 0L))

                if needsAttention then
                    rows.Add(
                        button "Open attention reason" (fun () ->
                            let destination =
                                match blocked with
                                | Some call -> ClientAction.OpenCall call
                                | None when waiting -> ClientAction.OpenPanel "goal"
                                | None -> ClientAction.OpenPanel "status"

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
        | "search" ->
            let search cursor =
                query
                    RequestOperation.Recall
                    "search"
                    ([ str "view" "conversation"; str "query" (model ()).queryText ] @ cursor)

            enterAction <- (fun () -> search [])
            rows.Add(entry "Find in conversation" queryText (fun value -> change (TerminalPanelAction.SetQuery value)))
            rows.Add(button "Search" (fun () -> search []))

            rows.Add(
                list (
                    ClientJson.array "entries" data
                    |> List.map (fun result ->
                        ClientJson.text "id" result,
                        ClientJson.text "label" result + " · " + ClientJson.text "text" result,
                        fun () -> actions.revealResult (ClientJson.text "id" result))
                )
            )

            let cursor = ClientJson.text "cursor" data

            if cursor <> "" then
                rows.Add(button "More results" (fun () -> search [ str "cursor" cursor ]))
        | "references" ->
            let references = (ClientState.conversation state).references
            rows.Add(text (sprintf "%d retained reference(s)" references.Length))

            rows.Add(
                (list (
                    references
                    |> List.map (fun reference ->
                        let media = ClientJson.text "media_type" reference.source
                        let size = ClientJson.number "byte_length" reference.source

                        reference.token,
                        sprintf "%s · %s · %d bytes" reference.label media size,
                        fun () -> dispatch (ClientAction.InspectReference reference.token))
                ))
                    .FixedHeight(min 8 (max 2 references.Length))
            )

        | "reader"
        | "reader-actions" when captured ->
            let preview = ClientJson.text "preview" data

            if readerActions then
                rows.Add(
                    text (
                        sprintf
                            "%s · %d bytes"
                            (ClientJson.text "media_type" data)
                            (ClientJson.number "byte_length" data)
                    )
                )

                if preview <> "" then
                    rows.Add(
                        button "Copy" (fun () ->
                            let selected =
                                match savedReader (state.selected + ":reader") with
                                | Some reader when reader.SelectedText <> "" -> reader.SelectedText
                                | _ -> preview

                            dispatch (ClientAction.Copy selected))
                    )

                let token = ClientJson.text "token" data

                if
                    (ClientState.conversation state).references
                    |> List.exists (fun reference -> reference.token = token)
                then
                    rows.Add(
                        button "Remove reference" (fun () ->
                            dispatch (ClientAction.RemoveReference token)
                            dispatch ClientAction.ClosePanel
                            dispatch ClientAction.CloseReader)
                    )
            elif preview <> "" then
                if ClientJson.flag "preview_truncated" data then
                    rows.Add(text "Preview truncated; the retained reference is unchanged.")

                rows.Add(display (inspected |> Option.map _.path |> Option.defaultValue "Reference") preview)
            else
                rows.Add(text "This retained reference has no text preview.")
        | "files"
        | "changes"
        | "reference"
        | "reader"
        | "reader-actions" ->
            if panel.name = "files" || panel.name = "reference" then
                if panel.name = "reference" then
                    rows.Add(
                        entry "Path or name" referenceQuery (fun value ->
                            change (TerminalPanelAction.SetReferenceQuery value))
                    )
                else
                    rows.Add(entry "Path or name" path (fun value -> change (TerminalPanelAction.SetPath value)))

            let candidateSlot = rows.Count

            let directory (name: string) (cursor: (string * JsonElement) list) =
                change (TerminalPanelAction.PrepareDirectory(name, not cursor.IsEmpty))

                workspace
                    (RequestOperation.Workspace WorkspaceOperation.List)
                    ([ str "path" name; "show_ignored", ClientJson.boolean showIgnored ] @ cursor)

            let openDirectory name =
                change (TerminalPanelAction.ExpandDirectory name)
                directory name []

            if not reading && not readerActions then
                enterAction <- (fun () -> this.SearchReference())

                if panel.name = "files" && (ClientJson.field "hits" data |> Option.isSome) then
                    let source =
                        fileSearchResult
                        |> Option.map (fun (query, directory) -> "“" + query + "” in " + directory)
                        |> Option.defaultValue "an earlier search"

                    let stale =
                        fileSearchResult
                        |> Option.exists (fun (query, directory) ->
                            query <> fileSearch || directory <> fileSearchDirectory)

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
                        [ if panel.name = "changes" then
                              button "Files" (fun () -> dispatch (ClientAction.OpenPanel "files"))
                              button "Refresh" refresh
                          else
                              if ClientJson.field "hits" data |> Option.isSome then
                                  button "Files" (fun () ->
                                      openDirectory (if directoryRoot = "" then "." else directoryRoot))

                              if panel.name <> "reference" then
                                  button "Changes" (fun () ->
                                      change (TerminalPanelAction.SetWorkspaceOptions false)
                                      dispatch (ClientAction.OpenPanel "changes"))

                              button (if workspaceOptions then "Hide options" else "Options") (fun () ->
                                  change (TerminalPanelAction.SetWorkspaceOptions(not (model ()).workspaceOptions))) ]
                )

                if workspaceOptions && panel.name <> "changes" then
                    rows.Add(
                        buttons
                            [ button "Refresh" refresh
                              button (if showIgnored then "Hide ignored" else "Show ignored") (fun () ->
                                  change (TerminalPanelAction.SetShowIgnored(not (model ()).showIgnored))
                                  change TerminalPanelAction.ClearDirectories
                                  openDirectory (if directoryRoot = "" then "." else directoryRoot))

                              button "Browse path" (fun () ->
                                  change (TerminalPanelAction.SetDirectoryRoot "")
                                  openDirectory (if panel.name = "reference" then referenceQuery else path))
                              if panel.name = "files" then
                                  button "Create directory" (fun () ->
                                      workspace
                                          (RequestOperation.Workspace WorkspaceOperation.Mkdir)
                                          [ str "path" path ])

                                  button "Use directory" (fun () ->
                                      dispatch (ClientAction.SetBinding(Some path, None, None))) ]
                    )

            let preview = ClientJson.field "text" data
            let diff = ClientJson.field "diff" data

            if preview.IsSome || diff.IsSome then
                let file = ClientJson.text "path" data

                let sourceText =
                    if preview.IsSome then
                        ClientJson.text "text" data
                    else
                        gitDiffText

                let offset = ClientJson.number "range_start" data
                let ending = ClientJson.number "range_end" data
                let total = ClientJson.number "file_byte_length" data
                let comparison = ClientJson.text "comparison" data
                let line = ClientJson.number "line_start" data

                if not reading then
                    rows.Add(
                        text (
                            if diff.IsSome then
                                sprintf
                                    "%s · %s · bytes %d / %d%s"
                                    file
                                    comparison
                                    gitDiffEnd
                                    gitDiffTotal
                                    (if gitDiffEnd < gitDiffTotal then
                                         " · more available"
                                     else
                                         " · complete")
                            else
                                sprintf
                                    "%s · %s · bytes %d–%d / %d%s"
                                    file
                                    (ClientJson.text "media_type" data)
                                    offset
                                    ending
                                    total
                                    (if line > 0L then sprintf " · line %d" line else "")
                        )
                    )

                let source =
                    let baseName, targetName =
                        match comparison with
                        | "HEAD to index" -> "HEAD", "index"
                        | "empty to working tree" -> "empty", "working tree"
                        | _ -> "index", "working tree"

                    ClientJson.objectValue
                        [ str "kind" "diff"
                          str "id" (file + ":" + comparison)
                          str "path" file
                          str "base" baseName
                          str "target" targetName
                          str "version" (ClientJson.text "source_version" data)
                          "range_start", ClientJson.integer 0L
                          "range_end", ClientJson.integer gitDiffEnd ]

                if not reading then
                    rows.Add(
                        buttons
                            [ button "Add to message" (fun () ->
                                  let selection =
                                      match savedReader (state.selected + ":reader") with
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
                                          let baseOffset = if diff.IsSome then 0L else offset

                                          let provenance =
                                              ClientJson.objectValue
                                                  [ str "kind" (if diff.IsSome then "diff" else "text")
                                                    str "id" file
                                                    str "path" file
                                                    str "version" (ClientJson.text "source_version" data)
                                                    str "comparison" comparison
                                                    str "base" (ClientJson.text "base" source)
                                                    str "target" (ClientJson.text "target" source)
                                                    "range_start", ClientJson.integer (baseOffset + byteStart)
                                                    "range_end", ClientJson.integer (baseOffset + byteEnd) ]

                                          [ str "text" captured; "source", provenance ]
                                      | None when diff.IsSome -> [ str "text" sourceText; "source", source ]
                                      | None ->
                                          [ str "path" file
                                            "offset", ClientJson.integer offset
                                            "maximum_bytes", ClientJson.integer (max 1L (ending - offset))
                                            str "expected_version" (ClientJson.text "source_version" data) ]

                                  if sourceText <> "" then
                                      workspace (RequestOperation.Workspace WorkspaceOperation.Capture) fields
                                  else
                                      dispatch (ClientAction.Notice "This preview has no text to attach."))
                              button "Previous" (fun () ->
                                  if preview.IsSome then
                                      workspace
                                          (RequestOperation.Workspace WorkspaceOperation.Preview)
                                          [ str "path" file; "offset", ClientJson.integer (max 0L (offset - 8192L)) ])
                              button "Next" (fun () ->
                                  if preview.IsSome then
                                      workspace
                                          (RequestOperation.Workspace WorkspaceOperation.Preview)
                                          [ str "path" file; "offset", ClientJson.integer ending ]) ]
                    )

                    if diff.IsSome && gitDiffEnd < gitDiffTotal then
                        rows.Add(button "More diff" (fun () -> loadDiff file gitDiffEnd))

                    if preview.IsSome then
                        rows.Add(entry "Go to byte" (liveDraft ()) (fun value -> setFieldValue value))

                        rows.Add(
                            button "Go" (fun () ->
                                match Int32.TryParse(liveDraft ()) with
                                | true, position when position >= 0 ->
                                    workspace
                                        (RequestOperation.Workspace WorkspaceOperation.Preview)
                                        [ str "path" file; "offset", ClientJson.integer (int64 position) ]
                                | _ -> dispatch (ClientAction.Notice "Enter a nonnegative byte offset."))
                        )

                        rows.Add(entry "Go to line" lineValue (fun value -> change (TerminalPanelAction.SetLine value)))

                        rows.Add(
                            button "Go to line" (fun () ->
                                match Int32.TryParse (model ()).lineValue with
                                | true, position when position > 0 ->
                                    workspace
                                        (RequestOperation.Workspace WorkspaceOperation.Preview)
                                        [ str "path" file; "line", ClientJson.integer (int64 position) ]
                                | _ -> dispatch (ClientAction.Notice "Enter a positive line number."))
                        )

                if not readerActions then
                    if sourceText <> "" then
                        rows.Add(display file sourceText)
                    else
                        rows.Add(
                            text
                                "Binary or empty preview; text is unavailable. Open the file in an external editor for full content."
                        )

            let rec tree depth directoryPath =
                if depth > 12 then
                    []
                else
                    match directories.TryFind directoryPath with
                    | None -> []
                    | Some(items, cursor) ->
                        let listed =
                            items
                            |> List.collect (fun item ->
                                let file = ClientJson.text "path" item
                                let isDirectory = ClientJson.flag "directory" item
                                let git = ClientJson.field "git" item |> Option.defaultValue ClientJson.empty

                                let marks =
                                    [ if ClientJson.flag "staged" git then
                                          "S"
                                      if ClientJson.flag "unstaged" git then
                                          "M"
                                      if ClientJson.flag "untracked" git then
                                          "?"
                                      if ClientJson.flag "conflicted" git then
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

                                let label =
                                    prefix
                                    + ClientJson.text "name" item
                                    + (if marks = "" then "" else " [" + marks + "]")

                                let action () =
                                    change (TerminalPanelAction.SetPath file)

                                    if isDirectory then
                                        if (model ()).expandedDirectories.Contains file then
                                            change (TerminalPanelAction.CollapseDirectory file)
                                        else
                                            openDirectory file
                                    elif panel.name = "reference" then
                                        workspace
                                            (RequestOperation.Workspace WorkspaceOperation.Capture)
                                            [ str "path" file ]
                                    else
                                        workspace
                                            (RequestOperation.Workspace WorkspaceOperation.Preview)
                                            [ str "path" file ]

                                (file, label, action)
                                :: (if isDirectory && expandedDirectories.Contains file then
                                        tree (depth + 1) file
                                    else
                                        []))

                        listed
                        @ (if cursor = "" then
                               []
                           else
                               [ "more:" + directoryPath,
                                 String.replicate depth "  " + "More in " + directoryPath,
                                 fun () -> directory directoryPath [ str "cursor" cursor ] ])

            if not reading && not readerActions then
                let values =
                    if panel.name = "changes" then
                        gitStatusEntries
                        |> Map.toList
                        |> List.map snd
                        |> List.sortBy (ClientJson.text "path")
                        |> List.map (fun item ->
                            let file = ClientJson.text "path" item

                            file,
                            ClientJson.text "index" item + ClientJson.text "worktree" item + " " + file,
                            fun () ->
                                change (TerminalPanelAction.SetPath file)
                                loadDiff file 0L)
                    elif ClientJson.field "hits" data |> Option.isSome then
                        ClientJson.array "hits" data
                        |> List.map (fun item ->
                            let file = ClientJson.text "path" item

                            (String.concat
                                "\u0000"
                                [ file
                                  ClientJson.text "kind" item
                                  string (ClientJson.number "line" item)
                                  string (ClientJson.number "column" item) ]),
                            file + " " + ClientJson.text "preview" item,
                            fun () ->
                                change (TerminalPanelAction.SetPath file)

                                if panel.name = "reference" then
                                    workspace
                                        (RequestOperation.Workspace WorkspaceOperation.Capture)
                                        [ str "path" file ]
                                else
                                    workspace
                                        (RequestOperation.Workspace WorkspaceOperation.Preview)
                                        [ str "path" file ])
                    elif directoryRoot = "" then
                        []
                    else
                        tree 0 directoryRoot

                if panel.name = "changes" then
                    rows.Add(
                        button
                            (if staged then
                                 "Diff: HEAD → index"
                             else
                                 "Diff: index → working tree")
                            (fun () -> change (TerminalPanelAction.SetStaged(not (model ()).staged)))
                    )

                if fileBrowser then
                    rows.Add(list values)
                elif panel.name = "reference" then
                    rows.Insert(candidateSlot, list values)
                elif not values.IsEmpty then
                    rows.Add(list values)

                if panel.name = "changes" then
                    if gitStatusCursor <> "" then
                        rows.Add(
                            button "More changes" (fun () ->
                                change TerminalPanelAction.PrepareGitStatusPage

                                workspace
                                    (RequestOperation.Workspace WorkspaceOperation.GitStatus)
                                    [ str "cursor" gitStatusCursor ])
                        )

                let continuation = ClientJson.text "continuation" data

                if continuation <> "" then
                    rows.Add(
                        button "More matches" (fun () ->
                            workspace
                                (RequestOperation.Workspace WorkspaceOperation.Search)
                                [ str "path" fileSearchDirectory
                                  str "query" fileSearch
                                  str "continuation" continuation ])
                    )
        | "model" ->
            let currentModel =
                view.model
                |> Option.defaultValue (
                    ClientJson.field "effective" data
                    |> Option.map (ClientJson.text "model")
                    |> Option.defaultValue ""
                )

            let currentEffort = view.effort |> Option.defaultValue ""
            let saved = ClientJson.field "saved" data |> Option.defaultValue ClientJson.empty

            let candidate name fallback =
                fieldDrafts.TryFind(state.selected, "model", "Session", name)
                |> Option.defaultValue fallback

            let chosenModel = candidate "Model" currentModel
            let chosenEffort = candidate "Reasoning effort" currentEffort

            let choices name =
                ClientJson.array name data
                |> List.choose (fun item ->
                    if item.ValueKind = JsonValueKind.String then
                        item.GetString() |> Option.ofObj
                    else
                        None)

            let apply () =
                let latest = current ()
                let current = ClientState.conversation latest
                let modelName = candidate "Model" (current.model |> Option.defaultValue "")
                let effort = candidate "Reasoning effort" (current.effort |> Option.defaultValue "")
                let modelChanged = current.model <> Some modelName
                let effortChanged = current.effort <> (if effort = "" then None else Some effort)

                if String.IsNullOrWhiteSpace modelName then
                    dispatch (ClientAction.Notice "Choose a model before applying it.")
                elif not modelChanged && not effortChanged then
                    dispatch (ClientAction.Notice "This model and reasoning effort are already in use.")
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
                    let fields =
                        [ if modelChanged then
                              "model", ClientJson.value modelName
                          if effortChanged then
                              "reasoning_effort",
                              (if effort = "" then
                                   JsonSerializer.SerializeToElement null
                               else
                                   ClientJson.value effort) ]

                    dispatch (ClientState.control (RequestOperation.Control ControlOperation.Bind) fields latest)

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

            rows.Add(text ("Saved default: " + ClientJson.text "model" saved))
            rows.Add(text ("Candidate: " + (if chosenModel = "" then "none" else chosenModel)))
            rows.Add(entry "Model" chosenModel (fun value -> setDraft "Model" value))

            rows.Add(
                listNamed
                    "model-choices"
                    (choices "model_choices"
                     |> List.map (fun name -> name, name, fun () -> setDraft "Model" name))
            )

            rows.Add(entry "Reasoning effort" chosenEffort (fun value -> setDraft "Reasoning effort" value))

            rows.Add(
                listNamed
                    "reasoning-choices"
                    (("", "Default reasoning", fun () -> setDraft "Reasoning effort" "")
                     :: (choices "reasoning_choices"
                         |> List.map (fun name -> name, name, fun () -> setDraft "Reasoning effort" name)))
            )

            rows.Add(text "The backend checks model and reasoning choices when applied.")
            enterAction <- apply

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
        | "settings" ->
            rows.Add(
                buttons
                    [ button "Current Session" (fun () -> change (TerminalPanelAction.SetSettingsScope "Session"))
                      button "New Session defaults" (fun () -> change (TerminalPanelAction.SetSettingsScope "Defaults"))
                      button "Tools and access" (fun () -> dispatch (ClientAction.OpenPanel "tools"))
                      button "Interface" (fun () -> dispatch (ClientAction.OpenPanel "preferences")) ]
            )

            rows.Add(
                text (
                    if settingsScope = "Defaults" then
                        "Saved defaults; backend restart required. Running Sessions are unchanged."
                    else
                        "Current Session. Changes are refused while a model request is running."
                )
            )

            if ClientJson.flag "restart_required" data then
                rows.Add(text "Saved and effective configuration differ. Restart the backend when its work permits.")

            if selectedField <> "" then
                rows.Add(entry selectedField (liveDraft ()) (fun value -> setFieldValue value))

                rows.Add(
                    button "Apply" (fun () ->
                        if settingsScope = "Session" then
                            match selectedField with
                            | "model" -> dispatch (ClientAction.SetBinding(None, Some(liveDraft ()), None))
                            | "workdir" -> dispatch (ClientAction.SetBinding(Some(liveDraft ()), None, None))
                            | "reasoning_effort" when (liveDraft ()) = "" -> dispatch ClientAction.ClearEffort
                            | "reasoning_effort" -> dispatch (ClientAction.SetBinding(None, None, Some(liveDraft ())))
                            | _ ->
                                control
                                    (RequestOperation.Control ControlOperation.Bind)
                                    [ selectedField,
                                      JsonSerializer.SerializeToElement(
                                          (liveDraft ()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                      ) ]
                        else
                            let value =
                                if (liveDraft ()) = "" then
                                    JsonSerializer.SerializeToElement null
                                elif selectedField = "context_window" || selectedField = "max_tokens" then
                                    match Int64.TryParse(liveDraft ()) with
                                    | true, n -> ClientJson.integer n
                                    | _ -> ClientJson.value (liveDraft ())
                                elif selectedField = "local.enabled" then
                                    ClientJson.boolean ((liveDraft ()) = "true")
                                else
                                    ClientJson.value (liveDraft ())

                            query
                                (RequestOperation.Settings SettingsOperation.SetDefaults)
                                "set_defaults"
                                [ "values", ClientJson.objectValue [ selectedField, value ]
                                  str "expected_version" settingsVersion ])
                )

            let saved = ClientJson.field "saved" data |> Option.defaultValue ClientJson.empty
            let local = ClientJson.field "local" data |> Option.defaultValue ClientJson.empty

            let choices name =
                ClientJson.array name data
                |> List.choose (fun item ->
                    if item.ValueKind = JsonValueKind.String then
                        item.GetString() |> Option.ofObj
                    else
                        None)

            if selectedField = "model" then
                rows.Add(text "Model choices (or enter a model name):")

                rows.Add(
                    listNamed
                        "model-choices"
                        (choices "model_choices"
                         |> List.map (fun name -> name, name, fun () -> setFieldValue name))
                )

            if selectedField = "reasoning_effort" then
                rows.Add(text "Reasoning choices (or enter a value):")

                rows.Add(
                    listNamed
                        "reasoning-choices"
                        (("", "clear", fun () -> setFieldValue "")
                         :: (choices "reasoning_choices"
                             |> List.map (fun name -> name, name, fun () -> setFieldValue name)))
                )

            let current = ClientState.selectedSession state

            let settingFields =
                if settingsScope = "Defaults" then
                    [ "kind"
                      "model"
                      "reasoning_effort"
                      "key_env"
                      "auth_file"
                      "base_url"
                      "context_window"
                      "max_tokens"
                      "local.enabled"
                      "local.root" ]
                    |> List.map (fun name ->
                        let source, actual =
                            match name with
                            | "local.enabled" -> local, "saved_enabled"
                            | "local.root" -> local, "saved_root"
                            | _ -> saved, name

                        let value =
                            ClientJson.field actual source
                            |> Option.map (fun v ->
                                if v.ValueKind = JsonValueKind.String then
                                    v.GetString() |> Option.ofObj |> Option.defaultValue ""
                                else
                                    v.GetRawText())
                            |> Option.defaultValue ""

                        name, value)
                else
                    [ "model", defaultArg view.model ""
                      "reasoning_effort", defaultArg view.effort ""
                      "workdir", view.workdir
                      "tools",
                      current
                      |> Option.map (fun s -> String.concat "\n" s.binding.tools)
                      |> Option.defaultValue ""
                      "read_scope",
                      current
                      |> Option.map (fun s -> String.concat "\n" s.binding.read_scope)
                      |> Option.defaultValue ""
                      "write_scope",
                      current
                      |> Option.map (fun s -> String.concat "\n" s.binding.write_scope)
                      |> Option.defaultValue "" ]

            rows.Add(
                listNamed
                    "settings-fields"
                    (settingFields
                     |> List.map (fun (name, value) ->
                         name,
                         name + " · " + value.Replace("\n", ", "),
                         fun () ->
                             change (
                                 TerminalPanelAction.SetSelectedField(
                                     (state.selected, panel.name, settingsScope, name),
                                     name,
                                     value
                                 )
                             )))
            )

            rows.Add(button "Connection setup" (fun () -> dispatch (ClientAction.OpenPanel "setup")))
        | "setup" ->
            let settingsVersion =
                if settingsVersion = "" then
                    state.configuration
                    |> Option.map (ClientJson.text "version")
                    |> Option.defaultValue ""
                else
                    settingsVersion

            let saved =
                state.configuration
                |> Option.bind (ClientJson.field "saved")
                |> Option.defaultValue ClientJson.empty

            for name in [ "kind"; "model"; "key_env"; "auth_file"; "base_url" ] do
                let value = fields.TryFind name |> Option.defaultValue (ClientJson.text name saved)

                rows.Add(entry name value (fun value -> change (TerminalPanelAction.SetSetupField(name, value))))

            rows.Add(
                buttons (
                    [ "stub"
                      "openai-responses"
                      "openai-chat"
                      "openai-chatgpt"
                      "openai-chatgpt-lite"
                      "anthropic" ]
                    |> List.map (fun kind ->
                        button kind (fun () -> change (TerminalPanelAction.SetSetupField("kind", kind))))
                )
            )

            let choices =
                state.configuration
                |> Option.map (ClientJson.array "model_choices")
                |> Option.defaultValue []

            rows.Add(
                list (
                    choices
                    |> List.choose (fun item ->
                        if item.ValueKind = JsonValueKind.String then
                            item.GetString()
                            |> Option.ofObj
                            |> Option.map (fun name ->
                                name, name, fun () -> change (TerminalPanelAction.SetSetupField("model", name)))
                        else
                            None)
                )
            )

            rows.Add(text "Enter environment variable names or authentication file paths. Never paste a secret here.")

            rows.Add(
                button "Save defaults" (fun () ->
                    let values =
                        [ "kind"; "model"; "key_env"; "auth_file"; "base_url" ]
                        |> List.choose (fun name ->
                            let value =
                                (model ()).fields.TryFind name
                                |> Option.defaultValue (ClientJson.text name saved)

                            if value = "" then
                                None
                            else
                                Some(name, ClientJson.value value))

                    query
                        (RequestOperation.Settings SettingsOperation.SetDefaults)
                        "set_defaults"
                        [ "values", ClientJson.objectValue values
                          str "expected_version" settingsVersion ])
            )
        | "pause"
        | "resume"
        | "cancel"
        | "close"
        | "compact" ->
            rows.Add(text (sprintf "%s · %s" panel.name state.selected))
            rows.Add(text "This applies to the selected Session. Parent controls may also affect its descendants.")

            let operation =
                match panel.name with
                | "pause" -> (RequestOperation.Control ControlOperation.Pause)
                | "resume" -> (RequestOperation.Control ControlOperation.Resume)
                | "cancel" -> (RequestOperation.Control ControlOperation.Cancel)
                | "close" -> (RequestOperation.Control ControlOperation.Close)
                | "compact" -> (RequestOperation.Control ControlOperation.Compact)
                | _ -> invalidOp "Unexpected control panel."

            rows.Add(button "Apply" (fun () -> control operation []))
        | "call" ->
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
                | Some current -> current.state = "blocked"
                | None -> blockedBySession

            let facts =
                [ "Call: " + selectedCall
                  "Target: " + (call |> Option.map _.target |> Option.defaultValue "Unavailable")
                  "State: "
                  + (call
                     |> Option.map _.state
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
                |> List.map (fun item -> item.label + " · " + item.state + "\n" + item.text)

            rows.Add(display "Call" (String.concat "\n" (facts @ retainedText)))

            if call.IsNone && retained.IsEmpty then
                rows.Add(text "Loading retained Call details, or the source is unavailable.")

            if blocked then
                let evidence () =
                    (model ()).fieldDrafts.TryFind(state.selected, "call", selectedCall, "Resolution evidence")
                    |> Option.defaultValue ""

                rows.Add(
                    text "Resolve this Call using evidence or returned content. Another client may resolve it first."
                )

                rows.Add(entry "Resolution evidence" (draftFor "Resolution evidence") (setDraft "Resolution evidence"))

                let resolve resolution =
                    let latest = current ()

                    let stillBlocked =
                        match latest.calls.TryFind selectedCall with
                        | Some currentCall -> currentCall.state = "blocked"
                        | None ->
                            ClientState.selectedSession latest
                            |> Option.exists (fun selected -> List.contains selectedCall selected.blocked_calls)

                    if not stillBlocked then
                        dispatch (ClientAction.Notice "This Call is no longer blocked. Review its current state.")
                    elif String.IsNullOrWhiteSpace(evidence ()) then
                        dispatch (ClientAction.Notice "Enter evidence or returned content before resolving the Call.")
                    else
                        dispatch (
                            ClientAction.CreateRequest(
                                (RequestOperation.Control ControlOperation.Resolve),
                                "resolve",
                                [ str "call" selectedCall
                                  str "resolution" resolution
                                  str "text" (evidence ()) ]
                            )
                        )

                rows.Add(
                    buttons
                        [ button "Retry" (fun () -> resolve "retry")
                          button "Return result" (fun () -> resolve "returned")
                          button "Mark failed" (fun () -> resolve "failed") ]
                )
        | "goal" ->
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
                          "State: " + goal.state
                          "Reason: " + (if goal.reason = "" then "Unavailable" else goal.reason)
                          "Required checks: "
                          + (if goal.requirements.IsEmpty then
                                 "None"
                             else
                                 String.concat "; " goal.requirements)
                          "Deadline: " + (goal.deadline |> Option.defaultValue "None")
                          "Evidence: "
                          + (if goal.evidence.IsEmpty then
                                 "None"
                             else
                                 String.concat ", " goal.evidence)
                          "Waiting for: "
                          + (if goal.waiting_for.IsEmpty then
                                 "None"
                             else
                                 String.concat ", " goal.waiting_for) ]

            rows.Add(display "Goal" content)

            goal
            |> Option.iter (fun currentGoal ->
                if not currentGoal.evidence.IsEmpty then
                    rows.Add(text "Evidence sources")

                    for source in currentGoal.evidence do
                        rows.Add(
                            button ("Open evidence · " + source) (fun () ->
                                dispatch (ClientAction.OpenEvidence source))
                        )

                if not currentGoal.waiting_for.IsEmpty then
                    rows.Add(text "Waiting references")

                    for source in currentGoal.waiting_for do
                        rows.Add(
                            button ("Open waiting source · " + source) (fun () ->
                                dispatch (ClientAction.OpenEvidence source))
                        ))

            let editable =
                snapshot
                |> Option.exists (fun selected -> selected.parent.IsNone && selected.state <> "ended")

            if editable then
                if panelState.goalEdit.isEditing then
                    let liveRevision = goal |> Option.map _.revision

                    if panelState.goalEdit.NeedsReview liveRevision then
                        rows.Add(
                            text
                                "The recorded goal changed while this draft was open. Review the current definition above before applying your draft."
                        )

                    rows.Add(entry "Objective" (draftFor "Objective") (setDraft "Objective"))
                    rows.Add(text "Requirements: one check per line. Enter inserts a line; use Apply to submit.")
                    rows.Add(entry "Requirements" (draftFor "Requirements") (setDraft "Requirements"))
                    rows.Add(entry "Deadline" (draftFor "Deadline") (setDraft "Deadline"))

                    rows.Add(
                        text
                            "Deadline accepts an ISO 8601 date and time with a time zone. The full definition is submitted together."
                    )

                    if panelState.goalEdit.baseRevision <> liveRevision then
                        rows.Add(button "Review current definition" (fun () -> dispatch ClientAction.ReviewGoalEdit))
                    else
                        rows.Add(button "Apply goal" (fun () -> dispatch ClientAction.ApplyGoalEdit))

                    rows.Add(button "Keep current goal" (fun () -> change (TerminalPanelAction.CancelGoalEdit)))
                else
                    rows.Add(
                        button (if goal.IsSome then "Edit goal" else "Set goal") (fun () ->
                            dispatch ClientAction.BeginGoalEdit)
                    )

                if goal.IsSome then
                    rows.Add(text "Clear goal stops automatic continuation; it does not cancel admitted actions.")

                    rows.Add(
                        button "Clear goal" (fun () ->
                            control
                                (RequestOperation.Control ControlOperation.Goal)
                                [ "clear", ClientJson.boolean true
                                  "expected_revision", JsonSerializer.SerializeToElement goal.Value.revision ])
                    )

                    rows.Add(text "Stop work cancels this Session and its descendants; effects may be uncertain.")
                    rows.Add(button "Stop work" (fun () -> dispatch (ClientAction.OpenPanel "cancel")))
            elif snapshot |> Option.exists (fun selected -> selected.parent.IsSome) then
                rows.Add(
                    text
                        "This child goal is part of its parent assignment. Change the assignment from the parent Session."
                )
        | "budget" ->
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
                            dispatch (ClientAction.VisitSession(owner, ClientAction.OpenPanel "budget")))
                    )
                elif metadataKnown && selected.state <> "ended" then
                    rows.Add(
                        text
                            "Enter a new total token budget. It must be nonnegative and can only increase; the backend checks the current limit."
                    )

                    rows.Add(
                        entry
                            "New total token budget"
                            (draftFor "New total token budget")
                            (setDraft "New total token budget")
                    )

                    let pending =
                        state.pending
                        |> Map.exists (fun _ request -> request.target = state.selected && request.operation = "budget")

                    if pending then
                        rows.Add(text "Budget change pending; the balance above is the last recorded value.")

                    rows.Add(
                        button "Apply new total" (fun () ->
                            let proposed =
                                (model ()).fieldDrafts.TryFind(state.selected, "budget", "", "New total token budget")
                                |> Option.defaultValue (draftFor "New total token budget")

                            match Int64.TryParse proposed with
                            | true, value when value >= 0L ->
                                control
                                    (RequestOperation.Control ControlOperation.Budget)
                                    [ "tokens", ClientJson.integer value ]
                            | _ -> dispatch (ClientAction.Notice "Enter a nonnegative integer total token budget."))
                    )
        | "tools" ->
            let snapshot = ClientState.selectedSession state
            let inspection = state.capabilities.TryFind state.selected

            let binding = snapshot |> Option.map (fun selected -> selected.binding)

            rows.Add(
                display
                    "Tools and access"
                    (match binding with
                     | Some current ->
                         String.concat
                             "\n"
                             [ "Session: " + snapshot.Value.session
                               "Working directory: " + current.workdir
                               "Read scope: "
                               + (if current.read_scope.IsEmpty then
                                      "None"
                                  else
                                      String.concat ", " current.read_scope)
                               "Write scope: "
                               + (if current.write_scope.IsEmpty then
                                      "None"
                                  else
                                      String.concat ", " current.write_scope)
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
                    change (TerminalPanelAction.SetSettingsScope "Session")
                    dispatch ClientAction.OpenSettings)
            )

            let search = draftFor "Search capabilities"
            enterAction <- (fun () -> dispatch (ClientAction.RefreshCapabilities(draftFor "Search capabilities", None)))
            rows.Add(entry "Search capabilities" search (setDraft "Search capabilities"))
            rows.Add(button "Search" enterAction)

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

                rows.Add(text ("Inspection: " + capabilities.status))
                capabilities.notice |> Option.iter (fun notice -> rows.Add(text notice))

                let entries =
                    capabilities.entries
                    |> List.sortBy (fun item -> ClientJson.text "kind" item, ClientJson.text "name" item)

                if capabilities.status = "ready" && entries.IsEmpty then
                    rows.Add(text "No capabilities match this search.")

                let label entry =
                    let kind = ClientJson.text "kind" entry

                    let selected =
                        match ClientJson.field "selected" entry with
                        | Some value when value.ValueKind = JsonValueKind.True -> "selected"
                        | Some value when value.ValueKind = JsonValueKind.False -> "not selected"
                        | _ -> "selection unavailable"

                    let state =
                        match ClientJson.field "available" entry with
                        | Some value when value.ValueKind = JsonValueKind.True -> "available"
                        | Some value when value.ValueKind = JsonValueKind.False -> "unavailable"
                        | _ ->
                            let activation = ClientJson.text "activation" entry
                            if activation = "" then "state unavailable" else activation

                    kind + " · " + ClientJson.text "name" entry + " · " + selected + " · " + state

                rows.Add(
                    listNamed
                        "capabilities"
                        (entries |> List.map (fun item -> ClientJson.text "id" item, label item, ignore))
                )

                let selectedId = listSelections.TryFind(metricName "list" "capabilities")

                selectedId
                |> Option.bind (fun id -> entries |> List.tryFind (fun item -> ClientJson.text "id" item = id))
                |> Option.iter (fun item ->
                    let optional name =
                        let value = ClientJson.text name item
                        if value = "" then "Unavailable" else value

                    rows.Add(
                        text (
                            String.concat
                                "\n"
                                [ "Description: " + optional "description"
                                  "Source: " + optional "source"
                                  "Contract key: " + optional "contract_key"
                                  "Activation: " + optional "activation"
                                  "Reason: " + optional "reason"
                                  if ClientJson.flag "shortened" item then
                                      "Description shortened by the backend." ]
                        )
                    ))

                capabilities.cursor
                |> Option.iter (fun cursor ->
                    rows.Add(
                        button "More capabilities" (fun () ->
                            dispatch (ClientAction.RefreshCapabilities(capabilities.query, Some cursor)))
                    ))
        | _ -> rows.Add(text "Type / in the message editor to find actions.")

        let content =
            Ui.vertical (List.ofSeq rows)
            |> Ui.fillWidth
            |> Ui.bind (TerminalKeys.configureNavigation (preferences ()))

        if panel.name = "sessions" || panel.name = "item" || panel.name = "diagnostics" then
            content |> Ui.scroll |> Ui.key (metricName "scroll" "content")
        else
            content
