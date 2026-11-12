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
                        ||> Map.fold (fun readers key value ->
                            match readers.TryFind key with
                            | Some current when obj.ReferenceEquals(current, value) -> readers
                            | _ -> readers.Add(key, value)) } }

    let presentReader target (state: ClientSnapshot) =
        match
            state.conversations.TryFind target
            |> Option.bind _.reader
            |> Option.bind sourceEntry
        with
        | None -> state
        | Some entry ->
            let key = ReaderKey.Panel(target, PanelKind.Reader, None)

            let saved =
                state.interaction.readers.TryFind key
                |> Option.defaultWith (fun () -> TranscriptState())

            let changedSource =
                saved.Entries
                |> List.tryHead
                |> Option.forall (fun previous -> previous.id <> entry.id)

            let next = saved.SetEntries [ entry ]
            let next = if changedSource then next.Reveal entry.id else next

            if obj.ReferenceEquals(saved, next) && state.interaction.readers.ContainsKey key then
                state
            else
                { state with
                    interaction =
                        { state.interaction with
                            readers = state.interaction.readers.Add(key, next) } }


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

type internal PanelDetailsCache() =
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

    member _.Read(item, call, records, recordsLoaded) =
        readableToolDetails item call records recordsLoaded

    member _.Clear() = toolDetailsCache <- None

type internal PanelRenderFrame =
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
      actions: TerminalPanelActions
      details: PanelDetailsCache
      ellipsis: string
      rows: ResizeArray<Element>
      mutable enterAction: unit -> unit }
