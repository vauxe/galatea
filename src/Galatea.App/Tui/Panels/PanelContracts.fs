namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.Terminal
open Galatea.Protocol

type SessionListRow =
    { id: string
      label: string
      hasChildren: bool }

    override this.ToString() = this.label

module ShortcutTray =
    let entries =
        let key action = ClientKeys.keysFor action |> List.head

        [ "!", "shell mode"
          "/", "slash commands"
          "@", "files & members"
          "?", "shortcuts"
          key KeyActionId.PanelPreviousControl, "cycle mode"
          key KeyActionId.OpenModelPicker, "switch model"
          key KeyActionId.OmniPalette, "omni-palette"
          "Esc Esc", "rewind prompt"
          key KeyActionId.OpenExternalEditor, "edit in $EDITOR"
          key KeyActionId.PromptHistory, "prompt history"
          key KeyActionId.PasteImage, "paste image"
          key KeyActionId.ToggleUiOverlay, "hide/show avatar" ]

    let render
        (palette: TerminalPalette)
        columns
        terminalRows
        height
        (state: ClientSnapshot)
        (panel: ClientPanel)
        dispatch
        =
        let columnCount = TerminalLayout.shortcutColumns columns terminalRows
        let key = PanelControlKey.display PanelKind.Help (Some ReaderSlot.Help)

        let listKey =
            { panel = PanelKind.Help
              slot = PanelListSlot.Main }

        let labels = entries |> List.map (fun (key, label) -> key + " " + label)

        let content =
            if columnCount = 1 then
                let selected =
                    panel.listSelections.TryFind listKey
                    |> Option.bind (fun label -> labels |> List.tryFindIndex ((=) label))
                    |> Option.defaultValue 0

                Ui.listBox
                    { Items = labels
                      SectionHeaders = Set.empty
                      Dividers = Set.empty
                      ActivateOnClick = false
                      ValueColumns = []
                      ActiveWhenUnfocused = false
                      ViewKey = None
                      Selected = selected
                      OnFocus =
                        fun index ->
                            dispatch (
                                ClientAction.UpdatePanel(
                                    PanelOwner.Active,
                                    PanelAction.SelectList(listKey, labels[index])
                                )
                            )
                      OnActivate = fun _ -> dispatch ClientAction.ClosePanel }
            else
                Ui.canvas
                    { Focusable = true
                      Measure = fun _ -> height
                      Draw =
                        fun painter ->
                            let rows = 12 / columnCount
                            let cellWidth = columns / columnCount

                            for index, (key, label) in List.indexed entries do
                                let x = index / rows * cellWidth
                                let y = index % rows
                                let key = key + " "

                                painter.Write(x + 1, y, key, TerminalTheme.foreground palette.Foreground)
                                |> ignore

                                painter.Write(
                                    x + 1 + TextWidth.measure key,
                                    y,
                                    ClientChrome.abbreviate (max 0 (cellWidth - TextWidth.measure key - 2)) label,
                                    TerminalTheme.foreground palette.Muted
                                )
                                |> ignore }

        content
        |> Ui.key key
        |> Ui.inRegion FocusRegion.Panel
        |> Ui.focusScope
        |> Ui.fixedHeight height
        |> Ui.bind (fun bindings ->
            let editor = ClientState.composerEditor state

            let change value =
                dispatch ClientAction.ClosePanel
                dispatch (ClientAction.SetEditor(ClientState.composerKey state, value))

            TerminalKeys.configureEditing
                editor
                change
                (fun () -> dispatch ClientAction.ClosePanel)
                (fun () -> dispatch ClientAction.ClosePanel)
                (fun () -> dispatch ClientAction.ClosePanel)
                bindings

            for press, edit in
                [ Key.Backspace, (fun () -> editor.DeleteBackward())
                  Key.Delete, (fun () -> editor.DeleteForward())
                  Key.Left, (fun () -> editor.MoveLeft())
                  Key.Right, (fun () -> editor.MoveRight())
                  Key.Home, (fun () -> editor.MoveLineStart())
                  Key.End, (fun () -> editor.MoveLineEnd()) ] do
                bindings.Bind(KeyPress.Of press, fun () -> change (edit ()))

            bindings.Bind(KeyPress.Of Key.Enter, fun () -> dispatch ClientAction.ClosePanel)

            TerminalKeys.bindAction bindings KeyActionId.OpenExternalEditor (fun () ->
                dispatch ClientAction.ClosePanel
                dispatch ClientAction.OpenExternalEditor)

            bindings.Text <-
                Some(fun text ->
                    dispatch (ClientAction.TypeComposerText text)
                    true)

            bindings.Paste <-
                Some(fun text ->
                    dispatch (ClientAction.PasteComposerText text)
                    true))

module SessionListPresentation =
    let rows (state: ClientSnapshot) (loaded: SessionListEntry list) (expanded: Set<string>) =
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
                let sessionCalls = ClientState.activeCalls id state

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

        let visiting = HashSet<string>(StringComparer.Ordinal)

        let rec groupOrder (item: SessionListEntry) =
            let id = item.snapshot.session

            match familyOrders.TryGetValue id with
            | true, value -> value
            | _ when not (visiting.Add id) -> item.priority, -(item.last_activity), id
            | _ ->
                let priority, activity =
                    children id
                    |> List.fold
                        (fun (priority, activity) child ->
                            let childPriority, childActivity, _ = groupOrder child
                            min priority childPriority, min activity childActivity)
                        (item.priority, -(item.last_activity))

                let value = priority, activity, id
                visiting.Remove id |> ignore
                familyOrders.Add(id, value)
                value

        let rec visibleChildren ancestors parent =
            let ancestors = Set.add parent ancestors

            let siblings =
                children parent
                |> List.filter (fun item -> not (ancestors.Contains item.snapshot.session))

            siblings
            |> List.mapi (fun index item -> item, index = siblings.Length - 1)
            |> List.collect (fun (item, isLast) ->
                let id = item.snapshot.session

                if Set.contains id expanded then
                    (item, isLast) :: visibleChildren ancestors id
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
                (item, false) :: visibleChildren Set.empty id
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

            let title = SessionDisplay.listed item |> ClientChrome.abbreviate 36

            let excerpt =
                if
                    item.snapshot.title.IsSome
                    && not (String.IsNullOrWhiteSpace item.snapshot.preview)
                then
                    " · "
                    + ClientChrome.abbreviate 40 (SessionDisplay.name None item.snapshot.preview)
                else
                    ""

            { id = id
              label =
                prefix
                + title
                + " · "
                + item.activity
                + " · "
                + ClientChrome.directory 32 binding.workdir
                + excerpt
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

type internal PanelRenderFrame =
    { state: ClientSnapshot
      panel: ClientPanel
      width: int
      height: int
      prepareReader: ReaderKey -> TranscriptState -> unit
      currentReader: ReaderKey -> TranscriptState
      palette: TerminalPalette
      dispatch: ClientAction -> unit }
