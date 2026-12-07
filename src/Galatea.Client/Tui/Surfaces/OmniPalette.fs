namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

module internal CommandResults =
    let rowKey (choice: CommandSuggestion<ClientAction>) =
        match choice.action with
        | ClientAction.RetryPending id -> "retry:" + id
        | ClientAction.RestoreRecovered id -> "restore:" + id
        | ClientAction.CopyRecovered id -> "copy:" + id
        | ClientAction.InspectConversationItem id -> "item:" + id
        | ClientAction.SelectSession id -> "session:" + id
        | ClientAction.SwitchModel id -> "model:" + id
        | ClientAction.AskSideQuestion text -> "btw:" + text
        | ClientAction.CompactContext(Some focus) -> "compact:" + focus
        | ClientAction.OpenThemePicker(Some theme) -> "theme:" + theme
        | ClientAction.Avatar AvatarAction.ToggleUiOverlay -> "avatar:toggle-ui"
        | _ -> "command:" + choice.name

    let canvasFrom (palette: TerminalPalette) slash width rows first completion onAccept onMove =
        let matches = CommandCompletion.matches completion |> List.toArray
        let selected = CommandCompletion.index completion

        let nameWidth =
            matches
            |> Array.fold (fun n choice -> max n (TextWidth.measure choice.name + (if slash then 3 else 2))) 2
            |> min (min (max 16 (width / 3)) (width / 2))

        Ui.canvas
            {
                Measure = fun _ -> rows
                Focusable = false
                Draw =
                    fun painter ->
                        painter.FillAll(TerminalTheme.canvasStyle palette painter)

                        for y in 0 .. rows - 1 do
                            let index = first + y

                            if matches.Length = 0 && y = 0 then
                                painter.Write(0, y, "  No matching commands", TerminalTheme.foreground palette.Muted)
                                |> ignore
                            elif index < matches.Length then
                                let choice = matches[index]
                                let active = index = selected

                                let textStyle =
                                    TerminalTheme.foreground (
                                        if choice.disabledReason.IsSome then palette.Muted
                                        elif slash then palette.SlashCommand
                                        else palette.Foreground
                                    )
                                    |> Style.withBackground (
                                        if
                                            slash
                                            && active
                                            && not (painter.Buffer.HasBackdrop || painter.Buffer.HasGraphics)
                                        then
                                            palette.SlashCommandBackground
                                        else
                                            Default
                                    )
                                    |> Style.withAttributes (
                                        if active then TextAttributes.Bold else TextAttributes.None
                                    )

                                painter.Write(
                                    0,
                                    y,
                                    (if active then "❯ " else "  "),
                                    TerminalTheme.foreground palette.Accent
                                )
                                |> ignore

                                let writeMatches x width (prefix: string) fuzzy highlight value (style: Style) =
                                    let text = prefix + value
                                    let label = ClientChrome.abbreviate (max 0 width) text
                                    let visible = if label = text then label.Length else label.Length - 1

                                    let ranges =
                                        (if highlight then
                                             CommandCompletion.matchRanges fuzzy completion value
                                         else
                                             [])
                                        |> List.choose (fun (start, length) ->
                                            let start = start + prefix.Length

                                            if start >= visible then
                                                None
                                            else
                                                Some(
                                                    start,
                                                    min length (visible - start),
                                                    { style with
                                                        Foreground = palette.MatchHighlight
                                                    }
                                                ))

                                    painter.Write(x, y, label, style, ranges = ranges) |> ignore

                                writeMatches
                                    2
                                    (nameWidth - 2)
                                    (if slash then "/" else "")
                                    true
                                    choice.disabledReason.IsNone
                                    choice.name
                                    textStyle

                                let badge = if slash then "" else CommandRegistry.category choice.action
                                let badgeWidth = if badge = "" then 0 else TextWidth.measure badge + 2
                                let description = defaultArg choice.disabledReason choice.description

                                writeMatches
                                    (nameWidth + 2)
                                    (width - nameWidth - 2 - badgeWidth)
                                    ""
                                    false
                                    choice.disabledReason.IsNone
                                    description
                                    (TerminalTheme.foreground palette.Muted)

                                if badge <> "" then
                                    painter.Write(
                                        width - TextWidth.measure badge,
                                        y,
                                        badge,
                                        TerminalTheme.foreground palette.Muted
                                    )
                                    |> ignore
            }
        |> Ui.fixedHeight rows
        |> Ui.key (if slash then "slash:results" else "omni:results")
        |> Ui.pointerRows
            [
                for index = first to min (matches.Length - 1) (first + rows - 1) do
                    yield Some(rowKey matches[index])
            ]
        |> Ui.bind (fun bindings ->
            bindings.Click <-
                Some(fun args ->
                    let index = first + args.LocalRow

                    if args.LocalRow >= 0 && args.LocalRow < rows && index < matches.Length then
                        onAccept matches[index].action)

            bindings.Wheel <- Some(fun delta _ -> onMove (if delta < 0 then -1 else 1)))

    let canvas palette slash width rows completion onAccept onMove =
        let first = max 0 (CommandCompletion.index completion - rows + 1)
        canvasFrom palette slash width rows first completion onAccept onMove

