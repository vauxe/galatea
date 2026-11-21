namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.Terminal
open Galatea.Protocol

/// Panel drafts are client editing state; accepted execution facts remain in ClientState.
type TerminalPanelActions =
    { target: string
      current: unit -> ClientSnapshot
      dispatch: ClientAction -> unit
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
                string<KeyScope> scope
                + "\n"
                + (actions
                   |> List.map (fun action -> action.label + ": " + configured action.id)
                   |> String.concat "\n"))
            |> String.concat "\n\n"

        "Send or execute: "
        + configured KeyActionId.ComposerSend
        + ". Insert a newline: "
        + configured KeyActionId.ComposerNewline
        + ".\n\n"
        + "Interrupt, clear input, or quit: "
        + configured KeyActionId.ComposerInterrupt
        + ". In a picker or Config menu, this closes an inline input or returns to the conversation without interrupting the agent. In the conversation, active work and pending interruption keep the draft. When idle, a nonempty composer draft is cleared with undo; an empty composer exits only when no panel or unsent reference remains.\n\n"
        + "Exit or delete forward: "
        + configured KeyActionId.ComposerExit
        + ". An empty composer exits only when no panel or unsent reference remains; otherwise it deletes forward. Use /quit to exit explicitly.\n\n"
        + "Move between controls and reading areas: Up/Down switch rows, Left/Right switch tabs (Status, Config, Tools, Budget) or cycle values directly in Config, Enter edits boxed text fields inline, and "
        + configured KeyActionId.PanelNextControl
        + " / "
        + configured KeyActionId.PanelPreviousControl
        + " cycle controls. Dismiss a panel or selection: "
        + configured KeyActionId.PanelDismiss
        + ". Ctrl+C inside any menu returns directly to the conversation. With no active interaction, Esc interrupts running work and preserves the draft. When idle with an empty composer, press Esc twice to edit a previous prompt.\n\n"
        + "Slash commands: type / at the start of the composer (or press "
        + configured KeyActionId.OmniPalette
        + ") to open the command menu. Type to filter; Up/Down select; Enter runs the selected command; Esc closes. Paths such as /etc/hosts remain literal message text.\n\n"
        + "Commands: "
        + (ClientCommands.registry |> List.map _.name |> String.concat ", ")
        + ". New session starts a new conversation; previous Sessions and their work remain.\n\n"
        + "Conversation selection: "
        + configured KeyActionId.ConversationSelect
        + " starts or finishes; "
        + configured KeyActionId.ConversationClearSelection
        + " clears. Reading controls: arrows move the reader; PageUp/Down scroll; Ctrl+Home/End move to the ends; Shift+arrows extend selection. In the composer, Up/Down browse inputs from this Session and mode when empty or already browsing, and otherwise move through multiline text.\n\n"
        + "With an empty message and no running work, press Esc twice to choose a previous prompt. Enter rewinds and restores it for editing; Esc cancels. Fork conversation continues in a new Session. Type ! at the start to enter Shell mode. Use the Message button or Backspace on an empty shell draft to return. Commands run locally without interactive input while this client stays usable; Ctrl+C cancels a running command. Sharing records the captured result without waking the agent. @ completes paths in the working directory. Pasting never executes commands.\n\n"
        + "Key bindings\n"
        + shortcuts

module SessionListPresentation =
    let rows (state: ClientSnapshot) (loaded: SessionListEntry list) (expanded: Set<string>) =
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
                    | _ when snapshot.state = SessionRunState.Waiting -> 0L, "Waiting for you"
                    | _ when snapshot.state = SessionRunState.Closed -> 2L, "Closed"
                    | Some call -> 1L, "Running " + call.target.name
                    | _ when snapshot.state = SessionRunState.Running -> 1L, "Running"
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
            let siblings = children parent

            siblings
            |> List.mapi (fun index item -> item, index = siblings.Length - 1)
            |> List.collect (fun (item, isLast) ->
                let id = item.snapshot.session

                if Set.contains id expanded then
                    (item, isLast) :: visibleChildren id
                else
                    [ item, isLast ])

        entries
        |> List.filter (fun item ->
            let parent = item.snapshot.parent |> Option.defaultValue ""
            parent = "" || not (Set.contains parent known))
        |> List.sortBy groupOrder
        |> List.collect (fun item ->
            let id = item.snapshot.session

            if Set.contains id expanded then
                (item, false) :: visibleChildren id
            else
                [ item, false ])
        |> List.map (fun (item, isLast) -> liveEntry item, isLast)
        |> List.map (fun (item, isLast) ->
            let id = item.snapshot.session
            let parent = item.snapshot.parent |> Option.defaultValue ""

            let binding = item.snapshot.binding

            let childCount = children id |> List.length

            let marker = if Set.contains id expanded then "▾" else "▸"

            let branch = (if isLast then "╰─ " else "├─ ")

            let prefix =
                if parent <> "" then
                    if childCount > 0 then
                        " " + branch + marker + " "
                    else
                        " " + branch
                elif childCount > 0 then
                    marker + " "
                else
                    "  "

            { id = id
              label =
                prefix
                + SessionDisplay.listed item
                + " · "
                + item.activity
                + " · "
                + binding.workdir
              hasChildren = childCount > 0 })

/// Commits reader states prepared during frame construction.
module TerminalPanelState =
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

type private ToolDetailsRenderCache =
    { detailsItem: ClientItem
      detailsCall: CallSnapshot option
      detailsRecords: ClientItem list
      detailsRecordsLoaded: bool
      detailsProjection: ToolDetailsProjection
      renderedBody: string }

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
      pageId: int64
      width: int
      height: int option
      unread: bool option
      prepareReader: (ReaderKey -> TranscriptState -> unit) option
      palette: TerminalPalette
      actions: TerminalPanelActions
      details: PanelDetailsCache
      rows: ResizeArray<Element> }
