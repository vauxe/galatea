namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal
open TerminalClientRuntime

module internal TerminalClientView =

    let private safe (text: string) =
        text
        |> Seq.filter (fun c -> not (Char.IsControl c) || c = '\n' || c = '\t')
        |> Seq.toArray
        |> String

    let private bind = TerminalKeys.bind

    let private regionStart (name: FocusRegion) (target: FocusTarget) =
        target.Region = name.key && (name <> FocusRegion.Composer || target.IsEditor)

    let private configureEditing = TerminalKeys.configureEditing


    /// A prepared frame keeps its snapshot while input callbacks read the current run.
    type PreparedFrame(host: ClientRun, snapshot: ClientSnapshot) =
        let conversation = ClientState.conversation snapshot
        let editor = host.CurrentEditor()
        let columns, lines = (let struct (w, h) = host.Device.Size in max 1 w, max 1 h)
        let avatarRows = host.AvatarHeight columns lines
        let lines = lines - avatarRows

        let editorKey = host.CurrentEditorKey()
        let setEditor = host.SetEditor editorKey

        let mutable commandChoices: CommandSuggestion list = []

        let completion () =
            let current = host.EditorFor editorKey

            let saved =
                host.State.interaction.completions.TryFind editorKey
                |> Option.defaultWith (fun () -> CommandCompletion())

            saved.Update(current.Text, current.Cursor, commandChoices)

        let changeCompletion change =
            host.Act(ClientAction.SetCompletion(editorKey, change (completion ())))


        let completionVisible () =
            ClientComposer.completionVisible host.State

        let canOpenSessionsFromComposer () =
            ClientComposer.canOpenSessions host.State

        let readerKey = ReaderKey.Conversation snapshot.selected

        let reader = host.ReaderFor readerKey
        let activeRegion = (ClientNavigation.origin snapshot).region
        let setReader = host.SetReader readerKey
        let jump = ClientComposer.jumpVisible snapshot

        let layout = ClientComposer.layout columns lines snapshot

        let composerTop =
            layout.workRows
            + layout.composerGapRows
            + (if conversation.references.IsEmpty then 0 else 1)
            + (if conversation.shellMode then 1 else 0)
            + (if jump then 1 else 0)

        let bindAction bindings name callback =
            for chord in ClientKeys.keysFor name do
                bind bindings chord callback

        let context id =
            let reader = host.ReaderFor readerKey

            let item = conversation.items.TryFind id

            let text =
                if reader.SelectedText <> "" then
                    reader.SelectedText
                elif item |> Option.exists (fun entry -> entry.kind = ItemKind.Tool) then
                    match reader.Entries |> List.tryFind (fun entry -> entry.id = id) with
                    | Some entry ->
                        let displayed =
                            TranscriptState()
                                .SetEntries([ { entry with expanded = true } ])
                                .BeginSelection({ entryId = id; offset = 0 })
                                .ExtendSelection(
                                    { entryId = id
                                      offset = entry.text.Length }
                                )

                        displayed.SelectedText
                    | None -> ""
                else
                    item |> Option.map _.text |> Option.defaultValue ""

            (host.Panels()).SetContext(id, text, reader.SelectedText <> "")

            host.Act(
                ClientAction.UpdatePanel(
                    PanelOwner.Conversation(host.State.selected),
                    PanelAction.SetCodeBlock reader.CodeBlockAtCursor
                )
            )

            host.Act(ClientAction.OpenPanel PanelKind.Item)

        let button key label action =
            Ui.button label action |> Ui.key key |> Ui.bind (TerminalKeys.configureControl)

        let dismissInteraction () =
            if completionVisible () then
                changeCompletion (fun value -> value.Dismiss())
                true
            else
                host.DismissPanel()

        let exitShell () =
            host.Act(ClientAction.SetShellMode false)
            host.Focus FocusRegion.Composer

        let escape () =
            if dismissInteraction () then
                ()
            elif
                reader.Selection.IsSome
                && (not conversation.readerVisible || activeRegion = FocusRegion.Conversation)
            then
                setReader (reader.ClearSelection())
            elif conversation.readerVisible then
                if not ((host.Panels()).ClearReaderSelection(host.State.selected)) then
                    host.Act ClientAction.CloseReader

            elif
                host.State.interaction.searchReturn
                |> Option.exists (fun (target, _, _, _) -> target = host.State.selected)
            then
                host.ReturnToSearch()
            elif not (ClientComposer.focused host.State) then
                host.Focus FocusRegion.Composer
            elif host.ExecutionActive() then
                host.Act ClientAction.Interrupt
            elif (ClientState.conversation host.State).shellMode then
                exitShell ()
            elif ClientState.canBacktrack host.State then
                host.Act ClientAction.BacktrackEscape
            else
                host.Focus FocusRegion.Composer

        let conversationWidget =
            ConversationView.element
                "conversation"
                host.Palette
                (fun () -> host.ReaderFor readerKey)
                setReader
                host.Copy
                (fun () -> host.Act(ClientAction.CopySelection readerKey))
                (ClientAction.ToggleDetails >> host.Act)
                (fun () ->
                    if conversation.cursor.IsSome then
                        host.Act(ClientAction.LoadHistory(conversation.cursor, None)))
                (fun target ->
                    if host.State.selected = snapshot.selected then
                        host.OpenLink target)
                (fun () ->
                    host.App
                    |> Option.iter (fun current -> current.FocusWhere(regionStart FocusRegion.Composer)))
                (fun bindings ->
                    TerminalKeys.configureNavigation bindings
                    bindings.Remove(KeyPress.Of Key.Space)
                    bindings.Remove(KeyPress.Of Key.Escape)

                    bindAction bindings KeyActionId.ConversationSelect (fun () ->
                        setReader (
                            ((host.ReaderFor readerKey).Layout(bindings.Bounds.Width, bindings.Bounds.Height))
                                .ToggleKeyboardSelection()
                        ))

                    bindAction bindings KeyActionId.PanelDismiss escape

                    if reader.Selection.IsSome then
                        bindAction bindings KeyActionId.ConversationClearSelection (fun () ->
                            setReader ((host.ReaderFor readerKey).ClearSelection())))
            |> Ui.region FocusRegion.Conversation.key
            |> Ui.fill

        let exitEmptyComposer () =
            let recoveredWork =
                host.State.recoveredDrafts
                |> Map.exists (fun _ draft -> draft.admission <> AdmissionState.Accepted)

            let retainedWork =
                host.State.retainedNewerDrafts
                |> Map.exists (fun _ draft -> draft.editor.Length > 0 || not draft.references.IsEmpty)

            let pendingHistoryChange =
                host.State.pending
                |> Map.exists (fun _ pending ->
                    match pending.request with
                    | Request.Control(_, ControlRequest.Rewind _)
                    | Request.Control(_, ControlRequest.Fork _) -> true
                    | _ -> false)

            if recoveredWork || retainedWork || pendingHistoryChange then
                host.Act(
                    ClientAction.Notice(
                        if pendingHistoryChange then
                            "Unconfirmed history changes remain. Confirm them before exiting, or use /quit."
                        else
                            "Recovered drafts remain. Review them before exiting, or use /quit."
                    )
                )

                host.Act(ClientAction.OpenPanel PanelKind.Notice)
            elif
                host.State.workView = ClientWorkView.Conversation
                && not (ClientState.conversation host.State).readerVisible
                && (ClientState.conversation host.State).references.IsEmpty
                && not (ClientState.hasPendingCapture host.State.selected host.State)
            then
                host.Act ClientAction.Quit
            else
                host.Act(
                    ClientAction.Notice "Unsent references remain. Send or remove them before exiting, or use /quit."
                )

        let interrupt () =
            let active = host.CurrentEditor()

            if dismissInteraction () then
                ()
            elif host.ExecutionActive() then
                host.Act ClientAction.Interrupt
            elif active.Length > 0 then
                host.Replace (host.CurrentEditorKey()) ""
            else
                exitEmptyComposer ()

        let acceptCompletion choice =
            match choice with
            | Some choice when choice.disabledReason.IsSome -> host.Act(ClientAction.Notice choice.disabledReason.Value)
            | Some choice ->
                let ending = editor.Cursor
                setEditor (((editor.SetCursor 0).SetCursor(ending, true)).DeleteBackward())
                changeCompletion (fun value -> value.Dismiss())
                choice.run ()
            | None ->
                host.Act(ClientAction.Notice "No matching command. Edit the command or remove / to send a message.")

        let referenceCandidates () =
            ClientComposer.referenceCandidates host.State

        let referenceSelected () =
            ClientComposer.referenceSelected host.State

        let actReference create =
            snapshot.activePanel
            |> Option.iter (fun page -> host.Act(ClientAction.FromPage(page, [ create page ])))

        let acceptReference () =
            snapshot.activePanel
            |> Option.bind (fun page -> ClientComposer.acceptReference page host.State)
            |> Option.iter host.Act

        let submitMessage () =
            let current = ClientState.conversation host.State
            let active = host.CurrentEditor()

            let blockingPanel =
                host.State.panel
                |> Option.filter (fun panel ->
                    not (TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name))

            match blockingPanel with
            | Some panel when panel.name = PanelKind.Reference ->
                actReference (fun _ -> ClientAction.SearchReferences snapshot.selected)
            | Some _ -> ()
            | None when
                not current.shellMode
                && active.Text.StartsWith("/rename ", StringComparison.Ordinal)
                ->
                host.Act ClientAction.SubmitComposer
                changeCompletion (fun value -> value.Dismiss())
            | None when completionVisible () -> acceptCompletion (completion ()).Selected
            | None when not current.shellMode && (completion ()).Exact.IsSome -> acceptCompletion (completion ()).Exact
            | None -> host.Act ClientAction.SubmitComposer

        let submit () =
            if
                host.State.panel
                |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
            then
                if ClientState.hasPendingCapture host.State.selected host.State then
                    actReference (fun _ -> ClientAction.Progress "Attaching reference…")
                elif (referenceCandidates ()).IsEmpty then
                    actReference (fun _ -> ClientAction.SearchReferences snapshot.selected)
                else
                    acceptReference ()
            else
                submitMessage ()

        let copyEditorSelection () =
            let current = host.CurrentEditor()

            if current.HasSelection then
                host.Copy current.SelectedText

        let configureComposer (bindings: Bindings) =
            configureEditing
                editor
                setEditor
                interrupt
                (fun () ->
                    if editor.Length = 0 && host.State.panel.IsNone then
                        exitEmptyComposer ()
                    else
                        setEditor (editor.DeleteForward()))
                escape
                bindings

            let backspace = bindings.TryFind(KeyPress.Of Key.Backspace)

            bindings.Bind(
                KeyPress.Of Key.Backspace,
                fun () ->
                    if
                        (ClientState.conversation host.State).shellMode
                        && (host.CurrentEditor()).Length = 0
                    then
                        exitShell ()
                    else
                        backspace |> Option.iter (fun action -> action ())
            )

            for key, direction in [ Key.Up, 1; Key.Down, -1 ] do
                let original = bindings.TryFind(KeyPress.Of key)

                bindings.Bind(
                    KeyPress.Of key,
                    fun () ->
                        if
                            host.State.panel
                            |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                        then
                            let candidates = referenceCandidates ()

                            if not candidates.IsEmpty then
                                let selected = referenceSelected () |> Option.map _.path

                                let index =
                                    candidates
                                    |> List.tryFindIndex (fun item -> Some(item.path) = selected)
                                    |> Option.defaultValue 0

                                let next = (index - direction + candidates.Length) % candidates.Length

                                actReference (fun page ->
                                    ClientAction.UpdatePanel(
                                        PanelOwner.Page(page),
                                        PanelAction.SelectList(
                                            { panel = PanelKind.Reference
                                              slot = PanelListSlot.Completion },
                                            candidates[next].path
                                        )
                                    ))
                        elif completionVisible () then
                            changeCompletion (fun value -> value.Move(-direction))
                        elif not (host.BrowseInput direction) then
                            original |> Option.iter (fun action -> action ())
                )

            let left = bindings.TryFind(KeyPress.Of Key.Left)

            bindings.Bind(
                KeyPress.Of Key.Left,
                fun () ->
                    if canOpenSessionsFromComposer () then
                        host.Act(ClientAction.OpenPanel PanelKind.Sessions)
                    else
                        left |> Option.iter (fun action -> action ())
            )

            let tab = bindings.TryFind(KeyPress.Of Key.Tab)

            bindings.Bind(
                KeyPress.Of Key.Tab,
                fun () ->
                    if
                        host.State.panel
                        |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                    then
                        acceptReference ()
                    elif completionVisible () then
                        (completion ()).Selected
                        |> Option.iter (fun choice ->
                            let ending = editor.Cursor

                            setEditor (((editor.SetCursor 0).SetCursor(ending, true)).Insert("/" + choice.command)))

                    else
                        tab |> Option.iter (fun action -> action ())
            )

            // Selecting draft text with the pointer copies it on release or double-click.
            let drag = bindings.Drag

            bindings.Drag <-
                drag
                |> Option.map (fun start ->
                    fun args ->
                        start args
                        |> Option.map (fun session ->
                            { session with
                                Finish =
                                    fun finished ->
                                        session.Finish finished
                                        copyEditorSelection () }))

            let doubleClick = bindings.DoubleClick

            bindings.DoubleClick <-
                Some(fun args ->
                    doubleClick |> Option.iter (fun handler -> handler args)
                    copyEditorSelection ())

            bindings.Text <-
                Some(fun part ->
                    // Prefix characters change the target of the characters after them.
                    match host.State.panel with
                    | Some panel when panel.name = PanelKind.Reference ->
                        host.SetCurrentEditor((host.CurrentEditor()).Insert part)
                    | Some panel when not (TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name) ->
                        ()
                    | _ -> host.Act(ClientAction.InsertComposerText part)

                    true)

            bindings.TextBatchBoundary <-
                Some(fun part ->
                    part = "!"
                    || part = "@"
                    || (host.State.panel
                        |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                        && (part |> Seq.exists Char.IsWhiteSpace)))

            bindings.TextBatch <-
                Some(fun text ->
                    match host.State.panel with
                    | Some panel when panel.name = PanelKind.Reference ->
                        host.SetCurrentEditor((host.CurrentEditor()).Insert text)
                    | Some panel when not (TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name) ->
                        ()
                    | _ -> host.SetCurrentEditor((host.CurrentEditor()).Insert text))

            bindings.Paste <-
                Some(fun pasted ->
                    if pasted.Length > 262144 then
                        host.Act(
                            ClientAction.Notice
                                "Paste exceeds 262,144 characters. Nothing was inserted; add a file reference or paste a smaller excerpt."
                        )
                    else
                        if
                            host.State.panel
                            |> Option.exists (fun panel -> panel.name = PanelKind.Reference)
                        then
                            host.Act ClientAction.ClosePanel

                        setEditor (editor.Insert(pasted.Replace("\r\n", "\n").Replace("\r", "\n")))

                        changeCompletion (fun value -> value.Dismiss())

                    true)

            bindAction bindings KeyActionId.ComposerSend submit

        let editorWidget =
            Ui.editor
                { Editor = editor
                  OnChange = setEditor
                  Prompt = if conversation.shellMode then "! " else "> "
                  PromptStyle =
                    TerminalTheme.foreground (
                        if ClientComposer.focused snapshot then
                            host.Palette.Accent
                        else
                            host.Palette.Foreground
                    )
                    |> Style.withAttributes (
                        if ClientComposer.focused snapshot then
                            TextAttributes.Bold
                        else
                            TextAttributes.None
                    )
                  Placeholder =
                    if conversation.shellMode then
                        "Enter a shell command"
                    else if not snapshot.connected then
                        "Draft kept locally · reconnect to send"
                    else
                        "Message Galatea"
                  Wrap = true
                  Multiline = true
                  MaximumRows = 6 }
            |> Ui.key ComposerControl.Editor.key
            |> Ui.bind configureComposer

        let suggestion disabledReason (name: string, description, run) =
            { command = name.ToLowerInvariant()
              name = name
              description = description
              disabledReason = disabledReason
              run = run }

        let retries =
            snapshot.pending
            |> Map.toList
            |> List.choose (fun (id, request) ->
                match request.request with
                | Request.Message message when request.target = snapshot.selected && ClientState.isRestored id snapshot ->
                    Some(
                        "Retry admission · "
                        + safe (
                            if message.text.Length > 60 then
                                ClientChrome.abbreviateWithSymbols
                                    snapshot.interaction.preferences.simpleSymbols
                                    60
                                    message.text
                            else
                                message.text
                        ),
                        "",
                        fun () -> host.Act(ClientAction.RetryPending id)
                    )
                | _ -> None)

            |> List.map (
                suggestion (
                    if snapshot.connected then
                        None
                    else
                        Some "Reconnect before retrying admission"
                )
            )

        let recoveries =
            snapshot.recoveredDrafts
            |> Map.toList
            |> List.collect (fun (id, recovered) ->
                if recovered.target <> snapshot.selected then
                    []
                else
                    let description =
                        safe (ClientChrome.abbreviate 40 recovered.text)
                        + " · "
                        + recovered.admission.label
                        + sprintf " · %d references" recovered.references.Length

                    [ "Restore recovered message", description, (fun () -> host.Act(ClientAction.RestoreRecovered id))
                      "Copy recovered message", description, (fun () -> host.Act(ClientAction.CopyRecovered id)) ])

        let retainedDrafts =
            snapshot.retainedNewerDrafts
            |> Map.toList
            |> List.choose (fun (id, retained) ->
                if retained.recovered.target <> snapshot.selected then
                    None
                else
                    Some(
                        "Return to newer draft",
                        safe (ClientChrome.abbreviate 40 retained.editor.Text),
                        fun () -> host.Act(ClientAction.ReturnNewerDraft id)
                    ))

        let openNotice () =
            host.Act(ClientAction.OpenPanel PanelKind.Notice)

        let openStatus () =
            host.Act(ClientAction.OpenPanel PanelKind.Status)

        let contextualActions =
            [ match reader.FocusedEntryId with
              | Some id ->
                  let label =
                      reader.Entries
                      |> List.tryFind (fun entry -> entry.id = id)
                      |> Option.map _.label
                      |> Option.filter ((<>) "")
                      |> Option.defaultValue "Selection"

                  yield "Message actions", label, (fun () -> context id)
              | _ -> ()
              match conversation.reader with
              | Some inspected when conversation.readerVisible ->
                  yield
                      "File actions",
                      inspected.path,
                      (fun () -> host.Act(ClientAction.OpenPanel PanelKind.ReaderActions))
              | _ -> () ]

        let extraActions =
            [ if not snapshot.connected then
                  yield
                      "Reconnect",
                      "refresh backend state",
                      (fun () ->
                          if host.Reconnect.CurrentCount = 0 then
                              host.Reconnect.Release() |> ignore)
              yield
                  "Attach file", "find workspace context", (fun () -> host.Act(ClientAction.OpenPanel PanelKind.Files))
              yield "Insert literal !", "", (fun () -> host.Append snapshot.selected "!") ]
            @ recoveries
            @ retainedDrafts
            @ (if
                   host.State.interaction.searchReturn
                   |> Option.exists (fun (target, _, _, _) -> target = snapshot.selected)
               then
                   [ (host.State.interaction.searchReturn
                      |> Option.bind (fun (_, panel, _, _) ->
                          host.State.panels.TryFind panel
                          |> Option.map (fun panel -> "Back to " + panel.name.key))
                      |> Option.defaultValue "Back"),
                     "",
                     host.ReturnToSearch ]
               else
                   [])

        do
            commandChoices <-
                (contextualActions |> List.map (suggestion None))
                @ retries
                @ (ClientCommands.forState snapshot
                   |> List.filter (fun command ->
                       match command.action with
                       | ClientAction.SetShellMode shell -> shell <> conversation.shellMode
                       | _ -> true)
                   |> List.map (fun command ->
                       { command =
                           command.slash
                           |> Option.map (fun value -> value.TrimStart('/'))
                           |> Option.defaultValue (command.name.ToLowerInvariant())
                         name = command.name
                         description = command.purpose
                         disabledReason = CommandAvailability.reason snapshot command.action
                         run =
                           fun () ->
                               match command.action with
                               | ClientAction.NewSession _ ->
                                   host.Act(ClientAction.NewSession(Guid.NewGuid().ToString("N")))
                               | action -> host.Act action }))
                @ (extraActions |> List.map (suggestion None))


        let panelWidget pageId (panel: ClientPanel) =
            (host.Panels())
                .Render(
                    snapshot,
                    panel = panel,
                    ?pageId = pageId,
                    prepareReader = host.PrepareReader,
                    width =
                        (if TerminalLayout.isBrowser panel.name then
                             columns - 2
                         elif panel.name = PanelKind.Settings || TerminalLayout.isWorkArea panel.name then
                             columns
                         elif panel.name = PanelKind.Reader then
                             match layout.reader with
                             | ReaderLayout.Beside width -> columns - width - 1
                             | _ -> columns
                         else
                             layout.pickerWidth - 5),
                    height =
                        (if TerminalLayout.isBrowser panel.name then
                             max 1 (lines - 4)
                         elif panel.name = PanelKind.Settings || TerminalLayout.isWorkArea panel.name then
                             layout.workRows
                         elif panel.name = PanelKind.Reader then
                             match layout.reader with
                             | ReaderLayout.Below rows -> layout.workRows - rows - 1
                             | _ -> layout.workRows
                         else
                             layout.pickerRows - 2),
                    unread = snapshot.interaction.unreadConversations.Contains snapshot.selected,
                    capabilities =
                        (host.App
                         |> Option.map _.Capabilities
                         |> Option.defaultValue TerminalCapabilities.Unknown),
                    persistPreferences = host.PreferencesPath.IsSome
                )

        let conversationView =
            let padding = if layout.workRows >= 8 then 1 else 0
            let horizontal = if conversation.readerVisible then 0 else 1

            Ui.pad horizontal horizontal padding padding conversationWidget |> Ui.fill

        let renderPanel regionName scrolling pageId panel =
            let content = panelWidget pageId panel

            let content =
                if scrolling then
                    Ui.scroll content
                    |> Ui.key (regionName + ":scroll")
                    |> Ui.fill
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureNavigation bindings
                        bindAction bindings KeyActionId.PanelDismiss escape)
                else
                    content.Fill()

            Ui.vertical [ content ]
            |> Ui.region regionName
            |> Ui.fill
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindAction bindings KeyActionId.PanelDismiss escape)

        let content =
            if
                snapshot.panel
                |> Option.exists (fun panel -> TerminalLayout.isWorkArea panel.name)
            then
                renderPanel "panel" true snapshot.activePanel snapshot.panel.Value
            elif snapshot.workView = ClientWorkView.Settings then
                renderPanel "settings" true (Some snapshot.settingsView) snapshot.settings
            elif
                snapshot.panel
                |> Option.exists (fun panel -> TerminalLayout.isInline panel.name)
            then
                Ui.vertical
                    [ conversationView
                      renderPanel "panel" false snapshot.activePanel snapshot.panel.Value
                      |> Ui.fixedHeight 5 ]
                |> Ui.fill
            else
                match ClientState.readerPanel snapshot with
                | Some saved when conversation.readerVisible ->
                    let readerPanel =
                        { saved with
                            state = PanelState.Reader(saved.data |> Option.bind ClientPanelData.workspace) }

                    let readerView = renderPanel "reader" false None readerPanel
                    let separator = TerminalTheme.foreground host.Palette.Outline

                    match layout.reader with
                    | ReaderLayout.Beside width ->
                        Ui.horizontal
                            [ conversationView.FixedWidth(width)
                              (Ui.styled
                                  separator
                                  (String.replicate
                                      (max 1 layout.workRows)
                                      (if snapshot.interaction.preferences.simpleSymbols then
                                           "|\n"
                                       else
                                           "│\n")))
                                  .FixedWidth(1)
                                  .FillHeight()
                              readerView.FillWidth() ]
                        |> Ui.fill
                    | ReaderLayout.Below height ->
                        Ui.vertical
                            [ conversationView.FixedHeight(height)
                              (Ui.styled
                                  separator
                                  (String(
                                      (if snapshot.interaction.preferences.simpleSymbols then
                                           '-'
                                       else
                                           '─'),
                                      max 1 columns
                                  )))
                                  .FixedHeight(1)
                              readerView.FillHeight() ]
                        |> Ui.fill
                    | ReaderLayout.Single ->
                        match snapshot.interaction.lastReadingRegion.TryFind snapshot.selected with
                        | Some FocusRegion.Conversation -> conversationView
                        | _ -> readerView
                | _ -> conversationView

        let screen =
            ClientBottomPane.render
                host.Palette
                columns
                layout
                snapshot
                reader
                (completion ())
                content
                editorWidget
                { dispatch = host.Act
                  reconnect =
                    (fun () ->
                        if host.Reconnect.CurrentCount = 0 then
                            host.Reconnect.Release() |> ignore)
                  exitShell = exitShell
                  jumpToLatest =
                    (fun () ->
                        setReader (reader.JumpToLatest())
                        host.Act ClientAction.ShowConversation
                        host.Focus FocusRegion.Conversation) }

        let tooSmall =
            columns < (if conversation.shellMode then 28 else 20)
            || lines < layout.minimumRows

        let commandOverlay () =
            let count = (completion ()).Matches.Length
            let height = min (max 1 (composerTop - 1)) (min 8 (max 1 count) + 1)
            let visibleRows = max 1 (height - 1)
            let first = max 0 ((completion ()).Index - visibleRows + 1)
            let top = composerTop - height

            let draw (painter: Painter) =
                for y = 0 to painter.Height - 1 do
                    let index = first + y
                    let selected = y < visibleRows && index = (completion ()).Index && count > 0
                    let hint = y = painter.Height - 1 && height > 1

                    let style =
                        { Style.Default with
                            Foreground =
                                if selected then host.Palette.SelectedText
                                elif hint then host.Palette.Muted
                                else host.Palette.Foreground
                            Background =
                                if selected then
                                    host.Palette.Selection
                                else
                                    host.Palette.Surface
                            Attributes =
                                if selected then
                                    TextAttributes.Bold
                                    ||| (if
                                             host.Palette.Selection = Color.Default
                                             && host.Palette.SelectedText = Color.Default
                                         then
                                             TextAttributes.Reverse
                                         else
                                             TextAttributes.None)
                                else
                                    TextAttributes.None }

                    painter.Fill(0, y, painter.Width, 1, style)

                    let text =
                        if hint then
                            ClientBottomPane.completionHint painter.Width (completion ()) snapshot
                        elif count = 0 then
                            "No matching commands"
                        elif index < count then
                            let choice = (completion ()).Matches[index]

                            let description =
                                match choice.disabledReason with
                                | Some reason -> " — Unavailable: " + reason
                                | None when choice.description = "" -> ""
                                | None -> " — " + choice.description

                            (if selected then
                                 (if snapshot.interaction.preferences.simpleSymbols then
                                      "> "
                                  else
                                      "› ")
                             else
                                 "  ")
                            + "/"
                            + choice.command
                            + description
                        else
                            ""

                    painter.Write(0, y, safe text, style) |> ignore

            Ui.placed
                0
                (max 0 top)
                (Ui.canvas
                    { Draw = draw
                      Measure = fun _ -> height
                      Focusable = false }
                 |> Ui.key "command-completion"
                 |> Ui.fixedHeight height
                 |> Ui.bind (fun bindings ->
                     bindings.Click <-
                         Some(fun args ->
                             let row = args.LocalRow

                             if row >= 0 && row < visibleRows && first + row < count then
                                 acceptCompletion ((completion ()).Select(first + row)).Selected
                             else
                                 host.Focus FocusRegion.Composer
                                 host.Invalidate())

                     bindings.Wheel <-
                         Some(fun delta _ -> changeCompletion (fun value -> value.Move(if delta < 0 then -1 else 1)))))

        let layers =
            match snapshot.panel with
            | _ when tooSmall -> [ Ui.layer (Ui.wrapped "Resize terminal to continue." |> Ui.fill) ]
            | _ when completionVisible () && layout.workRows > 0 -> [ Ui.layer screen; Ui.layer (commandOverlay ()) ]
            | None -> [ Ui.layer screen ]
            | Some panel when TerminalLayout.isWorkArea panel.name || TerminalLayout.isInline panel.name ->
                [ Ui.layer screen ]
            | Some panel when panel.name = PanelKind.Reference ->
                let height =
                    min
                        (max 1 layout.workRows)
                        (UiMeasure.height (panelWidget snapshot.activePanel panel) (columns - 2) + 2)

                [ Ui.layer screen
                  Ui.layer (
                      Ui.placed
                          1
                          (max 0 (layout.workRows - height))
                          (TerminalTheme.raised host.Palette (panelWidget snapshot.activePanel panel)
                           |> Ui.fixedWidth (max 1 (columns - 2))
                           |> Ui.fixedHeight height)
                  ) ]
            | Some panel when TerminalLayout.isBrowser panel.name ->
                let backKeys =
                    [ KeyActionId.PanelDismiss; KeyActionId.ComposerInterrupt ]
                    |> List.collect ClientKeys.keysFor
                    |> List.distinct
                    |> String.concat " / "

                [ Ui.modal
                      None
                      (Ui.border
                          { Style = TerminalTheme.foreground host.Palette.Outline
                            FocusedStyle = None
                            Title = "" }
                          (Ui.vertical
                              [ Ui.spans Clip [ ClientChrome.statusSpans host.Palette (max 1 (columns - 2)) snapshot ]
                                |> Ui.fixedHeight 1
                                renderPanel "panel" false snapshot.activePanel panel
                                Ui.flow
                                    [ button "browser.status" "Status" openStatus
                                      if snapshot.notice.IsSome || not snapshot.feedback.conditions.IsEmpty then
                                          button "browser.notice" "Notice" openNotice
                                      if not snapshot.attention.IsEmpty then
                                          button
                                              "browser.attention"
                                              (sprintf "Sessions (%d)" snapshot.attention.Count)
                                              (fun () -> host.Act ClientAction.OpenAttention)
                                      TerminalTheme.line [ TerminalTheme.secondary host.Palette (backKeys + " back") ] ]
                                |> Ui.region FocusRegion.Panel.key ])
                       |> Ui.key "file-browser"
                       |> Ui.fill) ]
            | Some panel ->
                let pickerContent =
                    TerminalTheme.raised
                        host.Palette
                        (Ui.border
                            { Style = TerminalTheme.foreground host.Palette.Outline
                              FocusedStyle = None
                              Title = "" }
                            (Ui.pad 1 1 0 0 (renderPanel "panel" true snapshot.activePanel panel)))

                let height =
                    min
                        (max 3 (lines - (lines - layout.workRows)))
                        (UiMeasure.height (panelWidget snapshot.activePanel panel) (layout.pickerWidth - 4)
                         + 2)
                    |> max 3

                // Short choices are anchored immediately above their input surface.
                let left = min 1 (max 0 (columns - layout.pickerWidth))
                let top = max 0 (layout.workRows - height)

                [ Ui.layer screen
                  Ui.modal
                      (Some escape)
                      (Ui.placed
                          left
                          top
                          (pickerContent
                           |> Ui.key "picker"
                           |> Ui.fixedWidth layout.pickerWidth
                           |> Ui.fixedHeight height)) ]


        member _.Render() =
            Ui.layers layers
            |> fun content ->
                match host.Avatar with
                | Some value when avatarRows > 0 -> Ui.vertical [ value.Element avatarRows; content |> Ui.fill ]
                | _ -> content
            |> Ui.paint
                { Style.Default with
                    Background = host.Palette.Background }
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings

                if avatarRows > 0 then
                    let reserved =
                        ClientKeys.actions
                        |> List.collect _.keys
                        |> List.choose KeyChord.tryParse
                        |> Set.ofList

                    host.Avatar
                    |> Option.iter (fun value -> value.BindShortcuts(bindings, reserved))

                bindAction bindings KeyActionId.PanelDismiss escape

                bindAction bindings KeyActionId.ComposerInterrupt (fun () ->
                    if not (dismissInteraction ()) && host.ExecutionActive() then
                        host.Act ClientAction.Interrupt))