module internal OmniPalette =
    let safe = DisplayText.sanitize true None

    let private choicesForQuery query (snapshot: ClientSnapshot) =
        let conversation = ClientState.conversation snapshot
        let reader = snapshot.interaction.reader (snapshot.readerKey)

        let suggestion disabledReason (name, description, action) =
            {
                name = ClientChrome.singleLine name
                description = ClientChrome.singleLine description
                disabledReason = Option.map ClientChrome.singleLine disabledReason
                action = action
            }

        let retries =
            snapshot.pending
            |> Map.toList
            |> List.choose (fun (id, request) ->
                ClientState.unconfirmedText snapshot id request
                |> Option.map (fun text ->
                    ("Retry message · " + ClientChrome.abbreviate 60 text,
                     "Retry the previous submission",
                     ClientAction.RetryPending id)))
            |> List.map (
                suggestion (
                    if snapshot.connected then
                        None
                    else
                        Some "Reconnect to retry"
                )
            )

        let recoveries =
            snapshot.recoveredDrafts
            |> List.collect (fun (id, recovered) ->
                if not (ClientDrafts.visibleRecovery recovered snapshot) then
                    []
                else
                    let description =
                        ClientChrome.abbreviate 40 recovered.editor.Text
                        + " · "
                        + recovered.admission.label

                    [
                        "Restore recovered message", description, ClientAction.RestoreRecovered id
                        "Copy recovered message", description, ClientAction.CopyRecovered id
                    ])

        let contextualActions =
            [
                match reader.FocusedEntryId with
                | Some id when snapshot.activeGroup.IsNone ->
                    let label =
                        reader.Entries
                        |> List.tryFind (fun entry -> entry.id = id)
                        |> Option.map _.label
                        |> Option.filter ((<>) "")
                        |> Option.defaultValue "Selection"

                    yield "Message actions", label, ClientAction.InspectConversationItem id
                | _ -> ()
            ]

        let avatarPrimaryActions, avatarSearchActions =
            match snapshot.interaction.avatar with
            | Some avatar ->
                let overlay = if avatar.uiHidden then "Show UI" else "Hide UI"

                [
                    overlay,
                    (ClientKeys.keysFor KeyActionId.ToggleUiOverlay |> List.head)
                    + " · Toggle the avatar overlay",
                    ClientAction.Avatar AvatarAction.ToggleUiOverlay
                ],
                [
                    "Display", "Choose how the avatar looks", ClientAction.OpenAvatarSettings AvatarSettingField.Display
                    "Reset camera", "Restore default framing", ClientAction.Avatar AvatarAction.ResetCamera
                    "Diagnostics", "Show frame rate & details", ClientAction.Avatar AvatarAction.ToggleDiagnostics
                ]
            | None -> [], []

        let extraActions =
            [
                if not snapshot.connected then
                    "Reconnect", "Restore the connection", ClientAction.Reconnect
            ]
            @ avatarPrimaryActions
            @ recoveries
            @ (if
                   FocusReturns.search snapshot.interaction.focusReturns
                   |> Option.exists (fun returning -> returning.target = snapshot.selected)
               then
                   [ "Back to search", "Return to search results", ClientAction.ReturnToSearch ]
               else
                   [])

        let sessionJumpActions () =
            let currentSessionId =
                if snapshot.activeGroup.IsNone then
                    ClientState.selectedSession snapshot |> Option.map _.session
                else
                    None

            snapshot.sessions.details
            |> Seq.toList
            |> List.filter (fun item -> Some item.session <> currentSessionId)
            |> List.sortBy (fun item ->
                let isChild = currentSessionId.IsSome && item.parent = currentSessionId
                (if isChild then 0 else 1), SessionDisplay.snapshot item)
            |> List.map (fun item ->
                let shortId =
                    if item.session.Length > 8 then
                        item.session.Substring(0, 8)
                    else
                        item.session

                SessionDisplay.snapshot item,
                item.state.key + " · #" + shortId,
                ClientAction.SelectSession item.session)
            |> List.map (suggestion None)

        let modelBindActions () =
            let provider = ClientState.bindingProvider snapshot.conversationDefaults snapshot

            let discovered =
                snapshot.availableModels.TryFind provider
                |> Option.bind (fun entry -> entry.state.models)
                |> Option.defaultValue []
                |> List.map _.slug

            let active = conversation.Model(snapshot.sessions)

            SettingFields.modelChoicesFor provider snapshot.conversationDefaults
            @ discovered
            |> List.distinct
            |> List.map (fun modelId ->
                modelId,
                (if active = Some modelId then
                     "Current model"
                 else
                     "Switch to this model"),
                ClientAction.SwitchModel modelId)
            |> List.map (fun ((_, _, action) as choice) ->
                let reason =
                    CommandRegistry.surfaceReason snapshot action
                    |> Option.orElseWith (fun () ->
                        if not snapshot.connected && conversation.session.IsSome then
                            Some "Reconnect to change the model"
                        else
                            None)

                suggestion reason choice)

        let registry (commands: CommandRegistry.ClientCommand list) =
            commands
            |> List.map (fun command ->
                suggestion
                    (CommandRegistry.registeredReason snapshot command)
                    (command.name, command.purpose, command.action))

        let contextual = (contextualActions |> List.map (suggestion None)) @ retries
        let extra = extraActions |> List.map (suggestion None)

        if String.IsNullOrWhiteSpace query then
            registry (CommandRegistry.omniCommands query) @ contextual @ extra
        else
            registry (CommandRegistry.omniCommands query)
            @ contextual
            @ extra
            @ (avatarSearchActions |> List.map (suggestion None))
            @ sessionJumpActions ()
            @ modelBindActions ()

    let completion (palette: OmniPaletteState) state =
        let query = palette.editor.Text

        let completion =
            CommandCompletion.updateQuery query (choicesForQuery query state) CommandCompletion.empty
            |> CommandCompletion.prioritize (fun choice ->
                choice.disabledReason.IsNone
                && (match choice.action with
                    | ClientAction.Reconnect
                    | ClientAction.RetryPending _ -> true
                    | _ -> false))

        palette.selectedAction
        |> Option.bind (fun action ->
            CommandCompletion.matches completion
            |> List.tryFindIndex (fun item -> item.action = action))
        |> Option.map (fun index -> CommandCompletion.select index completion)
        |> Option.defaultValue completion

    let clear (state: ClientSnapshot) =
        if
            state.interaction.omniPalette.IsNone
            && (FocusReturns.omni state.interaction.focusReturns).IsNone
        then
            state
        else
            { state with
                interaction =
                    { state.interaction with
                        omniPalette = None
                        focusReturns = FocusReturns.setOmni None state.interaction.focusReturns
                    }
            }

    let private visibleTop count rows index top =
        let rows = max 1 rows
        min (max 0 (count - rows)) (Math.Clamp(top, max 0 (index - rows + 1), index))

    let route act finish event state =
        let thenAct action (next, effects) =
            let finished, added = act action next
            finished, effects @ added

        let runChoice suggestion start =
            match suggestion.disabledReason with
            | Some reason -> thenAct (ClientAction.Notice reason) start
            | None -> thenAct suggestion.action start

        let changeOmni change (state: ClientSnapshot) =
            { state with
                interaction =
                    { state.interaction with
                        omniPalette = state.interaction.omniPalette |> Option.map change
                    }
            },
            []

        match event with
        | ClientEvent.Act(ClientAction.AcceptOmni target) ->
            Some(
                state.interaction.omniPalette
                |> Option.bind (fun palette -> CommandRegistry.choice target (completion palette state))
                |> Option.map (fun suggestion -> runChoice suggestion (act ClientAction.CloseOmniPalette state))
                |> Option.defaultValue (state, [])
            )
        | ClientEvent.Act(ClientAction.SetOmniEditor editor) ->
            Some(
                finish (
                    changeOmni (fun palette ->
                        if editor.Text = palette.editor.Text then
                            { palette with editor = editor }
                        else
                            { OmniPaletteState.create () with
                                editor = editor
                            })
                )
            )
        | ClientEvent.Act(ClientAction.MoveOmni(delta, rows)) ->
            Some(
                finish (
                    changeOmni (fun palette ->
                        let current = completion palette state
                        let count = (CommandCompletion.matches current).Length
                        let index = CommandCompletion.index current
                        let top = visibleTop count rows index palette.top
                        let nextIndex = Math.Clamp(index + delta, 0, max 0 (count - 1))
                        let nextTop = if delta = rows || delta = -rows then top + delta else top

                        { palette with
                            selectedAction =
                                current
                                |> CommandCompletion.select nextIndex
                                |> CommandCompletion.selected
                                |> Option.map _.action
                            top = visibleTop count rows nextIndex nextTop
                        })
                )
            )
        | ClientEvent.Act ClientAction.ToggleOmniPalette ->
            Some(
                act
                    (if ClientState.omniPaletteVisible state then
                         ClientAction.CloseOmniPalette
                     else
                         ClientAction.OpenOmniPalette)
                    state
            )
        | ClientEvent.Act ClientAction.OpenOmniPalette ->
            Some(
                finish (fun state ->
                    { state with
                        interaction =
                            { state.interaction with
                                omniPalette = Some(OmniPaletteState.create ())
                                focusIntent = FocusIntent.OmniOpened
                                focusReturns =
                                    if ClientState.omniPaletteVisible state then
                                        state.interaction.focusReturns
                                    else
                                        let focus =
                                            FocusReturns.avatarOverlay state.interaction.focusReturns
                                            |> Option.defaultValue state.focusOrigin

                                        FocusReturns.setOmni (Some focus) state.interaction.focusReturns
                            }
                    },
                    [])
            )
        | ClientEvent.Act ClientAction.CloseOmniPalette ->
            Some(
                finish (fun state ->
                    { state with
                        interaction =
                            { state.interaction with
                                omniPalette = None
                                focusIntent = FocusIntent.OmniClosed
                            }
                    },
                    [])
            )
        | _ -> None

    let private render (palette: TerminalPalette) surface dispatch (columns, lines) omni retry completion =
        let width = max 1 (min (columns - 4) (max 88 (columns * 3 / 4)))
        let innerWidth = max 1 (width - 4)
        let count = (CommandCompletion.matches completion).Length

        let rows = max 1 (min (lines - 5) (min count (min 16 (max 10 (lines / 2)))))

        let first = visibleTop count rows (CommandCompletion.index completion) omni.top
        let height = rows + 5
        let editor = omni.editor
        let setEditor = ClientAction.SetOmniEditor >> dispatch

        let onMove delta =
            dispatch (ClientAction.MoveOmni(delta, rows))

        let header =
            Ui.editor
                {
                    Editor = editor
                    OnChange = setEditor
                    Prompt = "◇ "
                    PromptStyle =
                        TerminalTheme.foreground palette.Accent
                        |> Style.withAttributes TextAttributes.Bold
                    ShowPlaceholderWhenFocused = true
                    Placeholder = "Search commands, sessions, models…"
                    Wrap = false
                    Multiline = false
                    MinimumRows = 1
                    MaximumRows = 1
                }
            |> Ui.key OmniControl.Editor.key
            |> Ui.inRegion FocusRegion.Omni
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureEditing
                    editor
                    setEditor
                    (fun () -> dispatch ClientAction.CloseOmniPalette)
                    ignore
                    (fun () -> dispatch ClientAction.CloseOmniPalette)
                    bindings

                TerminalKeys.configurePointerCopy (ClientAction.Copy >> dispatch) bindings
                TerminalKeys.configureEditorAccept (fun () -> dispatch (ClientAction.AcceptOmni None)) bindings
                bindings.Bind(KeyPress.Of Key.Up, fun () -> onMove -1)
                bindings.Bind(KeyPress.Of Key.Down, fun () -> onMove 1)
                bindings.Bind(KeyPress.Of Key.PageUp, fun () -> onMove -rows)
                bindings.Bind(KeyPress.Of Key.PageDown, fun () -> onMove rows)

                TerminalKeys.bindAction bindings KeyActionId.OmniPalette (fun () ->
                    dispatch ClientAction.CloseOmniPalette))

        Ui.vertical
            [
                header
                Ui.spans
                    Clip
                    [
                        [
                            Ui.decoration (String.replicate innerWidth "─") (TerminalTheme.foreground palette.Hairline)
                        ]
                    ]
                |> Ui.fixedHeight 1
                CommandResults.canvasFrom
                    palette
                    false
                    innerWidth
                    rows
                    first
                    completion
                    (Some >> ClientAction.AcceptOmni >> dispatch)
                    onMove
                Ui.horizontal
                    [
                        Ui.spans
                            Clip
                            [
                                [
                                    Ui.span "↑↓ select · Enter run · Esc close" (TerminalTheme.foreground palette.Muted)
                                ]
                            ]
                        |> Ui.fillWidth
                        if editor.HasSelection then
                            ClientChrome.hintControl palette "omni:copy-selection" "Copy selection" (fun () ->
                                dispatch (ClientAction.Copy editor.SelectedText))
                        yield! Option.toList retry
                        if count > rows then
                            let indicator = $" {first + 1}–{first + rows}/{count}"
                            Ui.spans Clip [ [ TerminalTheme.secondary palette indicator ] ]
                    ]
                |> Ui.fixedHeight 1
            ]
        |> Ui.pad 1 1 0 0
        |> Ui.border
            {
                Style = TerminalTheme.foreground palette.Hairline
                FocusedStyle = None
                Title = ""
            }
        |> Ui.paint Style.Default
        |> Ui.key OmniControl.Card.key
        |> Ui.fixedWidth width
        |> Ui.fixedHeight height
        |> defaultArg surface id
        |> Ui.placed (max 0 ((columns - width) / 2)) (max 0 ((lines - height) / 2))

    let overlay palette cardSurface dispatch columns lines (snapshot: ClientSnapshot) =
        match snapshot.interaction.omniPalette with
        | Some omni ->
            Some(
                Ui.scrimModal
                    (Some(fun () -> dispatch ClientAction.CloseOmniPalette))
                    (render
                        palette
                        cardSurface
                        dispatch
                        (columns, lines)
                        omni
                        (ClientChrome.frameCopyRetry palette snapshot dispatch)
                        (completion omni snapshot))
            )
        | None -> None
