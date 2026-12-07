namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

module Composer =
    open ClientState
    open ClientConversations
    open ClientRequests
    open ClientDrafts

    let private bindAction = TerminalKeys.bindAction

    let setEditor key (editor: TextEditor) (state: ClientSnapshot) =
        let previousText =
            state.interaction.editors.TryFind key
            |> Option.map _.Text
            |> Option.defaultValue ""

        let state =
            if
                key = composerKey state
                && previousText <> editor.Text
                && state.feedback.conditions.ContainsKey(localOwner state.active.target ClientOperation.ExternalEditor)
            then
                resolveLocal ClientOperation.ExternalEditor state
            else
                state

        updateEditor key (fun _ -> editor) state
        |> ComposerTray.afterEditorChange key previousText editor

    let setShellMode enabled (state: ClientSnapshot) =
        let next =
            change state.selected (fun view -> { view with shellMode = enabled }) state

        { next with
            interaction =
                { next.interaction with
                    focusIntent = FocusIntent.ComposerMode
                }
        },
        []

    let insertText part (state: ClientSnapshot) =
        let shell = shellMode state
        let key = composerKey state

        let editor = state.interaction.editor key

        let position = editor.Cursor

        let canComplete = part = "@" && ComposerTray.canOpenReference editor state

        if
            part = "!"
            && position = 0
            && not shell
            && state.interaction.historySearch.IsNone
        then
            match state.active with
            | ActiveSurface.Group _ ->
                { state with
                    feedback = localFeedback ClientOperation.GroupManagement "Available in a private session." state
                },
                []
            | ActiveSurface.Session _ -> setShellMode true state
        else
            let inserted = editor.Insert part

            let next, effects = setEditor key inserted state

            if canComplete then
                let next, opening = ComposerTray.openReference position state next
                next, effects @ opening
            else
                next, effects

    let canOpenEditor (state: ClientSnapshot) =
        canSubmitInput state && state.interaction.reference.IsNone

    let actBrowseInput direction atTopRow atBottomRow (state: ClientSnapshot) =
        match inputNavigation direction atTopRow atBottomRow state with
        | None -> state, []
        | Some(key, entries, index) ->
            let next =
                updateEditor key (fun editor -> editor.Replace(if index < 0 then "" else entries[index])) state

            if index < 0 then
                next, []
            else
                { next with
                    interaction =
                        { next.interaction with
                            historyPositions = next.interaction.historyPositions.Add(key, (entries, index))
                        }
                },
                []

    let runShell id command (state: ClientSnapshot) =
        let state = resolveLocal ClientOperation.Shell state
        let view = conversation state

        if view.session.IsSome && (selectedSession state).IsNone then
            { state with
                feedback = localFeedback ClientOperation.Shell ("Refresh chat details before running a command.") state
            },
            []
        elif String.IsNullOrEmpty(view.Workdir(state.sessions)) then
            { state with
                feedback = localFeedback ClientOperation.Shell "This Session has no workspace." state
            },
            []
        elif view.shellRunning.IsSome then
            { state with
                feedback =
                    localFeedback ClientOperation.Shell "A user command is already running in this conversation." state
            },
            []
        elif String.IsNullOrWhiteSpace command then
            state, []
        else
            let next =
                change
                    state.selected
                    (fun v ->
                        { v with
                            shellMode = true
                            shellRunning = Some id
                            shellPending = false
                        })
                    state
                |> add
                    state.selected
                    ((item ("shell:" + id) ItemKind.Shell "User shell" "" ClientItemSource.Local ItemState.Running)
                     |> fun item ->
                         { item with
                             body = ClientItemBody.Shell(ShellMetadata.Running command)
                         })

            change
                state.selected
                (fun view ->
                    { view with
                        shellHistory = command :: (List.filter ((<>) command) view.shellHistory)
                    })
                next,
            [
                ClientEffect.RunShell(state.selected, id, (view.Workdir(state.sessions)), command, view.shareShell)
            ]

    let private submitSessionComposer (state: ClientSnapshot) =
        let view = conversation state
        let key = (EditorKey.composer state.selected view.shellMode)

        let editor = state.interaction.editor key

        let text = editor.Text

        if String.IsNullOrWhiteSpace text && (view.shellMode || view.attachments.IsEmpty) then
            state, []
        elif view.shellMode then
            if view.shellRunning.IsSome then
                state, []
            else
                let id, next = requestId state

                let next, effects = runShell id text next

                if next.conversations[state.selected].shellRunning = Some id then
                    updateEditor key (fun value -> value.Replace "") next, effects
                else
                    next, effects
        else
            let id, next = requestId state

            submitDraft id state.selected key text editor.Version next

    let submit (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Group _ -> ClientGroups.post false (resolveLocal ClientOperation.GroupPost state)
        | ActiveSurface.Session _ -> submitSessionComposer state

    let private attachmentColumns columns = max 1 (columns / 22)

    let attachments columns (state: ClientSnapshot) =
        if state.activeGroup.IsSome || ClientState.shellMode state then
            []
        else
            (ClientState.conversation state).attachments
            |> List.chunkBySize (attachmentColumns columns)

    let internal controls columns (state: ClientSnapshot) =
        let shell = ClientState.shellMode state
        let view = ClientState.conversation state

        let hasText =
            not (System.String.IsNullOrWhiteSpace (ClientState.composerEditor state).Text)

        [
            if
                columns >= 40
                && ClientState.canSubmitInput state
                && state.interaction.reference.IsNone
                && not state.interaction.exiting
            then
                let sendable =
                    if shell then
                        hasText
                        && view.shellRunning.IsNone
                        && (view.session.IsNone || (ClientState.selectedSession state).IsSome)
                    else
                        (hasText || (state.activeGroup.IsNone && not view.attachments.IsEmpty))
                        && (CommandRegistry.messageReason state).IsNone

                if sendable then
                    yield (if shell then "Run" else "Send"), ClientAction.ComposerEnter

                    if state.activeGroup.IsSome && state.interaction.historySearch.IsNone then
                        yield "Send note", ClientAction.PostGroupNote

                if state.activeGroup.IsNone && ClientState.executionActive state then
                    if shell && view.shellRunning.IsSome && not view.shellPending then
                        yield "Stop", ClientAction.HandleInterrupt
                    elif
                        not shell
                        && state.connected
                        && not (ClientState.hasPendingCancel state.selected state)
                    then
                        yield "Stop", ClientAction.StopAgent
        ]

    let todos (state: ClientSnapshot) =
        match state.active with
        | ActiveSurface.Session _ ->
            ClientState.selectedSession state
            |> Option.bind _.todos
            |> Option.defaultValue []
        | ActiveSurface.Group _ -> []

    let todoVisible (state: ClientSnapshot) =
        ClientState.canSubmitInput state
        && state.interaction.reference.IsNone
        && not (ClientState.shellMode state)
        && state.interaction.historySearch.IsNone
        && (CommandRegistry.slash state).IsNone

    let layout columns rows state =
        let current = ClientState.composerEditor state

        let buttons =
            controls columns state
            |> List.sumBy (fun (label, _) -> TextWidth.measure label + 2)

        let draftRows =
            (EditorLayout.rows current.Text (max 1 (columns - buttons - 2)) true).Length

        let extraRows = max 0 (rows - 7)
        let hasShortcuts = state.interaction.shortcutsOpen
        let attachmentBudget = if hasShortcuts then max 0 (extraRows - 1) else extraRows

        let attachmentRows =
            min (min 4 attachmentBudget) (List.length (attachments columns state))

        let shortcutRows =
            if hasShortcuts then
                min (ComposerTray.shortcutHeight columns) (max 1 (extraRows - attachmentRows))
            else
                0

        let layout =
            TerminalLayout.calculate (rows - attachmentRows - shortcutRows) draftRows

        let todoRows =
            match todos state with
            | _ :: _ as items when layout.composerGapRows > 0 && todoVisible state ->
                let wanted =
                    if state.interaction.todoExpanded then
                        min 8 (items.Length + 1)
                    else
                        1

                min wanted (max 0 (layout.workRows - 4))
            | _ -> 0

        { layout with
            workRows = layout.workRows - todoRows
            todoRows = todoRows
            shortcutRows = shortcutRows
            attachmentRows = attachmentRows
            minimumRows = layout.minimumRows + attachmentRows
        }

    let starterPrompt = "What can you tell me about this workspace?"

    let showsStarter (state: ClientSnapshot) =
        let _, model, _ =
            ClientState.conversationBinding state (ClientState.conversation state)

        not state.starterDismissed
        && state.setup.IsNone
        && state.panel.IsNone
        && not (ClientState.omniPaletteVisible state)
        && (ClientState.composerEditor state).Length = 0
        && model.IsSome

    let setupEnterEligible state =
        let conversation = ClientState.conversation state

        ClientState.modelUnconfigured state
        && state.activeGroup.IsNone
        && conversation.session.IsNone
        && (ClientState.composerEditor state).Length = 0
        && conversation.attachments.IsEmpty
        && (state.interaction.attachmentRead
            |> Option.forall (fun read -> read.target <> state.selected || read.discard))
        && not (ClientState.shellMode state)
        && state.panel.IsNone
        && not (ClientState.omniPaletteVisible state)
        && (CommandRegistry.slash state).IsNone
        && not (state.interaction.shortcutsOpen)

    let private toggleTodo (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    todoExpanded = not state.interaction.todoExpanded
                }
        },
        []

    let route act finish actExitEmptyComposer event (state: ClientSnapshot) =
        let referenceOpen = state.interaction.reference.IsSome

        let thenAct action (next, effects) =
            let finished, added = act action next
            finished, effects @ added

        let setComposer editor =
            act (ClientAction.SetEditor(ClientState.composerKey state, editor)) state

        match event with
        | ClientEvent.Act ClientAction.ComposerEnter when not (canSubmitInput state) -> Some(state, [])
        | ClientEvent.Act ClientAction.ComposerEnter when setupEnterEligible state ->
            Some(act (ClientAction.OpenSetup) state)
        | ClientEvent.Act ClientAction.ComposerEnter ->
            Some(
                match CommandRegistry.slash state with
                | Some completion ->
                    match CommandCompletion.selected completion with
                    | Some suggestion -> ComposerTray.acceptSlash act suggestion state
                    | None -> act (ClientAction.Notice "No matching command. Press Esc to send literal text.") state
                | None ->
                    if state.interaction.exiting then
                        act (ClientAction.Notice "Exit is in progress; the draft has been kept.") state
                    else
                        finish submit
            )
        | ClientEvent.Act ClientAction.ComposerTab ->
            Some(
                match CommandRegistry.slash state with
                | Some completion ->
                    match CommandCompletion.selected completion with
                    | Some suggestion ->
                        let completed = "/" + suggestion.name

                        let input = (ClientState.composerEditor state).Text

                        if
                            input = completed
                            || (CommandCompletion.slashArgument input
                                |> Option.exists (fun (_, arg) -> arg <> ""))
                        then
                            ComposerTray.acceptSlash act suggestion state
                        else
                            setComposer ((TextEditor completed).MoveDocumentEnd())
                    | None -> state, []
                | None ->
                    match state.interaction.reference with
                    | Some _ ->
                        match ComposerTray.acceptReference state with
                        | Some action -> act action state
                        | None -> state, []
                    | _ -> state, [ ClientEffect.FocusNext ]
            )
        | ClientEvent.Act ClientAction.ComposerDismiss ->
            Some(
                if (CommandRegistry.slash state).IsNone then
                    act ClientAction.Escape state
                else
                    let text = (ClientState.composerEditor state).Text

                    if text = "/" then
                        setComposer (TextEditor())
                    else
                        finish (fun state -> ComposerTray.dismissSlash text state, [])
            )
        | ClientEvent.Act ClientAction.CopyComposerSelection ->
            Some(
                let editor = composerEditor state

                state,
                [
                    if editor.HasSelection then
                        ClientEffect.Copy(state.active.target, editor.SelectedText)
                ]
            )
        | ClientEvent.Act(ClientAction.PasteComposerText text) ->
            Some(
                if text.Length > 262144 then
                    act
                        (ClientAction.Notice
                            "Paste exceeds 262,144 characters. Nothing was inserted; add a file reference or paste a smaller excerpt.")
                        state
                else
                    let next, effects =
                        if referenceOpen then
                            act ClientAction.CloseComposerTray state
                        else
                            state, []

                    let before = composerEditor next
                    let editor = before.Insert(text.Replace("\r\n", "\n").Replace("\r", "\n"))

                    let commandArgument =
                        next.interaction.slashDismissed <> Some before.Text
                        && (CommandCompletion.slashArgument before.Text
                            |> Option.exists (fun (name, _) ->
                                CommandCompletion.slashArgument editor.Text |> Option.exists (fst >> (=) name)))

                    let start =
                        if editor.Text.StartsWith("/", StringComparison.Ordinal) && not commandArgument then
                            ComposerTray.dismissSlash editor.Text next, effects
                        else
                            next, effects

                    thenAct (ClientAction.SetEditor(composerKey (fst start), editor)) start
            )
        | ClientEvent.Act ClientAction.ComposerBackspace ->
            Some(
                let editor = composerEditor state

                if shellMode state && editor.Length = 0 && state.interaction.historySearch.IsNone then
                    act (ClientAction.SetShellMode false) state
                elif
                    editor.Length = 0
                    && state.activeGroup.IsNone
                    && state.interaction.historySearch.IsNone
                then
                    match (conversation state).attachments |> List.tryLast with
                    | Some image -> act (ClientAction.RemoveAttachment image.id) state
                    | None -> state, []
                else
                    setComposer (editor.DeleteBackward())
            )
        | ClientEvent.Act ClientAction.ComposerDelete ->
            Some(
                let editor = composerEditor state

                if
                    editor.Length = 0
                    && state.interaction.historySearch.IsNone
                    && state.panel.IsNone
                    && (state.activeGroup.IsSome
                        || shellMode state
                        || (conversation state).attachments.IsEmpty)
                then
                    finish actExitEmptyComposer
                else
                    setComposer (editor.DeleteForward())
            )
        | ClientEvent.Act(ClientAction.ComposerVertical(delta, textColumns)) ->
            Some(
                match CommandRegistry.slash state with
                | Some _ -> act (ClientAction.MoveSlash delta) state
                | None when referenceOpen -> finish (ComposerTray.moveReference delta)
                | None when state.interaction.historySearch.IsSome -> act (ClientAction.MovePromptSearch delta) state
                | None ->
                    let editor = composerEditor state
                    let rows = EditorLayout.rows editor.Text textColumns true
                    let row = EditorLayout.rowOf rows editor.Cursor
                    let atTopRow, atBottomRow = row = 0, row = rows.Length - 1

                    if (inputNavigation (-delta) atTopRow atBottomRow state).IsSome then
                        finish (actBrowseInput (-delta) atTopRow atBottomRow)
                    else
                        setComposer (EditorLayout.moveVertical textColumns true false delta false editor)
            )
        | ClientEvent.Act(ClientAction.TypeComposerText part) ->
            Some(
                if referenceOpen then
                    setComposer ((composerEditor state).Insert part)
                elif TerminalLayout.hasDrawer state.panel then
                    state, []
                else
                    act (ClientAction.InsertComposerText part) state
            )
        | ClientEvent.Act(ClientAction.InsertComposerText part) -> Some(finish (insertText part))
        | ClientEvent.Act(ClientAction.InsertComposerBatch text) ->
            Some(
                if TerminalLayout.hasDrawer state.panel then
                    state, []
                else
                    setComposer ((composerEditor state).Insert text)
            )
        | ClientEvent.Act(ClientAction.SetEditor(key, editor)) -> Some(finish (setEditor key editor))
        | ClientEvent.Act(ClientAction.SetShellMode enabled) -> Some(finish (setShellMode enabled))
        | ClientEvent.Act(ClientAction.ToggleTodo session) ->
            if
                (selectedSession state
                 |> Option.exists (fun selected -> selected.session = session))
                && not (todos state).IsEmpty
                && todoVisible state
            then
                Some(finish toggleTodo)
            else
                Some(state, [])
        | _ -> None

    let widget backdropActive canEmptyBack (palette: TerminalPalette) dispatch (snapshot: ClientSnapshot) =
        let shell = ClientState.shellMode snapshot
        let editor = ClientState.composerEditor snapshot

        let setEditor value =
            dispatch (ClientAction.SetEditor(ClientState.composerKey snapshot, value))

        let searching = snapshot.interaction.historySearch.IsSome

        let prompt =
            if searching then "⌕ "
            elif shell then "! "
            else "❯ "

        let promptColor =
            if searching then
                palette.Accent
            elif shell then
                palette.Attention
            else
                ClientChrome.permissionStyle palette (ClientState.permissionMode None snapshot)
                |> snd

        let configureComposer (bindings: Bindings) =
            TerminalKeys.configureEditing
                editor
                setEditor
                (fun () -> dispatch ClientAction.HandleInterrupt)
                (fun () -> dispatch ClientAction.ComposerDelete)
                (fun () -> dispatch ClientAction.ComposerDismiss)
                bindings

            if canEmptyBack then
                bindAction bindings KeyActionId.EmptySpaceBack (fun () ->
                    dispatch (ClientAction.Navigate SpatialNavigation.EmptyBack))

            bindings.Bind(KeyPress.Of Key.Backspace, fun () -> dispatch ClientAction.ComposerBackspace)

            if canOpenEditor snapshot then
                bindAction bindings KeyActionId.OpenExternalEditor (fun () -> dispatch ClientAction.OpenExternalEditor)

                if snapshot.activeGroup.IsNone && not shell then
                    bindAction bindings KeyActionId.PasteImage (fun () -> dispatch ClientAction.PasteImage)

            for key, delta in [ Key.Up, -1; Key.Down, 1 ] do
                let textColumns = max 1 (bindings.Bounds.Width - TextWidth.measure prompt)
                bindings.Bind(KeyPress.Of key, fun () -> dispatch (ClientAction.ComposerVertical(delta, textColumns)))

            bindings.Bind(KeyPress.Of Key.Tab, fun () -> dispatch ClientAction.ComposerTab)

            if
                ClientState.canChangeComposerSettings snapshot
                && editor.Length = 0
                && not (snapshot.interaction.reader snapshot.readerKey).Follow
            then
                bindings.Bind(KeyPress.Of Key.End, fun () -> dispatch ClientAction.JumpToLatest)

            if
                ClientState.canChangeComposerSettings snapshot
                && snapshot.activeGroup.IsNone
                && not shell
            then
                bindAction bindings KeyActionId.PanelPreviousControl (fun () ->
                    dispatch ClientAction.CyclePermissionMode)

            if not (ClientState.omniPaletteVisible snapshot) then
                bindAction bindings KeyActionId.PromptHistory (fun () -> dispatch ClientAction.SearchPromptHistory)

            if
                editor.Length = 0
                && not searching
                && not shell
                && snapshot.panel.IsNone
                && not (ClientState.omniPaletteVisible snapshot)
            then
                bindings.Bind(KeyPress.Of(Key.Character "?"), fun () -> dispatch (ClientAction.OpenShortcuts))

            TerminalKeys.configurePointerCopy (fun _ -> dispatch ClientAction.CopyComposerSelection) bindings

            bindings.Text <-
                Some(fun text ->
                    dispatch (ClientAction.TypeComposerText text)
                    true)

            let referenceOpen = snapshot.interaction.reference.IsSome

            if backdropActive then
                TerminalKeys.bindOptionV bindings (fun () ->
                    dispatch (ClientAction.Avatar AvatarAction.ToggleUiOverlay))

            bindings.TextBatchBoundary <-
                Some(fun part ->
                    (backdropActive && part = "√")
                    || part = "/"
                    || part = "!"
                    || part = "@"
                    || (referenceOpen && Seq.exists Char.IsWhiteSpace part))

            bindings.TextBatch <- Some(ClientAction.InsertComposerBatch >> dispatch)

            bindings.Paste <-
                Some(fun text ->
                    dispatch (ClientAction.PasteComposerText text)
                    true)

            bindAction bindings KeyActionId.ComposerSend (fun () -> dispatch ClientAction.ComposerEnter)

        Ui.editor
            {
                Editor = editor
                OnChange = setEditor
                Prompt = prompt
                PromptStyle =
                    TerminalTheme.foreground promptColor
                    |> Style.withAttributes (
                        if ClientState.composerFocused snapshot then
                            TextAttributes.Bold
                        else
                            TextAttributes.None
                    )
                ShowPlaceholderWhenFocused = searching
                Placeholder =
                    if searching then
                        "Search history…"
                    elif shell then
                        "Enter a shell command"
                    else if not snapshot.connected then
                        "Offline · reconnect to send"
                    else
                        match snapshot.activeGroup with
                        | Some view ->
                            ClientGroups.postReason snapshot view
                            |> Option.defaultValue ("Message #" + OmniPalette.safe view.snapshot.title)
                        | None -> "Message Galatea"
                Wrap = true
                Multiline = true
                MinimumRows = 1
                MaximumRows = 6
            }
        |> Ui.composerKey ComposerControl.Editor
        |> Ui.bind configureComposer
