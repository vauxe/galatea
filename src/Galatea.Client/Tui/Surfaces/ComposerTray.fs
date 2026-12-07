namespace Galatea.Tui

open System.Collections.Immutable
open System
open Galatea.Protocol
open Galatea.Terminal

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ComposerTray =
    open ClientState
    open ClientConversations
    open ClientRequests
    open ClientDrafts

    let private bindAction = TerminalKeys.bindAction

    let promptHistory state =
        let query = (composerEditor state).Text.Trim()

        inputHistory (shellMode state) state
        |> Array.rev
        |> Array.filter (fun prompt -> prompt.Contains(query, StringComparison.OrdinalIgnoreCase))

    let selectedPrompt state (prompts: string array) =
        state.interaction.historySearch
        |> Option.bind _.selected
        |> Option.bind (fun saved -> prompts |> Array.tryFindIndex ((=) saved))
        |> Option.defaultValue (prompts.Length - 1)

    let cancelPromptSearch (state: ClientSnapshot) =
        match state.interaction.historySearch with
        | None -> state
        | Some search ->
            { state with
                interaction =
                    { state.interaction with
                        composerTray = ComposerTray.None
                        editors = state.interaction.editors.Add(search.key, search.original)
                    }
            }

    let referenceMembers (state: ClientSnapshot) =
        match state.activeGroup, state.interaction.reference with
        | Some view, Some search ->
            [
                yield! view.snapshot.members |> List.filter ClientGroups.eligible |> List.map _.handle
                yield "all"
            ]
            |> List.distinct
            |> List.filter (fun handle -> handle.StartsWith(search.query, System.StringComparison.OrdinalIgnoreCase))
        | _ -> []

    let referencePaths (state: ClientSnapshot) =
        state.interaction.reference
        |> Option.bind (fun reference ->
            reference.paths
            |> Option.map (
                List.filter (fun path -> path.Contains(reference.query, StringComparison.OrdinalIgnoreCase))
            ))
        |> Option.defaultValue []
        |> List.map (fun path ->
            match state.activeGroup with
            | Some group when
                path.Equals("all", System.StringComparison.OrdinalIgnoreCase)
                || (group.snapshot.members
                    |> List.exists (fun member_ ->
                        member_.handle.Equals(path, System.StringComparison.OrdinalIgnoreCase)))
                ->
                "./" + path
            | _ -> path)

    let referenceCandidates state =
        List.distinct (referenceMembers state @ referencePaths state)

    let setTray tray (state: ClientSnapshot) =
        if tray = state.interaction.composerTray then
            state
        else
            { state with
                interaction =
                    { state.interaction with
                        composerTray = tray
                    }
            }

    let referenceSelected (state: ClientSnapshot) =
        let candidates = referenceCandidates state

        state.interaction.reference
        |> Option.bind _.selected
        |> Option.filter (fun path -> List.contains path candidates)
        |> Option.orElseWith (fun () -> List.tryHead candidates)

    let acceptReference (state: ClientSnapshot) =
        state.interaction.reference
        |> Option.bind (fun reference ->
            referenceSelected state
            |> Option.map (fun path -> ClientAction.CompleteReference(reference.queryId, path)))

    let private panelScope (state: ClientSnapshot) = state.panel |> Option.map _.scope

    let private currentReference queryId (state: ClientSnapshot) =
        state.interaction.reference
        |> Option.filter (fun reference ->
            reference.queryId = queryId
            && reference.target = state.active.target
            && reference.workdir = ((conversation state).Workdir(state.sessions))
            && reference.panelScope = panelScope state
            && not (omniPaletteVisible state))

    let selectReference queryId path state =
        match currentReference queryId state with
        | Some reference when List.contains path (referenceCandidates state) ->
            setTray (ComposerTray.Reference { reference with selected = Some path }) state, []
        | _ -> state, []

    let moveReference delta state =
        let candidates = referenceCandidates state

        match state.interaction.reference, referenceSelected state with
        | Some reference, Some path ->
            let index = List.findIndex ((=) path) candidates

            let next =
                ((index + delta) % candidates.Length + candidates.Length) % candidates.Length

            selectReference reference.queryId candidates[next] state
        | _ -> state, []

    let private searchPaths delayMs query reference state =
        let id, state = requestId state

        let next =
            setTray
                (ComposerTray.Reference
                    { reference with
                        queryId = id
                        query = query
                        searching = true
                    })
                state

        next, [ ClientEffect.SearchPaths(id, reference.workdir, query, delayMs) ]

    let pathsFound id paths state =
        match currentReference id state with
        | Some reference ->
            setTray
                (ComposerTray.Reference
                    { reference with
                        paths = Some paths
                        searching = false
                    })
                state,
            []
        | _ -> state, []

    let refreshReference state =
        match state.interaction.reference with
        | Some reference -> searchPaths 0 reference.query reference state
        | None -> state, []

    let private referenceQuery start (editor: TextEditor) =
        if editor.Cursor <= start || start >= editor.Length || editor.Text[start] <> '@' then
            None
        else
            let query = editor.Text.Substring(start + 1, editor.Cursor - start - 1)

            if query |> Seq.exists Char.IsWhiteSpace then
                None
            else
                Some query

    let private closeReference (reference: ReferenceState) state =
        let next = setTray ComposerTray.None state

        match reference.focusReturn with
        | Some focus when panelScope state = reference.panelScope ->
            { next with
                interaction =
                    { next.interaction with
                        focusIntent = FocusIntent.Return(focus, true)
                    }
            }
        | _ -> next

    let afterEditorChange key previousText (editor: TextEditor) (next: ClientSnapshot) =
        let next =
            match next.interaction.historySearch with
            | Some search when search.key = key && previousText <> editor.Text ->
                let prompts = promptHistory next
                let selected = prompts |> Array.tryItem (selectedPrompt next prompts)

                { next with
                    interaction =
                        { next.interaction with
                            composerTray = ComposerTray.HistorySearch { search with selected = selected }
                        }
                }
            | _ -> next

        let next =
            if previousText = editor.Text then
                next
            else
                { next with
                    interaction =
                        { next.interaction with
                            composerTray =
                                match next.interaction.composerTray with
                                | ComposerTray.Slash _ -> ComposerTray.None
                                | tray -> tray
                            slashDismissed =
                                if editor.Text.StartsWith("/", StringComparison.Ordinal) then
                                    next.interaction.slashDismissed |> Option.filter ((=) editor.Text)
                                else
                                    None
                        }
                }

        match next.interaction.reference with
        | Some reference when key = composerKey next ->
            match referenceQuery reference.start editor with
            | None -> closeReference reference next, []
            | Some query when reference.query = query -> next, []
            | Some query -> searchPaths 120 query reference next
        | _ -> next, []


    let canOpenReference (editor: TextEditor) (state: ClientSnapshot) =
        let position = editor.Cursor
        let before = editor.Text.Substring(0, position)

        state.interaction.historySearch.IsNone
        && not (TerminalLayout.hasDrawer state.panel)
        && not editor.HasSelection
        && not (shellMode state)
        && (position = 0 || Char.IsWhiteSpace before[before.Length - 1])
        && before.Split("```").Length % 2 = 1
        && before.Split('`').Length % 2 = 1

    let openReference position (before: ClientSnapshot) (next: ClientSnapshot) =
        let reference =
            {
                target = next.active.target
                panelScope = panelScope next
                focusReturn = next.panel |> Option.map (fun _ -> before.focusOrigin)
                start = position
                workdir = ((conversation next).Workdir(next.sessions))
                queryId = ""
                query = ""
                paths = None
                searching = true
                selected = None
            }

        let next, opening = searchPaths 0 "" reference next

        let next =
            if reference.focusReturn.IsSome then
                { next with
                    interaction =
                        { next.interaction with
                            focusIntent = FocusIntent.Composer
                        }
                }
            else
                next

        next, opening

    let private completeReference setEditor queryId path state =
        match currentReference queryId state with
        | Some reference when List.contains path (referenceCandidates state) ->
            let key = composerKey state
            let editor = state.interaction.editor key

            match referenceQuery reference.start editor with
            | Some query when query = reference.query ->
                let completed =
                    ((editor.SetCursor reference.start).SetCursor(editor.Cursor, true)).Insert("@" + path + " ")

                setEditor key completed (closeReference reference state)
            | _ -> state, []
        | _ -> state, []

    let shortcutsKey = "help:help:display"

    let openShortcuts (state: ClientSnapshot) =
        let state = cancelPromptSearch state

        if state.interaction.shortcutsOpen then
            state, []
        else
            let origin =
                FocusReturns.omni state.interaction.focusReturns
                |> Option.defaultValue state.focusOrigin

            let next = setTray ComposerTray.Shortcuts state
            let terminal = next.interaction.terminal

            { next with
                interaction =
                    { next.interaction with
                        terminal =
                            { terminal with
                                View = terminal.View.WithScroll(shortcutsKey, 0)
                            }
                        focusIntent =
                            FocusIntent.Return(
                                {
                                    key = Some shortcutsKey
                                    region = FocusRegion.Panel
                                },
                                false
                            )
                        focusReturns =
                            { next.interaction.focusReturns with
                                shortcuts = Some origin
                            }
                    }
            },
            []

    let closeTray (state: ClientSnapshot) =
        match state.interaction.composerTray with
        | ComposerTray.HistorySearch _ -> cancelPromptSearch state
        | ComposerTray.Reference reference -> closeReference reference state
        | ComposerTray.Shortcuts ->
            let next = setTray ComposerTray.None state
            let returns = next.interaction.focusReturns

            { next with
                interaction =
                    { next.interaction with
                        focusIntent =
                            returns.shortcuts
                            |> Option.map (fun focus -> FocusIntent.Return(focus, true))
                            |> Option.defaultValue FocusIntent.Composer
                        focusReturns = { returns with shortcuts = None }
                    }
            }
        | ComposerTray.Slash _ ->
            let next = setTray ComposerTray.None state

            { next with
                interaction =
                    { next.interaction with
                        slashDismissed = Some((composerEditor state).Text)
                    }
            }
        | _ -> setTray ComposerTray.None state

    let reconcile (before: ClientSnapshot) (state: ClientSnapshot) =
        let ownerChanged =
            before.active <> state.active || composerKey before <> composerKey state

        let panelChanged =
            (before.panel |> Option.map _.scope) <> (state.panel |> Option.map _.scope)

        let modal = omniPaletteVisible state

        match state.interaction.composerTray with
        | ComposerTray.HistorySearch _ when ownerChanged || modal || state.panel.IsSome -> cancelPromptSearch state
        | ComposerTray.Reference _ when ownerChanged || modal || panelChanged -> setTray ComposerTray.None state
        | ComposerTray.Reference reference when reference.workdir <> ((conversation state).Workdir(state.sessions)) ->
            closeTray state
        | ComposerTray.Shortcuts when not ownerChanged && not panelChanged && not modal ->
            match state.interaction.focusIntent with
            | FocusIntent.Return(focus, preserve) when
                focus.region = FocusRegion.Panel && focus.key <> Some shortcutsKey
                ->
                { state with
                    interaction =
                        { state.interaction with
                            focusIntent =
                                FocusIntent.Return(
                                    {
                                        key = Some shortcutsKey
                                        region = FocusRegion.Panel
                                    },
                                    preserve
                                )
                            focusReturns =
                                { state.interaction.focusReturns with
                                    shortcuts = Some focus
                                }
                        }
                }
            | _ -> state
        | ComposerTray.Shortcuts when ownerChanged || panelChanged ->
            let next = setTray ComposerTray.None state

            { next with
                interaction =
                    { next.interaction with
                        focusReturns =
                            { next.interaction.focusReturns with
                                shortcuts = None
                            }
                    }
            }
        | _ -> state

    let visiblePanel (state: ClientSnapshot) =
        if state.interaction.shortcutsOpen || state.interaction.reference.IsSome then
            None
        else
            state.panel

    let syncSlash state =
        match state.interaction.composerTray, CommandRegistry.slash state with
        | ComposerTray.None, Some _ -> setTray (ComposerTray.Slash 0) state
        | ComposerTray.Slash _, None -> setTray ComposerTray.None state
        | _ -> state

    let shortcutEntries =
        let keys actions =
            actions |> List.collect ClientKeys.keysFor |> String.concat " / "

        let key action = keys [ action ]
        let dismiss = key KeyActionId.PanelDismiss

        [
            "Commands & modes",
            [
                "/", "commands"
                "@", "files & members"
                "!", "shell"
                "?", "shortcuts"
                key KeyActionId.OmniPalette, "palette"
                key KeyActionId.OpenModelPicker, "switch model"
                key KeyActionId.PanelPreviousControl, "mode / previous"
                dismiss, "dismiss / stop"
                dismiss + " " + dismiss, "rewind prompt"
            ]
            "Navigation",
            [
                keys [ KeyActionId.SpaceBack; KeyActionId.EmptySpaceBack ] + " (empty)", "back / Hub"
                key KeyActionId.SpaceForward, "open / child"
                keys [ KeyActionId.SpacePrevious; KeyActionId.SpaceNext ], "siblings"
                key KeyActionId.PanelNextControl, "complete / next"
                "Up / Down", "move / recall"
                "Left / Right", "move / tree"
            ]
            "Editing",
            [
                key KeyActionId.ComposerSend, "send / run"
                key KeyActionId.ComposerNewline, "newline"
                key KeyActionId.ComposerInterrupt, "stop / clear / exit"
                key KeyActionId.ComposerExit, "exit / delete"
                keys [ KeyActionId.ComposerStartLine; KeyActionId.ComposerEndLine ], "line ends"
                "Home / End", "line ends"
                keys
                    [
                        KeyActionId.ComposerDeleteBefore
                        KeyActionId.ComposerDeleteAfter
                        KeyActionId.ComposerDeleteWord
                    ],
                "delete left/right/word"
                "Alt+B / Alt+F", "move by word"
                "Ctrl+Left / Ctrl+Right", "move by word"
                "Backspace / Delete", "delete (Ctrl: by word)"
                "Shift+Arrows", "extend selection"
                key KeyActionId.ComposerUndo, "undo"
                key KeyActionId.OpenExternalEditor, "edit in $EDITOR"
                key KeyActionId.PromptHistory, "prompt history"
                key KeyActionId.PasteImage, "paste image"
            ]
            "Reading & stage",
            [
                "End", "latest"
                key KeyActionId.ConversationSelect, "select text"
                "Enter", "toggle detail"
                "PageUp / PageDown", "page"
                "Ctrl+Home / Ctrl+End", "top / bottom"
                key KeyActionId.ToggleUiOverlay, "hide/show UI"
                "m / c / r", "display / color / reset PMX"
                "Tab (stage)", "framing / next character"
            ]
        ]

    let private shortcutGrid columns headingStyle keyStyle =
        let count = TerminalLayout.shortcutColumns columns
        let pack = if count = 1 then Ui.vertical else Ui.flow
        let laneWidth = max 1 (columns / count - 1)
        let lanes = Array.create count (0, [])

        for heading, entries in shortcutEntries do
            let group =
                Ui.vertical
                    [
                        Ui.spans Wrap [ [ Ui.span heading headingStyle ] ]
                        entries
                        |> List.map (fun (key, description) ->
                            Ui.spans Wrap [ [ Ui.span key keyStyle; Ui.span (" " + description) Style.Default ] ]
                            |> Ui.pad 0 1 0 0)
                        |> pack
                    ]

            let lane = Array.minBy (fun index -> fst lanes[index]) [| 0 .. count - 1 |]
            let height, groups = lanes[lane]
            lanes[lane] <- height + UiMeasure.height group laneWidth, group :: groups

        lanes
        |> Array.map (fun (_, groups) -> Ui.vertical (List.rev groups) |> Ui.pad 0 1 0 0 |> Ui.fillWidth)
        |> Array.toList
        |> Ui.horizontal

    let shortcutHeight columns =
        UiMeasure.height (shortcutGrid columns Style.Default Style.Default) columns + 1

    let acceptSlash act action (state: ClientSnapshot) =
        let setComposer editor =
            act (ClientAction.SetEditor(composerKey state, editor)) state

        let thenAct action (next, effects) =
            let finished, added = act action next
            finished, effects @ added

        match action.disabledReason with
        | Some reason -> act (ClientAction.Notice reason) state
        | None when action.action = ClientAction.AskSideQuestion "" ->
            setComposer ((TextEditor "/btw ").MoveDocumentEnd())
        | None -> setComposer (TextEditor()) |> thenAct action.action

    let dismissSlash text (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    composerTray = ComposerTray.None
                    slashDismissed = Some text
                }
        }

    let route act finish setEditor event (state: ClientSnapshot) =
        let referenceOpen = state.interaction.reference.IsSome

        let thenAct action (next, effects) =
            let finished, added = act action next
            finished, effects @ added

        match event with
        | ClientEvent.Act(ClientAction.TypeComposerText _ | ClientAction.InsertComposerText _ | ClientAction.InsertComposerBatch _ | ClientAction.PasteComposerText _ | ClientAction.SetEditor _ | ClientAction.ComposerBackspace | ClientAction.ComposerDelete | ClientAction.ComposerVertical _ | ClientAction.OpenExternalEditor as action) when
            state.interaction.shortcutsOpen
            ->
            Some(
                let dismissed = act ClientAction.CloseComposerTray state

                if state.panel.IsNone then
                    dismissed |> thenAct action
                else
                    dismissed
            )
        | ClientEvent.Act(ClientAction.ComposerEnter | ClientAction.ComposerTab | ClientAction.Escape | ClientAction.ComposerDismiss | ClientAction.HandleInterrupt | ClientAction.DismissOrInterrupt) when
            state.interaction.shortcutsOpen && not (omniPaletteVisible state)
            ->
            Some(act ClientAction.CloseComposerTray state)
        | ClientEvent.Act(ClientAction.Escape | ClientAction.ComposerDismiss | ClientAction.HandleInterrupt | ClientAction.DismissOrInterrupt) when
            referenceOpen && not (omniPaletteVisible state)
            ->
            Some(act ClientAction.CloseComposerTray state)
        | ClientEvent.Act ClientAction.OpenShortcuts -> Some(finish openShortcuts)
        | ClientEvent.Act ClientAction.CloseComposerTray -> Some(finish (fun state -> closeTray state, []))
        | ClientEvent.Act(ClientAction.SelectReference(id, path)) -> Some(finish (selectReference id path))
        | ClientEvent.Act(ClientAction.AcceptSlash action) ->
            Some(
                CommandRegistry.slash state
                |> Option.bind (CommandRegistry.choice (Some action))
                |> Option.map (fun suggestion -> acceptSlash act suggestion state)
                |> Option.defaultValue (state, [])
            )
        | ClientEvent.Act(ClientAction.Escape | ClientAction.ComposerDismiss | ClientAction.HandleInterrupt) when
            state.interaction.historySearch.IsSome
            ->
            Some(finish (fun state -> cancelPromptSearch state, []))
        | ClientEvent.Act ClientAction.SearchPromptHistory ->
            Some(
                match state.interaction.historySearch with
                | Some _ -> act (ClientAction.MovePromptSearch -1) state
                | None when state.panel.IsNone && state.activeGroup.IsNone ->
                    finish (fun state ->
                        let key = composerKey state
                        let original = composerEditor state
                        let next = updateEditor key (fun _ -> TextEditor()) state
                        let selected = inputHistory (shellMode state) state |> Array.tryHead

                        { next with
                            interaction =
                                { next.interaction with
                                    composerTray =
                                        ComposerTray.HistorySearch
                                            {
                                                key = key
                                                original = original
                                                selected = selected
                                            }
                                }
                        },
                        [])
                | None -> state, []
            )
        | ClientEvent.Act(ClientAction.MovePromptSearch delta) ->
            Some(
                finish (fun state ->
                    let prompts = promptHistory state
                    let index = max 0 (min (prompts.Length - 1) (selectedPrompt state prompts + delta))

                    match state.interaction.historySearch with
                    | Some search ->
                        setTray
                            (ComposerTray.HistorySearch
                                { search with
                                    selected = Array.tryItem index prompts
                                })
                            state,
                        []
                    | None -> state, [])
            )
        | ClientEvent.Act ClientAction.ComposerEnter when state.interaction.historySearch.IsSome ->
            Some(act (ClientAction.UsePromptHistory None) state)
        | ClientEvent.Act(ClientAction.UsePromptHistory target) ->
            Some(
                match state.interaction.historySearch with
                | Some search ->
                    let prompts = promptHistory state

                    let chosen =
                        match target with
                        | Some prompt -> prompts |> Array.tryFind ((=) prompt)
                        | None -> prompts |> Array.tryItem (selectedPrompt state prompts)

                    match chosen with
                    | Some prompt ->
                        let restored = cancelPromptSearch state

                        let next, effects =
                            act (ClientAction.SetEditor(search.key, search.original.Replace prompt)) restored

                        dismissSlash prompt next, effects
                    | None -> state, []
                | None -> state, []
            )
        | ClientEvent.Act ClientAction.ComposerEnter when referenceOpen ->
            Some(
                match acceptReference state with
                | Some action -> act action state
                | None -> finish refreshReference
            )
        | ClientEvent.Act(ClientAction.MoveSlash delta) when (CommandRegistry.slash state).IsSome ->
            Some(
                finish (fun state ->
                    let index =
                        match state.interaction.composerTray with
                        | ComposerTray.Slash index -> index
                        | _ -> 0

                    setTray (ComposerTray.Slash(index + delta)) state, [])
            )
        | ClientEvent.Act(ClientAction.CompleteReference(id, path)) ->
            Some(finish (completeReference setEditor id path))
        | ClientEvent.PathsFound(id, paths) -> Some(finish (pathsFound id paths))
        | _ -> None

    let historyView (palette: TerminalPalette) surface columns available snapshot dispatch =
        let prompts = promptHistory snapshot
        let selected = selectedPrompt snapshot prompts
        let rows = max 1 (min available (min 6 prompts.Length))
        let first = max 0 (selected - rows + 1)
        let width = max 1 columns

        Ui.canvas
            {
                Measure = fun _ -> rows
                Focusable = false
                Draw =
                    fun painter ->
                        painter.FillAll(TerminalTheme.canvasStyle palette painter)

                        if prompts.Length = 0 then
                            painter.Write(2, 0, "No matching prompts.", TerminalTheme.foreground palette.Muted)
                            |> ignore
                        else
                            for y = 0 to rows - 1 do
                                let index = first + y

                                if index < prompts.Length then
                                    painter.Write(
                                        0,
                                        y,
                                        (if index = selected then "❯ " else "  "),
                                        TerminalTheme.foreground palette.Accent
                                    )
                                    |> ignore

                                    painter.Write(
                                        2,
                                        y,
                                        ClientChrome.singleLine prompts[index] |> ClientChrome.abbreviate (width - 2),
                                        TerminalTheme.foreground palette.Foreground
                                        |> Style.withAttributes (
                                            if index = selected then
                                                TextAttributes.Bold
                                            else
                                                TextAttributes.None
                                        )
                                    )
                                    |> ignore
            }
        |> Ui.fixedHeight rows
        |> Ui.key "history.tray"
        |> Ui.pointerRows
            [
                for index = first to min (prompts.Length - 1) (first + rows - 1) do
                    Some prompts[index]
            ]
        |> Ui.bind (fun bindings ->
            bindings.Click <-
                Some(fun args ->
                    let index = first + args.LocalRow

                    if args.LocalRow >= 0 && args.LocalRow < rows && index < prompts.Length then
                        dispatch (ClientAction.UsePromptHistory(Some prompts[index])))

            bindings.Wheel <-
                Some(fun delta _ -> dispatch (ClientAction.MovePromptSearch(if delta < 0 then -1 else 1))))
        |> Ui.fixedWidth width
        |> defaultArg surface id
        |> Ui.placed 0 (max 0 (available - rows))

    let slashView (palette: TerminalPalette) surface columns available top completion onAccept onMove =
        let width = max 1 columns

        let rows =
            max 1 (min available (min 8 (max 1 (CommandCompletion.matches completion).Length)))

        CommandResults.canvas palette true width rows completion onAccept onMove
        |> Ui.key "slash.tray"
        |> Ui.fixedWidth width
        |> defaultArg surface id
        |> Ui.placed 0 (max 0 (top - rows))

    let shortcutView (palette: TerminalPalette) columns height (state: ClientSnapshot) dispatch =
        let dismiss () = dispatch ClientAction.CloseComposerTray
        let close = ClientChrome.hintControl palette "help:escape" "Esc Close" dismiss

        let width =
            if height = 1 then
                max 1 (columns - UiMeasure.width close)
            else
                columns

        let bodyRows = max 1 (height - 1)

        let grid =
            shortcutGrid
                width
                (TerminalTheme.foreground palette.SecondaryAccent
                 |> Style.withAttributes TextAttributes.Bold)
                (TerminalTheme.foreground palette.Accent)

        let content =
            (if UiMeasure.height grid width > bodyRows then
                 Ui.scroll grid
             else
                 grid)
            |> Ui.key shortcutsKey
            |> Ui.focusable
            |> Ui.fixedHeight bodyRows

        (if height > 1 then
             Ui.vertical [ content; close ]
         else
             Ui.horizontal [ content |> Ui.fillWidth; close ])
        |> Ui.inRegion FocusRegion.Panel
        |> Ui.focusScope
        |> Ui.fixedHeight height
        |> Ui.bind (fun bindings ->
            let editor = ClientState.composerEditor state

            let change value =
                dispatch (ClientAction.SetEditor(ClientState.composerKey state, value))

            TerminalKeys.configureEditing editor change dismiss dismiss dismiss bindings

            for press, edit in
                [
                    Key.Backspace, (fun () -> editor.DeleteBackward())
                    Key.Delete, (fun () -> editor.DeleteForward())
                    Key.Left, (fun () -> editor.MoveLeft())
                    Key.Right, (fun () -> editor.MoveRight())
                    Key.Home, (fun () -> editor.MoveLineStart())
                    Key.End, (fun () -> editor.MoveLineEnd())
                ] do
                bindings.Bind(KeyPress.Of press, fun () -> change (edit ()))

            TerminalKeys.bindAction bindings KeyActionId.ComposerSend dismiss

            TerminalKeys.bindAction bindings KeyActionId.OpenExternalEditor (fun () ->
                dispatch ClientAction.OpenExternalEditor)

            bindings.Text <-
                Some(fun text ->
                    dispatch (ClientAction.TypeComposerText text)
                    true)

            bindings.Paste <-
                Some(fun text ->
                    dispatch (ClientAction.PasteComposerText text)
                    true))

    let referenceView (palette: TerminalPalette) width (reference: ReferenceState) (state: ClientSnapshot) dispatch =
        let text = Ui.wrapped
        let candidates = referenceCandidates state
        let selected = referenceSelected state
        let group = state.activeGroup.IsSome

        let rows =
            if group then
                let members = referenceMembers state

                let paths =
                    referencePaths state
                    |> List.filter (fun path -> not (List.contains path members))

                [
                    if not members.IsEmpty then
                        yield ("Members", None)

                        for handle in members do
                            yield "@" + handle, Some handle
                    if not paths.IsEmpty then
                        yield ("Paths", None)

                        for path in paths do
                            yield path, Some path
                ]
            else
                candidates |> List.map (fun path -> path, Some path)

        let token index =
            rows |> List.tryItem index |> Option.bind snd

        let keys action =
            ClientKeys.keysFor action |> String.concat "/"

        let action = if candidates.IsEmpty then " refresh" else " insert"

        [
            yield
                (text (
                    (if group then "References · " else "Paths · ")
                    + keys KeyActionId.ComposerSend
                    + action
                    + " · "
                    + keys KeyActionId.PanelDismiss
                    + " close"
                ))

            if candidates.IsEmpty then
                if reference.paths.IsNone || reference.searching then
                    yield (text "Searching paths…")
                else
                    yield (text "No matching paths")

            yield
                (Ui.listBox
                    {
                        Items = Seq.map fst rows |> ImmutableArray.CreateRange
                        StyledRanges = Map.empty
                        ValueColumns =
                            rows
                            |> Seq.map (fun (label, token) ->
                                if Some label = token then
                                    Some(0, ListValueTone.Styled(TerminalTheme.foreground palette.EditedFile))
                                else
                                    None)
                            |> ImmutableArray.CreateRange
                        SectionHeaders =
                            rows
                            |> List.indexed
                            |> List.choose (fun (i, (_, token)) -> if token.IsNone then Some i else None)
                            |> Set.ofList
                        Dividers = Set.empty
                        ActivateOnClick = true
                        ActiveWhenUnfocused = true
                        ViewKey = Some "reference:completion"
                        Selected =
                            rows
                            |> List.tryFindIndex (fun (_, token) -> token.IsSome && token = selected)
                            |> Option.defaultValue 0
                        OnFocus =
                            fun index ->
                                token index
                                |> Option.iter (fun path ->
                                    dispatch (ClientAction.SelectReference(reference.queryId, path)))
                        OnActivate =
                            fun index ->
                                token index
                                |> Option.iter (fun path ->
                                    dispatch (ClientAction.CompleteReference(reference.queryId, path)))
                    }
                 |> Ui.pointerRows (List.map snd rows)
                 |> Ui.key ("reference:completion")
                 |> Ui.fixedHeight (max 1 (min (if group then 8 else 6) rows.Length)))

        ]
        |> Ui.vertical
        |> Ui.scroll
        |> Ui.key "reference:scroll"
        |> Ui.fillHeight
        |> fun body ->
            let close =
                ClientChrome.hintControl palette "reference:escape" "Esc Back" (fun () ->
                    dispatch ClientAction.CloseComposerTray)

            let retry = ClientChrome.frameCopyRetry palette state dispatch
            let controls = close :: Option.toList retry

            Ui.vertical
                [
                    body
                    if List.sumBy UiMeasure.width controls <= width then
                        Ui.horizontal controls |> Ui.fixedHeight 1
                    else
                        Ui.flow controls
                ]

    let overlays palette (layout: TerminalLayout) columns lines cardSurface scrim snapshot dispatch =
        if snapshot.interaction.historySearch.IsSome then
            [
                Ui.layer (historyView palette cardSurface columns layout.workRows snapshot dispatch)
            ]
        else
            match (if lines >= 6 then CommandRegistry.slash snapshot else None) with
            | Some slashComp ->
                [
                    Ui.layer (
                        slashView
                            palette
                            cardSurface
                            columns
                            layout.workRows
                            layout.workRows
                            slashComp
                            (ClientAction.AcceptSlash >> dispatch)
                            (ClientAction.MoveSlash >> dispatch)
                    )
                ]
            | None ->
                match snapshot.interaction.reference with
                | Some reference ->
                    let popup = referenceView palette (max 1 (columns - 2)) reference snapshot dispatch

                    let height = min (max 1 layout.workRows) (UiMeasure.height popup (columns - 2) + 2)
                    let top = max 0 (layout.workRows - height)

                    [
                        Ui.layer (
                            Ui.placed
                                1
                                top
                                (Ui.paint Style.Default popup
                                 |> Ui.fixedWidth (max 1 (columns - 2))
                                 |> Ui.fixedHeight height
                                 |> scrim)
                        )
                    ]
                | None -> []
