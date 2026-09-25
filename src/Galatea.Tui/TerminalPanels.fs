namespace Galatea.Tui

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Hex1b
open Hex1b.Documents
open Hex1b.Events
open Hex1b.Input
open Hex1b.Widgets
open Galatea.Protocol

/// Panel drafts are client editing state; accepted execution facts remain in ClientState.
type TerminalPanelActions =
    { dispatch: ClientAction -> unit
      append: string -> string -> unit
      edit: string -> unit
      configureEditor: EditorState -> InputBindingsBuilder -> unit
      preferences: unit -> ClientPreferences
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
        + " hides suggestions and keeps the text. Actions also include the selected message and open file; readers have an Actions button. /new, /sessions, /search, /model, /copy, /settings, /help, /quit.\n\n"
        + "Conversation selection: "
        + configured "conversation.select"
        + " starts or finishes; "
        + configured "conversation.clear-selection"
        + " clears. Reading controls (fixed): arrows move the reader; PageUp/Down scroll; Ctrl+Home/End move to the ends; Shift+arrows extend selection. In the composer, Up/Down browse inputs from this Session and mode when empty or already browsing, and otherwise move through multiline text.\n\n"
        + "Type ! at the start to enter Shell mode. Commands run locally; sharing records the observed result without waking the agent. Run in terminal supports interactive programs. @ finds files to attach. Pasting never executes commands.\n\n"
        + "Effective key bindings\n"
        + shortcuts

module SessionListPresentation =
    let rows (state: ClientState) (loaded: JsonElement list) (collapsed: Set<string>) =
        let liveEntry item =
            let id = ClientJson.text "session" item

            match state.sessions |> Map.tryFind id with
            | None -> item
            | Some snapshot ->
                let active =
                    state.calls
                    |> Map.toSeq
                    |> Seq.map snd
                    |> Seq.filter (fun call -> call.session = id && (call.state = "blocked" || call.state = "running"))
                    |> Seq.sortBy (fun call -> (if call.state = "blocked" then 0 else 1), -call.sequence)
                    |> Seq.tryHead

                let priority, activity =
                    match active with
                    | _ when snapshot.state = "ended" -> 2L, "Ended"
                    | Some call when call.state = "blocked" -> 0L, "Needs resolution: " + call.target
                    | _ when snapshot.state = "blocked" -> 0L, "Needs resolution"
                    | _ when snapshot.state = "paused" -> 0L, "Paused"
                    | Some call -> 1L, "Running " + call.target
                    | _ when snapshot.state = "running" -> 1L, "Running model request"
                    | _ when snapshot.state = "runnable" -> 1L, "Ready to respond"
                    | _ -> 2L, "Idle"

                let lastActivity =
                    let calls =
                        state.calls
                        |> Map.toSeq
                        |> Seq.map snd
                        |> Seq.filter (fun call -> call.session = id)
                        |> Seq.map _.sequence

                    let items =
                        state.conversations
                        |> Map.toSeq
                        |> Seq.map snd
                        |> Seq.filter (fun conversation -> conversation.session = Some id)
                        |> Seq.collect (fun conversation ->
                            conversation.items |> Map.toSeq |> Seq.map (fun (_, item) -> item.sequence))

                    Seq.append calls items |> Seq.fold max (ClientJson.number "last_activity" item)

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

        let entries = loaded |> List.map liveEntry

        let order item =
            ClientJson.number "priority" item, -(ClientJson.number "last_activity" item), ClientJson.text "session" item

        let known = entries |> List.map (ClientJson.text "session") |> Set.ofList

        let rec family item =
            item
            :: (entries
                |> List.filter (fun child -> ClientJson.text "parent" child = ClientJson.text "session" item)
                |> List.collect family)

        let groupOrder item =
            let members = family item

            (members |> List.map (ClientJson.number "priority") |> List.min),
            -(members |> List.map (ClientJson.number "last_activity") |> List.max),
            ClientJson.text "session" item

        let rec visibleChildren parent =
            entries
            |> List.filter (fun item -> ClientJson.text "parent" item = parent)
            |> List.sortBy order
            |> List.collect (fun item ->
                let id = ClientJson.text "session" item

                if Set.contains id collapsed then
                    [ item ]
                else
                    item :: visibleChildren id)

        entries
        |> List.filter (fun item ->
            let parent = ClientJson.text "parent" item
            parent = "" || not (Set.contains parent known))
        |> List.sortBy groupOrder
        |> List.collect (fun item ->
            let id = ClientJson.text "session" item

            if Set.contains id collapsed then
                [ item ]
            else
                item :: visibleChildren id)
        |> List.map (fun item ->
            let id = ClientJson.text "session" item
            let parent = ClientJson.text "parent" item

            let binding =
                ClientJson.field "binding" item |> Option.defaultValue ClientJson.empty

            let childCount =
                entries
                |> List.filter (fun candidate -> ClientJson.text "parent" candidate = id)
                |> List.length

            let prefix =
                if parent <> "" then
                    if childCount > 0 then
                        if Set.contains id collapsed then "  ↳ ▸ " else "  ↳ ▾ "
                    else
                        "  ↳ "
                elif childCount > 0 then
                    if Set.contains id collapsed then "▸ " else "▾ "
                else
                    "  "

            { id = id
              label =
                prefix
                + SessionDisplay.listed item
                + " · "
                + ClientJson.text "activity" item
                + " · "
                + ClientJson.text "workdir" binding
              hasChildren = childCount > 0 })

type TerminalPanels(actions: TerminalPanelActions) =
    let dispatch = actions.dispatch
    let append = actions.append
    let edit = actions.edit
    let configureEditor = actions.configureEditor
    let preferences = actions.preferences
    let fields = Dictionary<string, string>()
    let editors = Dictionary<string * string * string * string, EditorState>()
    let synchronizing = HashSet<string * string * string * string>()
    let previews = Dictionary<string, TranscriptState>()
    let sessionRows = Dictionary<string, JsonElement>()
    let collapsedSessions = HashSet<string>()
    let directories = Dictionary<string, JsonElement list * string>()
    let gitStatusEntries = Dictionary<string, JsonElement>()
    let expandedDirectories = HashSet<string>()
    let mutable directoryRoot = ""
    let mutable workspaceOwner = ""
    let mutable directoryRequestPath = ""
    let mutable directoryAppend = false
    let mutable lastPanelResponse = ""
    let mutable sessionAppendPage = false
    let mutable focusedSessionId: string option = None
    let mutable gitStatusResponse = ""
    let mutable gitStatusCursor = ""
    let mutable gitDiffResponse = ""
    let mutable gitDiffPath = ""
    let mutable gitDiffVersion = ""
    let mutable gitDiffText = ""
    let mutable gitDiffEnd = 0L
    let mutable gitDiffTotal = 0L
    let mutable contextText = ""
    let mutable contextMarkdown = ""
    let mutable contextId = ""
    let mutable contextSelected = false
    let mutable selectedPartIndex: int option = None
    let mutable queryText = ""
    let mutable directoryFilter = ""
    let mutable stateFilter = ""
    let mutable path = "."
    let mutable referenceQuery = ""
    let mutable fileSearch = ""
    let mutable fileSearchDirectory = "."
    let mutable showIgnored = false
    let mutable workspaceOptions = false
    let mutable staged = false
    let mutable selectedField = ""
    let fieldDrafts = Dictionary<string * string * string * string, string ref>()
    let mutable lineValue = ""
    let mutable selectedCall = ""
    let mutable settingsScope = "Session"
    let mutable settingsVersion = ""
    let mutable previewSource = ClientJson.empty
    let listSelections = Dictionary<string, string>()

    let safeDisplay (value: string) =
        let output = StringBuilder(value.Length)

        for character in value do
            if character = '\n' || character = '\t' || not (Char.IsControl character) then
                output.Append character |> ignore
            else
                output.Append '�' |> ignore

        output.ToString()

    member _.ClearReaderSelection(target) =
        match previews.TryGetValue(target + ":reader") with
        | true, reader when reader.Selection.IsSome ->
            reader.ClearSelection()
            true
        | _ -> false

    member _.SetContext(id, text, markdown, selected) =
        if contextId <> id then
            selectedPartIndex <- None

        contextId <- id
        contextText <- text
        contextMarkdown <- markdown
        contextSelected <- selected

    member _.ReferenceQuery
        with get () = referenceQuery
        and set value = referenceQuery <- value

    member _.SearchReference(state: ClientState) =
        fileSearch <-
            if state.panel |> Option.exists (fun panel -> panel.name = "reference") then
                referenceQuery
            else
                path

        let owner = state.selected + "\u0000" + (ClientState.conversation state).workdir

        fileSearchDirectory <-
            if workspaceOwner <> owner || directoryRoot = "" then
                "."
            else
                directoryRoot

        dispatch (
            ClientState.query
                "workspace"
                "search"
                [ "path", ClientJson.value fileSearchDirectory
                  "query", ClientJson.value fileSearch ]
                state
        )

    member this.Render(ctx: RootContext, state: ClientState, ?width: int, ?height: int, ?unread: bool) : Hex1bWidget =
        let panel = state.panel.Value
        let width = max 1 (defaultArg width 68)
        let fileBrowser = TerminalLayout.isFileBrowser panel.name
        let listHeight = max 1 (min 10 (defaultArg height 18 - 4))
        let view = ClientState.conversation state
        let owner = state.selected + "\u0000" + view.workdir

        let metricName kind label =
            if label = "" then
                panel.name + ":" + kind
            else
                panel.name + ":" + kind + ":" + label

        let draftFor field =
            let scope =
                if panel.name = "settings" || panel.name = "model" then
                    settingsScope
                else
                    ""

            let key = state.selected, panel.name, scope, field

            match fieldDrafts.TryGetValue key with
            | true, value -> value
            | _ ->
                let initial =
                    if panel.name = "rename" then
                        ClientState.selectedSession state
                        |> Option.bind _.title
                        |> Option.defaultValue ""
                    else
                        ""

                let value = ref initial
                fieldDrafts[key] <- value
                value

        let fieldValue =
            draftFor (
                match panel.name with
                | "settings"
                | "model" -> selectedField
                | "files"
                | "changes" -> path
                | "pause"
                | "resume"
                | "cancel"
                | "end"
                | "compact" -> selectedCall
                | _ -> ""
            )

        if workspaceOwner <> owner then
            workspaceOwner <- owner
            directories.Clear()
            gitStatusEntries.Clear()
            expandedDirectories.Clear()
            directoryRoot <- ""
            directoryRequestPath <- ""
            directoryAppend <- false
            lastPanelResponse <- ""
            gitStatusResponse <- ""
            gitStatusCursor <- ""
            gitDiffResponse <- ""
            gitDiffPath <- ""
            gitDiffVersion <- ""
            gitDiffText <- ""
            gitDiffEnd <- 0L
            gitDiffTotal <- 0L
            path <- "."
            fileSearch <- ""
            fileSearchDirectory <- "."

        let rows = ResizeArray<Hex1bWidget>()

        let text value =
            ctx.Text(safeDisplay value) :> Hex1bWidget

        let button label action =
            ctx
                .Button(safeDisplay label)
                .OnClick(Action<ButtonClickedEventArgs>(fun _ -> action ()))
                .InputBindings(
                    Action<InputBindingsBuilder>(fun bindings ->
                        TerminalKeys.configureControl (preferences ()) ButtonWidget.Activate bindings)
                )
                .MetricName(metricName "button" label)
            :> Hex1bWidget

        let buttons values =
            ctx.WrapPanel(fun _ -> values |> List.toArray) :> Hex1bWidget

        let mutable enterAction: unit -> unit = ignore

        let entry (label: string) (value: string) (changed: string -> unit) =
            let scope =
                match panel.name with
                | "settings"
                | "model" -> settingsScope
                | "files"
                | "changes" -> path
                | "pause"
                | "resume"
                | "cancel"
                | "end"
                | "compact" -> selectedCall
                | _ -> ""

            let key = state.selected, panel.name, scope, label

            let editor =
                match editors.TryGetValue key with
                | true, existing ->
                    if existing.Document.GetText() <> value then
                        synchronizing.Add key |> ignore
                        existing.SelectAll()
                        existing.InsertText value
                        existing.Cursor.ClearSelection()
                        synchronizing.Remove key |> ignore

                    existing
                | _ ->
                    let created = EditorState(Hex1bDocument value)

                    created.Document.Changed.Add(fun _ ->
                        if not (synchronizing.Contains key) then
                            changed (created.Document.GetText()))

                    editors[key] <- created
                    created

            ctx
                .HStack(fun _ ->
                    [| ctx.Text(safeDisplay (label + ": ")).FixedWidth(min (label.Length + 2) (max 1 (width / 3)))
                       :> Hex1bWidget
                       ctx
                           .Editor(editor)
                           .MetricName(metricName "entry" label)
                           .FixedHeight(1)
                           .InputBindings(
                               Action<InputBindingsBuilder>(fun bindings ->
                                   configureEditor editor bindings

                                   TerminalKeys.configureEditorAccept
                                       (preferences ())
                                       (fun () -> enterAction ())
                                       bindings

                                   if panel.name = "reference" then
                                       bindings.Remove Hex1bKey.DownArrow

                                       bindings
                                           .Key(Hex1bKey.DownArrow)
                                           .Action(
                                               Action<InputBindingActionContext>(fun action ->
                                                   action.FocusNext() |> ignore)
                                           )
                                       |> ignore)
                           )
                           .FillWidth()
                       :> Hex1bWidget |])
                .FixedHeight(1)
            :> Hex1bWidget

        let listNamed name (values: (string * (unit -> unit)) list) =
            let rows =
                if panel.name = "search" || panel.name = "reference" then
                    listHeight
                else
                    max 1 (min listHeight values.Length)

            if values.IsEmpty then
                (text "No matching items.").FixedHeight(rows)
            else
                let key = metricName "list" name

                let selected =
                    match listSelections.TryGetValue key with
                    | true, saved ->
                        values
                        |> List.tryFindIndex (fun (label, _) -> label = saved)
                        |> Option.defaultValue 0
                    | _ -> 0

                let widget =
                    ctx
                        .List(values |> List.map (fst >> safeDisplay) |> List.toArray)
                        .FocusedIndex(selected)
                        .OnFocusChanged(
                            Action<ListFocusChangedEventArgs<string>>(fun e ->
                                if e.FocusedIndex >= 0 && e.FocusedIndex < values.Length then
                                    listSelections[key] <- fst values[e.FocusedIndex])
                        )
                        .OnItemActivated(
                            Action<ListItemActivatedEventArgs<string>>(fun e ->
                                if e.ActivatedIndex >= 0 && e.ActivatedIndex < values.Length then
                                    snd values[e.ActivatedIndex] ())
                        )
                        .InputBindings(
                            Action<InputBindingsBuilder>(fun bindings ->
                                TerminalKeys.configureControl (preferences ()) ListWidget<string>.Activate bindings)
                        )
                        .MetricName(metricName "list" (if name = "list" then "" else name))

                if fileBrowser then
                    widget.FillHeight() :> Hex1bWidget
                else
                    widget.FixedHeight(rows) :> Hex1bWidget

        let list values = listNamed "list" values

        let query kind operation data =
            dispatch (ClientState.query kind operation data state)

        let workspace operation data = query "workspace" operation data
        let str name value = name, ClientJson.value value

        let loadDiff file offset =
            if offset = 0L then
                gitDiffPath <- file
                gitDiffVersion <- ""
                gitDiffText <- ""
                gitDiffEnd <- 0L
                gitDiffTotal <- 0L
                gitDiffResponse <- ""

            workspace
                "git_diff"
                ([ str "path" file
                   "staged", ClientJson.boolean staged
                   "offset", ClientJson.integer offset ]
                 @ (if offset = 0L then
                        []
                    else
                        [ str "expected_version" gitDiffVersion ]))

        let control name data =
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
                if reading then
                    ClientAction.CloseReader
                elif panel.name = "settings" then
                    ClientAction.ShowConversation
                else
                    ClientAction.ClosePanel
            )

        let refresh () =
            match panel.name with
            | "files"
            | "reference" when ClientJson.field "hits" data |> Option.isSome -> this.SearchReference state
            | "reference"
            | "files" ->
                let root = if directoryRoot = "" then path else directoryRoot
                directoryRequestPath <- root
                directoryAppend <- false
                directories.Remove root |> ignore
                lastPanelResponse <- ""
                workspace "list" [ str "path" root; "show_ignored", ClientJson.boolean showIgnored ]
            | "changes" ->
                gitStatusEntries.Clear()
                gitStatusResponse <- ""
                gitStatusCursor <- ""
                workspace "git_status" []
            | _ -> dispatch (ClientAction.OpenPanel panel.name)

        let display title content =
            let key = state.selected + ":" + panel.name

            let reader =
                match previews.TryGetValue key with
                | true, value -> value
                | _ ->
                    let value = TranscriptState() in
                    previews[key] <- value
                    value

            let changedTitle =
                reader.Entries |> List.tryHead |> Option.forall (fun entry -> entry.id <> title)

            reader.SetEntries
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

            if changedTitle then
                reader.Reveal title |> ignore

            ConversationView.widget
                reader
                (fun text ->
                    if (preferences ()).mouseAutoCopy then
                        dispatch (ClientAction.Copy text))
                ignore
                ignore
                (fun _ ->
                    contextText <-
                        if reader.SelectedText <> "" then
                            reader.SelectedText
                        else
                            content

                    contextMarkdown <-
                        if reader.SelectedMarkdown <> "" then
                            reader.SelectedMarkdown
                        else
                            content

                    contextId <- title
                    contextSelected <- reader.SelectedText <> ""
                    dispatch (ClientAction.OpenPanel(if reading then "reader-actions" else "item")))
                ignore
                ignore
            |> fun widget ->
                if reading then
                    widget.FillHeight()
                else
                    let available = max 1 (defaultArg height 18 - 4)
                    reader.Layout(width, available)
                    widget.FixedHeight(max 1 (min available reader.Rows.Length))

        if reading then
            let title = inspected |> Option.map _.path |> Option.defaultValue ""
            let compact = defaultArg height 18 < 8

            rows.Add(
                ctx
                    .Text(
                        safeDisplay (
                            (if captured then
                                 "captured snapshot · "
                             else
                                 "file snapshot · ")
                            + title
                        )
                    )
                    .Ellipsis()
                    .FixedHeight(1)
                :> Hex1bWidget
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
                            "Loading…"
                        else
                            ClientJson.text "comparison" data
                    )
                )
            )
        else
            let title = panel.name.Substring(0, 1).ToUpperInvariant() + panel.name.Substring(1)

            if fileBrowser then
                rows.Add(
                    ctx
                        .HStack(fun _ ->
                            [| (TerminalTheme.text
                                   [ TerminalTheme.strong (safeDisplay title)
                                     TerminalTheme.secondary (safeDisplay (" · " + view.workdir)) ])
                                   .FillWidth()
                               :> Hex1bWidget
                               button "Back" close |])
                        .FixedHeight(1)
                    :> Hex1bWidget
                )
            else
                rows.Add(
                    buttons
                        [ TerminalTheme.text [ TerminalTheme.strong (safeDisplay title) ] :> Hex1bWidget
                          button "Back" close ]
                )

            if panel.notice.IsSome || panel.request.IsSome then
                rows.Add(text (panel.notice |> Option.defaultValue "Loading…"))

        if readerActions then
            rows.Add(
                buttons
                    [ button "Files" (fun () -> dispatch (ClientAction.OpenPanel "files"))
                      button "Changes" (fun () -> dispatch (ClientAction.OpenPanel "changes")) ]
            )

        match panel.name with
        | "item" ->
            rows.Add(text contextId)
            let retained = view.items.TryFind contextId
            let wholeItem = retained.IsSome && not contextSelected

            let selectedText =
                if wholeItem then
                    retained |> Option.map _.text |> Option.defaultValue contextText
                else
                    contextText

            let chunked =
                retained |> Option.exists (fun item -> item.availability = Some "chunked")

            if chunked then
                rows.Add(
                    text "This is a bounded preview. Load the exact text before copying or attaching the whole item."
                )

                rows.Add(button "Load full text" (fun () -> dispatch (ClientAction.LoadRecordText(contextId, "text"))))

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
                              (if contextId.StartsWith("call:", StringComparison.Ordinal) then
                                   "log"
                               else
                                   "message")
                          str "id" contextId ]

            rows.Add(
                (list
                    [ "Copy text",
                      (fun () ->
                          if wholeItem then
                              dispatch (ClientAction.CopyItem(contextId, "text"))
                          else
                              dispatch (ClientAction.Copy contextText))
                      "Copy Markdown",
                      (fun () ->
                          if chunked && wholeItem then
                              dispatch (ClientAction.Notice "Load full text before copying the whole Markdown item.")
                          elif wholeItem then
                              dispatch (ClientAction.CopyItem(contextId, "text"))
                          else
                              dispatch (ClientAction.Copy contextMarkdown))
                      "Add selection to message",
                      (fun () ->
                          if chunked && wholeItem then
                              dispatch (ClientAction.Notice "Load full text before attaching the whole item.")
                          elif selectedText <> "" then
                              workspace "capture" [ str "text" selectedText; "source", source ]
                          else
                              dispatch (ClientAction.Notice "Select text before adding a reference."))
                      "Expand or collapse",
                      (fun () ->
                          close ()
                          dispatch (ClientAction.ToggleDetails contextId)) ])
                    .FixedHeight(4)
            )

            retained
            |> Option.iter (fun item ->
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
                                 let kind = ClientJson.text "kind" part
                                 let media = ClientJson.text "media_type" part
                                 let size = ClientJson.number "byte_length" part

                                 let label =
                                     if kind = "text" then
                                         sprintf "%d · text" (index + 1)
                                     else
                                         sprintf "%d · %s · %s · %d bytes" (index + 1) kind media size

                                 label, fun () -> selectedPartIndex <- Some index)))
                            .FixedHeight(min 6 (max 2 item.parts.Length))
                    )

                match selectedPartIndex with
                | Some index when index >= 0 && index < item.parts.Length ->
                    let part = item.parts[index]
                    let kind = ClientJson.text "kind" part
                    let digest = ClientJson.text "digest" part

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
                            item.fullText.TryFind field |> Option.defaultValue (ClientJson.text "text" part)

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
                            let preview = ClientJson.text "preview" part

                            if preview <> "" then
                                rows.Add(display "Reference preview" preview)
                    else
                        rows.Add(text "This part has no retained content digest.")
                | _ -> ())

            if not links.IsEmpty then
                rows.Add(
                    (listNamed "links" (links |> List.map (fun url -> "Open " + url, fun () -> actions.openLink url)))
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

            if not fileLinks.IsEmpty then
                rows.Add(
                    listNamed
                        "files"
                        (fileLinks
                         |> List.map (fun target ->
                             "View current file · " + target,
                             fun () ->
                                 let location =
                                     Regex.Match(
                                         target,
                                         @"^(.*?)(?::|#L)([1-9][0-9]*)(?:[-:].*)?$",
                                         RegexOptions.None,
                                         TimeSpan.FromMilliseconds 50.
                                     )

                                 let file =
                                     if location.Success then
                                         location.Groups[1].Value
                                     else
                                         target.Split('#')[0]

                                 let line =
                                     if not location.Success then
                                         1L
                                     else
                                         match Int64.TryParse(location.Groups[2].Value) with
                                         | true, value -> value
                                         | _ -> 0L

                                 workspace
                                     "preview"
                                     [ str "path" (Uri.UnescapeDataString file); "line", ClientJson.integer line ]))
                )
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

            rows.Add(entry "Title" fieldValue.Value (fun value -> fieldValue.Value <- value))
            enterAction <- (fun () -> dispatch (ClientAction.RenameSession fieldValue.Value))
            rows.Add(button "Rename" enterAction)
        | "sessions" ->
            rows.Add(entry "Search" queryText (fun value -> queryText <- value))
            rows.Add(entry "Directory (exact)" directoryFilter (fun value -> directoryFilter <- value))

            rows.Add(
                button ("State: " + (if stateFilter = "" then "all" else stateFilter)) (fun () ->
                    let choices = [ ""; "blocked"; "running"; "runnable"; "paused"; "idle"; "ended" ]
                    let index = choices |> List.findIndex ((=) stateFilter)
                    stateFilter <- choices[(index + 1) % choices.Length])
            )

            let fetch cursor =
                sessionAppendPage <- not (List.isEmpty cursor)
                lastPanelResponse <- ""

                query
                    "sessions"
                    "sessions"
                    ([ "include_ended", ClientJson.boolean true; str "query" queryText ]
                     @ (if directoryFilter = "" then
                            []
                        else
                            [ str "directory" directoryFilter ])
                     @ (if stateFilter = "" then [] else [ str "state" stateFilter ])
                     @ cursor)

            enterAction <-
                (fun () ->
                    sessionRows.Clear()
                    fetch [])

            rows.Add(
                buttons
                    [ button "Search" (fun () ->
                          sessionRows.Clear()
                          fetch [])
                      button "New session" (fun () -> dispatch (ClientAction.NewSession(Guid.NewGuid().ToString("N")))) ]
            )

            let signature = panel.name + ":" + data.GetRawText()

            if panel.data.IsSome && panel.request.IsNone && signature <> lastPanelResponse then
                if not sessionAppendPage then
                    sessionRows.Clear()

                for item in ClientJson.array "entries" data do
                    sessionRows[ClientJson.text "session" item] <- item

                lastPanelResponse <- signature
                sessionAppendPage <- false

            let values =
                SessionListPresentation.rows state (sessionRows.Values |> Seq.toList) (collapsedSessions |> Set.ofSeq)
                |> List.map (fun row ->
                    { row with
                        label = safeDisplay row.label })

            let valueIds = values |> List.map _.id |> Set.ofList

            if focusedSessionId.IsNone then
                focusedSessionId <-
                    ClientState.selectedSession state
                    |> Option.map _.session
                    |> Option.filter valueIds.Contains
                    |> Option.orElseWith (fun () -> values |> List.tryHead |> Option.map _.id)

            let unavailable =
                match focusedSessionId with
                | Some id when not (Set.contains id valueIds) ->
                    [ { id = ""
                        label = "Selected Session is unavailable. Move to a Session to continue."
                        hasChildren = false } ]
                | _ -> []

            let displayedValues = unavailable @ values

            if displayedValues.IsEmpty then
                rows.Add((text "No matching items.").FixedHeight(listHeight))
            else
                let widget =
                    ctx
                        .List(displayedValues |> List.toArray)
                        .ItemKey(fun row -> row.id :> obj)
                        .OnFocusChanged(
                            Action<ListFocusChangedEventArgs<SessionListRow>>(fun args ->
                                if args.FocusedItem.id <> "" then
                                    focusedSessionId <- Some args.FocusedItem.id)
                        )
                        .OnItemActivated(
                            Action<ListItemActivatedEventArgs<SessionListRow>>(fun args ->
                                let choice = args.ActivatedItem

                                if
                                    choice.id <> ""
                                    && focusedSessionId = Some choice.id
                                    && Set.contains choice.id valueIds
                                then
                                    dispatch (ClientAction.SelectSession choice.id)

                                    if choice.hasChildren then
                                        if not (collapsedSessions.Add choice.id) then
                                            collapsedSessions.Remove choice.id |> ignore)
                        )
                        .InputBindings(
                            Action<InputBindingsBuilder>(fun bindings ->
                                TerminalKeys.configureControl
                                    (preferences ())
                                    ListWidget<SessionListRow>.Activate
                                    bindings)
                        )
                        .FixedHeight(listHeight)
                        .MetricName(metricName "list" "")

                let focusedIndex =
                    match focusedSessionId with
                    | Some id when not (Set.contains id valueIds) -> Some 0
                    | Some id ->
                        values
                        |> List.tryFindIndex (fun row -> row.id = id)
                        |> Option.map (fun index -> index + unavailable.Length)
                    | None -> None

                let widget =
                    match focusedIndex with
                    | Some index -> widget.FocusedIndex(index)
                    | None -> widget

                rows.Add(widget :> Hex1bWidget)

            match ClientState.selectedSession state with
            | Some selected when selected.parent.IsSome && selected.state = "ended" ->
                let parent = selected.parent.Value

                rows.Add(
                    button "Follow up in parent" (fun () ->
                        dispatch (ClientAction.SelectSession parent)
                        append parent ("Regarding child Session " + selected.session + ": "))
                )
            | _ -> ()

            let cursor = ClientJson.text "cursor" data

            if cursor <> "" then
                rows.Add(button "More sessions" (fun () -> fetch [ str "cursor" cursor ]))
        | "search" ->
            let search cursor =
                query "recall" "search" ([ str "view" "conversation"; str "query" queryText ] @ cursor)

            enterAction <- (fun () -> search [])
            rows.Add(entry "Find in conversation" queryText (fun value -> queryText <- value))
            rows.Add(button "Search" (fun () -> search []))

            rows.Add(
                list (
                    ClientJson.array "entries" data
                    |> List.map (fun result ->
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
                                match previews.TryGetValue(state.selected + ":reader") with
                                | true, reader when reader.SelectedText <> "" -> reader.SelectedText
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
                    rows.Add(entry "Path or name" referenceQuery (fun value -> referenceQuery <- value))
                else
                    rows.Add(entry "Path or name" path (fun value -> path <- value))

            let candidateSlot = rows.Count

            let directory (name: string) (cursor: (string * JsonElement) list) =
                directoryRequestPath <- name
                directoryAppend <- not cursor.IsEmpty

                if cursor.IsEmpty then
                    directories.Remove name |> ignore

                lastPanelResponse <- ""
                workspace "list" ([ str "path" name; "show_ignored", ClientJson.boolean showIgnored ] @ cursor)

            let openDirectory name =
                expandedDirectories.Add name |> ignore
                directories.Remove name |> ignore
                directory name []

            if not reading && not readerActions then
                enterAction <- (fun () -> this.SearchReference state)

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
                                      workspaceOptions <- false
                                      dispatch (ClientAction.OpenPanel "changes"))

                              button (if workspaceOptions then "Hide options" else "Options") (fun () ->
                                  workspaceOptions <- not workspaceOptions) ]
                )

                if workspaceOptions && panel.name <> "changes" then
                    rows.Add(
                        buttons
                            [ button "Refresh" refresh
                              button (if showIgnored then "Hide ignored" else "Show ignored") (fun () ->
                                  showIgnored <- not showIgnored
                                  directories.Clear()
                                  openDirectory (if directoryRoot = "" then "." else directoryRoot))

                              button "Browse path" (fun () ->
                                  directoryRoot <- ""
                                  openDirectory (if panel.name = "reference" then referenceQuery else path))
                              if panel.name = "files" then
                                  button "Create directory" (fun () -> workspace "mkdir" [ str "path" path ])

                                  button "Use directory" (fun () ->
                                      dispatch (ClientAction.SetBinding(Some path, None, None))) ]
                    )

            let signature = panel.name + ":" + data.GetRawText()

            if
                panel.request.IsNone
                && signature <> lastPanelResponse
                && ClientJson.field "items" data |> Option.isSome
            then
                let listed = ClientJson.text "path" data

                if directoryRoot = "" then
                    directoryRoot <- listed

                let old =
                    if directoryAppend && directoryRequestPath = listed then
                        match directories.TryGetValue listed with
                        | true, (items, _) -> items
                        | _ -> []
                    else
                        []

                let incoming = ClientJson.array "items" data
                let merged = (old @ incoming) |> List.distinctBy (ClientJson.text "path")
                directories[listed] <- merged, ClientJson.text "cursor" data
                directoryAppend <- false
                lastPanelResponse <- signature

            let preview = ClientJson.field "text" data
            let diff = ClientJson.field "diff" data

            if diff.IsSome && panel.request.IsNone then
                let response = data.GetRawText()

                if response <> gitDiffResponse then
                    let file = ClientJson.text "path" data
                    let version = ClientJson.text "source_version" data
                    let start = ClientJson.number "range_start" data

                    if start = 0L then
                        gitDiffPath <- file
                        gitDiffVersion <- version
                        gitDiffText <- ClientJson.text "diff" data
                        gitDiffEnd <- ClientJson.number "range_end" data
                        gitDiffTotal <- ClientJson.number "total_bytes" data
                    elif file = gitDiffPath && version = gitDiffVersion && start = gitDiffEnd then
                        gitDiffText <- gitDiffText + ClientJson.text "diff" data
                        gitDiffEnd <- ClientJson.number "range_end" data
                        gitDiffTotal <- ClientJson.number "total_bytes" data

                    gitDiffResponse <- response

            if
                ClientJson.field "repository" data |> Option.isSome
                && ClientJson.field "entries" data |> Option.isSome
                && panel.request.IsNone
            then
                let response = data.GetRawText()

                if response <> gitStatusResponse then
                    for item in ClientJson.array "entries" data do
                        gitStatusEntries[ClientJson.text "path" item] <- item

                    gitStatusCursor <- ClientJson.text "cursor" data
                    gitStatusResponse <- response

            if preview.IsSome || diff.IsSome then
                previewSource <- data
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
                                      match previews.TryGetValue(state.selected + ":reader") with
                                      | true, reader -> reader.Selection |> Option.filter (fun (a, b) -> a <> b)
                                      | _ -> None

                                  let fields =
                                      match selection with
                                      | Some(a, b) ->
                                          let start = min a.offset b.offset
                                          let finish = max a.offset b.offset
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
                                      workspace "capture" fields
                                  else
                                      dispatch (ClientAction.Notice "This preview has no text to attach."))
                              button "Edit" (fun () -> edit file)
                              button "Previous" (fun () ->
                                  if preview.IsSome then
                                      workspace
                                          "preview"
                                          [ str "path" file; "offset", ClientJson.integer (max 0L (offset - 8192L)) ])
                              button "Next" (fun () ->
                                  if preview.IsSome then
                                      workspace "preview" [ str "path" file; "offset", ClientJson.integer ending ]) ]
                    )

                    if diff.IsSome && gitDiffEnd < gitDiffTotal then
                        rows.Add(button "More diff" (fun () -> loadDiff file gitDiffEnd))

                    if preview.IsSome then
                        rows.Add(entry "Go to byte" fieldValue.Value (fun value -> fieldValue.Value <- value))

                        rows.Add(
                            button "Go" (fun () ->
                                match Int32.TryParse fieldValue.Value with
                                | true, position when position >= 0 ->
                                    workspace
                                        "preview"
                                        [ str "path" file; "offset", ClientJson.integer (int64 position) ]
                                | _ -> dispatch (ClientAction.Notice "Enter a nonnegative byte offset."))
                        )

                        rows.Add(entry "Go to line" lineValue (fun value -> lineValue <- value))

                        rows.Add(
                            button "Go to line" (fun () ->
                                match Int32.TryParse lineValue with
                                | true, position when position > 0 ->
                                    workspace
                                        "preview"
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
                    match directories.TryGetValue directoryPath with
                    | false, _ -> []
                    | true, (items, cursor) ->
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
                                           (if expandedDirectories.Contains file then "▾ " else "▸ ")
                                       else
                                           "  ")

                                let label =
                                    prefix
                                    + ClientJson.text "name" item
                                    + (if marks = "" then "" else " [" + marks + "]")

                                let action () =
                                    path <- file

                                    if isDirectory then
                                        if expandedDirectories.Remove file then
                                            ()
                                        else
                                            openDirectory file
                                    elif panel.name = "reference" then
                                        workspace "capture" [ str "path" file ]
                                    else
                                        workspace "preview" [ str "path" file ]

                                (label, action)
                                :: (if isDirectory && expandedDirectories.Contains file then
                                        tree (depth + 1) file
                                    else
                                        []))

                        listed
                        @ (if cursor = "" then
                               []
                           else
                               [ String.replicate depth "  " + "More in " + directoryPath,
                                 fun () -> directory directoryPath [ str "cursor" cursor ] ])

            if not reading && not readerActions then
                let values =
                    if panel.name = "changes" then
                        gitStatusEntries.Values
                        |> Seq.toList
                        |> List.sortBy (ClientJson.text "path")
                        |> List.map (fun item ->
                            let file = ClientJson.text "path" item

                            ClientJson.text "index" item + ClientJson.text "worktree" item + " " + file,
                            fun () ->
                                path <- file
                                loadDiff file 0L)
                    elif ClientJson.field "hits" data |> Option.isSome then
                        ClientJson.array "hits" data
                        |> List.map (fun item ->
                            let file = ClientJson.text "path" item

                            file + " " + ClientJson.text "preview" item,
                            fun () ->
                                path <- file

                                if panel.name = "reference" then
                                    workspace "capture" [ str "path" file ]
                                else
                                    workspace "preview" [ str "path" file ])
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
                            (fun () -> staged <- not staged)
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
                            button "More changes" (fun () -> workspace "git_status" [ str "cursor" gitStatusCursor ])
                        )

                let continuation = ClientJson.text "continuation" data

                if continuation <> "" then
                    rows.Add(
                        button "More matches" (fun () ->
                            workspace
                                "search"
                                [ str "path" fileSearchDirectory
                                  str "query" fileSearch
                                  str "continuation" continuation ])
                    )
        | "model"
        | "settings" ->
            settingsVersion <- ClientJson.text "version" data

            rows.Add(
                buttons
                    [ button "Current Session" (fun () ->
                          settingsScope <- "Session"
                          selectedField <- "")
                      button "New Session defaults" (fun () ->
                          settingsScope <- "Defaults"
                          selectedField <- "")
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
                rows.Add(entry selectedField fieldValue.Value (fun value -> fieldValue.Value <- value))

                rows.Add(
                    button "Apply" (fun () ->
                        if settingsScope = "Session" then
                            match selectedField with
                            | "model" -> dispatch (ClientAction.SetBinding(None, Some fieldValue.Value, view.effort))
                            | "workdir" -> dispatch (ClientAction.SetBinding(Some fieldValue.Value, None, None))
                            | "reasoning_effort" when fieldValue.Value = "" -> dispatch ClientAction.ClearEffort
                            | "reasoning_effort" ->
                                dispatch (ClientAction.SetBinding(None, None, Some fieldValue.Value))
                            | _ ->
                                control
                                    "bind"
                                    [ selectedField,
                                      JsonSerializer.SerializeToElement(
                                          fieldValue.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                      ) ]
                        else
                            let value =
                                if fieldValue.Value = "" then
                                    JsonSerializer.SerializeToElement null
                                elif selectedField = "context_window" || selectedField = "max_tokens" then
                                    match Int64.TryParse fieldValue.Value with
                                    | true, n -> ClientJson.integer n
                                    | _ -> ClientJson.value fieldValue.Value
                                elif selectedField = "local.enabled" then
                                    ClientJson.boolean (fieldValue.Value = "true")
                                else
                                    ClientJson.value fieldValue.Value

                            query
                                "settings"
                                "set_default"
                                [ str "field" selectedField
                                  "value", value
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
                         |> List.map (fun name -> name, fun () -> fieldValue.Value <- name))
                )

            if selectedField = "reasoning_effort" then
                rows.Add(text "Reasoning choices (or enter a value):")

                rows.Add(
                    listNamed
                        "reasoning-choices"
                        (("clear", fun () -> fieldValue.Value <- "")
                         :: (choices "reasoning_choices"
                             |> List.map (fun name -> name, fun () -> fieldValue.Value <- name)))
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
                         name + " · " + value.Replace("\n", ", "),
                         fun () ->
                             selectedField <- name
                             (draftFor name).Value <- value))
            )

            rows.Add(button "Connection setup" (fun () -> dispatch (ClientAction.OpenPanel "setup")))
        | "setup" ->
            if settingsVersion = "" then
                settingsVersion <-
                    state.configuration
                    |> Option.map (ClientJson.text "version")
                    |> Option.defaultValue ""

            let saved =
                state.configuration
                |> Option.bind (ClientJson.field "saved")
                |> Option.defaultValue ClientJson.empty

            for name in [ "kind"; "model"; "key_env"; "auth_file"; "base_url" ] do
                if not (fields.ContainsKey name) then
                    fields[name] <- ClientJson.text name saved

            for name in [ "kind"; "model"; "key_env"; "auth_file"; "base_url" ] do
                let value =
                    match fields.TryGetValue name with
                    | true, value -> value
                    | _ -> ""

                rows.Add(entry name value (fun value -> fields[name] <- value))

            rows.Add(
                buttons (
                    [ "stub"
                      "openai-responses"
                      "openai-chat"
                      "openai-chatgpt"
                      "openai-chatgpt-lite"
                      "anthropic" ]
                    |> List.map (fun kind -> button kind (fun () -> fields["kind"] <- kind))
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
                            |> Option.map (fun name -> name, fun () -> fields["model"] <- name)
                        else
                            None)
                )
            )

            rows.Add(text "Enter environment variable names or authentication file paths. Never paste a secret here.")

            rows.Add(
                button "Save defaults" (fun () ->
                    let values =
                        fields
                        |> Seq.map (fun pair -> pair.Key, ClientJson.value pair.Value)
                        |> Seq.filter (fun (_, value) -> value.GetString() <> "")
                        |> Seq.toList

                    query
                        "settings"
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
            rows.Add(button "Apply" (fun () -> control panel.name []))

            let blocked =
                ClientState.selectedSession state
                |> Option.map _.blocked_calls
                |> Option.defaultValue []
                |> List.choose (fun id -> state.calls.TryFind id)
                |> List.filter (fun call -> call.state = "blocked")

            if not blocked.IsEmpty then
                rows.Add(text "Blocked Calls require an explicit operator result:")

                rows.Add(
                    list (
                        blocked
                        |> List.map (fun call -> call.target + " · " + call.call, fun () -> selectedCall <- call.call)
                    )
                )

                if
                    selectedCall <> ""
                    && blocked |> List.exists (fun call -> call.call = selectedCall)
                then
                    rows.Add(entry "Resolution evidence" fieldValue.Value (fun value -> fieldValue.Value <- value))

                    let resolve resolution =
                        if String.IsNullOrWhiteSpace fieldValue.Value then
                            dispatch (
                                ClientAction.Notice "Enter evidence or returned content before resolving the Call."
                            )
                        else
                            let id = Guid.NewGuid().ToString("N")

                            let payload =
                                ClientJson.objectValue
                                    [ str "kind" "control"
                                      str "id" id
                                      str "control" "resolve"
                                      str "call" selectedCall
                                      str "resolution" resolution
                                      str "text" fieldValue.Value ]

                            dispatch (ClientAction.SendRequest("resolve", Request.Control(id, payload)))

                    rows.Add(
                        buttons
                            [ button "Retry" (fun () -> resolve "retry")
                              button "Return result" (fun () -> resolve "returned")
                              button "Mark failed" (fun () -> resolve "failed") ]
                    )
        | "goal"
        | "budget" ->
            rows.Add(
                entry (if panel.name = "goal" then "Objective" else "Token budget") fieldValue.Value (fun value ->
                    fieldValue.Value <- value)
            )

            rows.Add(
                button "Apply" (fun () ->
                    if panel.name = "goal" then
                        control "goal" [ str "objective" fieldValue.Value ]
                    else
                        match Int64.TryParse fieldValue.Value with
                        | true, n -> control "budget" [ "tokens", ClientJson.integer n ]
                        | _ -> dispatch (ClientAction.Notice "Enter an integer token budget."))
            )

            if panel.name = "goal" then
                rows.Add(button "Clear goal" (fun () -> control "goal" [ "clear", ClientJson.boolean true ]))
        | "terminal" ->
            rows.Add(entry "Local command" fieldValue.Value (fun value -> fieldValue.Value <- value))

            rows.Add(
                text (
                    view.workdir
                    + " · "
                    + (if view.shareShell then
                           "Share outcome with agent"
                       else
                           "Local only")
                    + " · output not captured"
                )
            )

            rows.Add(
                button "Run in terminal" (fun () ->
                    close ()
                    dispatch (ClientAction.RunShell(Guid.NewGuid().ToString("N"), fieldValue.Value, true)))
            )
        | _ -> rows.Add(text "Type / in the message editor to find actions.")

        // ScrollPanel measures its child with unbounded height. Fixed size
        // hints alone only affect stack arrangement; constrain measurement too.
        let measuredRows =
            rows
            |> Seq.map (fun widget ->
                if widget.HeightHint.HasValue && widget.HeightHint.Value.IsFixed then
                    AlignWidget(widget, Alignment.TopLeft).FixedHeight(widget.HeightHint.Value.FixedValue)
                    :> Hex1bWidget
                else
                    widget)
            |> Seq.toArray

        ctx
            .VStack(fun _ -> measuredRows)
            .FillWidth()
            .InputBindings(
                Action<InputBindingsBuilder>(fun bindings -> TerminalKeys.configureNavigation (preferences ()) bindings)
            )
        :> Hex1bWidget
