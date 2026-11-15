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

    let private configureEditing = TerminalKeys.configureEditing


    /// A prepared frame keeps its snapshot while input callbacks read the current run.
    type PreparedFrame(host: ClientRun, snapshot: ClientSnapshot) =
        let conversation = ClientState.conversation snapshot
        let editor = ClientComposer.editor snapshot

        let fullColumns, fullLines =
            (let struct (w, h) = host.Device.Size in max 1 w, max 1 h)

        let avatarStage = host.AvatarStage(fullColumns, fullLines)

        let columns, lines =
            match avatarStage with
            | AvatarLayout.LeftStage stageCols when fullColumns > stageCols + 1 ->
                max 1 (fullColumns - stageCols - 1), fullLines
            | AvatarLayout.TopCameo stageRows when fullLines > stageRows -> fullColumns, max 1 (fullLines - stageRows)
            | _ -> fullColumns, fullLines

        let editorKey = ClientComposer.key snapshot
        let setEditor = host.SetEditor editorKey

        let mutable commandChoices: CommandSuggestion list = []

        let readerKey = ReaderKey.Conversation snapshot.selected

        let reader =
            snapshot.interaction.readers.TryFind readerKey
            |> Option.defaultWith (fun () -> TranscriptState())

        let setReader = host.SetReader readerKey

        let layout = ClientComposer.layout columns lines snapshot

        let bindAction bindings name callback =
            TerminalKeys.bindAction bindings name callback

        let context id =
            host.Act(ClientAction.InspectConversationItem id)

        let escape () = host.Act ClientAction.Escape

        let simple = snapshot.interaction.preferences.simpleSymbols

        let emptySigil =
            if conversation.session.IsNone && (host.ReaderFor readerKey).Entries.IsEmpty then
                Some conversation.workdir
            else
                None

        let spineTip =
            match ClientChrome.activity snapshot with
            | Some(_, desc) when reader.Follow ->
                let glyph = ClientChrome.pulseGlyph simple host.PulseTick

                Some
                    [ Ui.span ("  " + glyph + " ") (TerminalTheme.foreground host.Palette.Accent)
                      Ui.span desc (TerminalTheme.foreground host.Palette.Muted) ]
            | _ -> None

        let conversationWidget =
            ConversationView.elementWithChrome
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
                (fun () -> host.Act(ClientAction.FocusRegion FocusRegion.Composer))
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
                emptySigil
                spineTip
            |> Ui.inRegion FocusRegion.Conversation
            |> Ui.fill

        let interrupt () = host.Act ClientAction.HandleInterrupt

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
            match host.State.panel with
            | Some panel when panel.name = PanelKind.Reference ->
                actReference (fun _ -> ClientAction.SearchReferences snapshot.selected)
            | panelOpt when TerminalLayout.coversConversation layout (panelOpt |> Option.map _.name) -> ()
            | _ -> host.Act ClientAction.SubmitComposer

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
                        host.Act ClientAction.ExitEmptyComposer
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
                        host.Act(ClientAction.SetShellMode false)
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
                        elif not (host.BrowseInput direction) then
                            original |> Option.iter (fun action -> action ())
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
                    | panelOpt when TerminalLayout.coversConversation layout (panelOpt |> Option.map _.name) -> ()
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
                    | panelOpt when TerminalLayout.coversConversation layout (panelOpt |> Option.map _.name) -> ()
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

                    true)

            bindAction bindings KeyActionId.ComposerSend submit

        let editorWidget =
            Ui.editor
                { Editor = editor
                  OnChange = setEditor
                  Prompt =
                    if conversation.shellMode then
                        if simple then "! " else "┃! "
                    elif ClientComposer.executionActive snapshot then
                        if simple then "> " else "┃· "
                    elif simple then
                        "> "
                    else
                        "┃ "
                  PromptStyle =
                    TerminalTheme.foreground (
                        if conversation.shellMode then
                            host.Palette.Attention
                        elif ClientComposer.focused snapshot then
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
            |> Ui.composerKey ComposerControl.Editor
            |> Ui.bind configureComposer

        let suggestion disabledReason (name: string, description, run) =
            { name = name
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
              | _ -> () ]

        let extraActions =
            [ if not snapshot.connected then
                  yield
                      "Reconnect",
                      "refresh backend state",
                      (fun () ->
                          if host.Reconnect.CurrentCount = 0 then
                              host.Reconnect.Release() |> ignore) ]
            @ recoveries
            @ retainedDrafts
            @ (if
                   snapshot.interaction.searchReturn
                   |> Option.exists (fun returning -> returning.target = snapshot.selected)
               then
                   [ (snapshot.interaction.searchReturn
                      |> Option.bind (fun returning ->
                          snapshot.panels.TryFind returning.pageId
                          |> Option.map (fun panel -> "Back to " + panel.name.key))
                      |> Option.defaultValue "Back"),
                     "",
                     fun () -> host.Act ClientAction.ReturnToSearch ]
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
                       { name = command.name
                         description = command.purpose
                         disabledReason = CommandAvailability.reason snapshot command.action
                         run =
                           fun () ->
                               match command.action with
                               | ClientAction.NewSession _ ->
                                   host.Act(ClientAction.NewSession(Guid.NewGuid().ToString("N")))
                               | action -> host.Act action }))
                @ (extraActions |> List.map (suggestion None))

        let currentOmni () =
            match host.State.interaction.omniPalette with
            | Some state -> state
            | None ->
                { editor = TextEditor()
                  completion = CommandCompletion() }

        let omniActive = ClientComposer.omniPaletteVisible snapshot

        let frameOmniCompletion =
            snapshot.interaction.omniPalette
            |> Option.map (fun palette -> palette.completion.UpdateQuery(palette.editor.Text, commandChoices))

        let effectiveWorkRows = max 1 layout.workRows

        let dockedGateRows =
            if effectiveWorkRows >= 12 then
                min 11 (max 6 (effectiveWorkRows * 45 / 100))
            else
                effectiveWorkRows

        let drawerPanel =
            layout.drawerColumns
            |> Option.bind (fun _ ->
                match snapshot.panel, snapshot.activePanel with
                | Some panel, Some pageId when TerminalLayout.isRightDrawer panel.name -> Some(pageId, panel)
                | _ -> None)

        let centeredModalSize (panel: ClientPanel) =
            let wide =
                panel.name = PanelKind.Settings
                || panel.name = PanelKind.Reader
                || panel.name = PanelKind.Rewind
                || TerminalLayout.isBrowser panel.name

            let maxH =
                if lines <= 20 then
                    max 8 (lines - 2)
                else
                    max 10 (lines - 4)

            if wide then
                let modalW = max 28 (min (columns - 4) 104)
                let modalH = min maxH (max 18 (lines - 6))
                modalW, max 8 modalH
            else
                let modalW = max 28 (min (columns - 4) 76)
                modalW, maxH

        let panelWidget (pageId: int64) (panel: ClientPanel) =
            let width =
                match drawerPanel, layout.drawerColumns with
                | Some(_, active), Some drawerWidth when active.name = panel.name -> max 1 (drawerWidth - 2)
                | _ ->
                    match TerminalLayout.panelSurface panel.name with
                    | PanelSurface.DockedGate -> columns
                    | PanelSurface.ReferencePopup -> max 1 (columns - 6)
                    | PanelSurface.CenteredModal
                    | PanelSurface.RightDrawer ->
                        let modalW, _ = centeredModalSize panel
                        max 1 (modalW - 4)

            let height =
                match drawerPanel, layout.drawerColumns with
                | Some(_, active), Some _ when active.name = panel.name -> effectiveWorkRows
                | _ ->
                    match TerminalLayout.panelSurface panel.name with
                    | PanelSurface.DockedGate -> dockedGateRows
                    | PanelSurface.ReferencePopup -> max 1 (min 18 effectiveWorkRows - 2)
                    | PanelSurface.CenteredModal
                    | PanelSurface.RightDrawer ->
                        let _, modalH = centeredModalSize panel
                        max 1 (modalH - 2)

            (host.Panels())
                .Render(
                    snapshot,
                    panel = panel,
                    pageId = pageId,
                    prepareReader = host.PrepareReader,
                    width = width,
                    height = height,
                    unread = snapshot.interaction.unreadConversations.Contains snapshot.selected,
                    capabilities =
                        (host.App
                         |> Option.map _.Capabilities
                         |> Option.defaultValue TerminalCapabilities.Unknown),
                    persistPreferences = host.PreferencesPath.IsSome
                )

        let conversationView =
            let padding = if effectiveWorkRows >= 8 then 1 else 0

            Ui.pad 1 1 padding padding conversationWidget |> Ui.fill

        let renderPanel (region: FocusRegion) scrolling (pageId: int64) panel =
            let content = panelWidget pageId panel

            let content =
                if scrolling then
                    Ui.scroll content
                    |> Ui.key (region.key + ":scroll")
                    |> Ui.fill
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureNavigation bindings
                        bindAction bindings KeyActionId.PanelDismiss escape)
                else
                    content.Fill()

            Ui.vertical [ content ]
            |> Ui.inRegion region
            |> Ui.fill
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindAction bindings KeyActionId.PanelDismiss escape)

        let content =
            if
                snapshot.panel
                |> Option.exists (fun panel -> TerminalLayout.isDockedGate panel.name)
            then
                let gatePanel = snapshot.panel.Value
                let activePageId = snapshot.activePanel.Value

                if effectiveWorkRows >= 12 then
                    let divider =
                        let ruleChar = if simple then "-" else "─"

                        Ui.spans
                            Clip
                            [ [ Ui.span
                                    (String.replicate (max 1 columns) ruleChar)
                                    (TerminalTheme.foreground host.Palette.Attention) ] ]
                        |> Ui.fixedHeight 1

                    Ui.vertical
                        [ conversationView |> Ui.fill
                          divider
                          renderPanel FocusRegion.Panel false activePageId gatePanel
                          |> Ui.fixedHeight dockedGateRows ]
                    |> Ui.fill
                else
                    renderPanel FocusRegion.Panel true activePageId gatePanel
            elif drawerPanel.IsSome && layout.drawerColumns.IsSome then
                let activePageId, active = drawerPanel.Value
                let drawerWidth = layout.drawerColumns.Value
                let separator = TerminalTheme.foreground host.Palette.Hairline

                let divider =
                    Ui.styled separator (String.replicate (max 1 effectiveWorkRows) (if simple then "|\n" else "│\n"))
                    |> Ui.fixedWidth 1
                    |> Ui.fillHeight

                let drawerBody =
                    let inner =
                        let scrolling =
                            not (TerminalLayout.isBrowser active.name) && active.name <> PanelKind.Reader

                        renderPanel FocusRegion.Panel scrolling activePageId active

                    Ui.pad 1 1 0 0 inner
                    |> fun body ->
                        if host.Palette.Surface <> Color.Default then
                            Ui.paint
                                { Style.Default with
                                    Background = host.Palette.Surface }
                                body
                        else
                            body
                    |> Ui.fixedWidth drawerWidth

                Ui.horizontal [ conversationView |> Ui.fillWidth; divider; drawerBody ]
                |> Ui.fill
            else
                conversationView

        let screen =
            ClientBottomPane.render
                host.Palette
                columns
                layout
                snapshot
                reader
                host.PulseTick
                content
                editorWidget
                { dispatch = host.Act
                  reconnect =
                    (fun () ->
                        if host.Reconnect.CurrentCount = 0 then
                            host.Reconnect.Release() |> ignore)
                  exitShell = (fun () -> host.Act(ClientAction.SetShellMode false))
                  jumpToLatest = (fun () -> host.Act ClientAction.JumpToLatest) }

        let tooSmall =
            columns < (if conversation.shellMode then 28 else 20)
            || lines < layout.minimumRows

        let acceptOmni (choice: CommandSuggestion option) =
            match choice with
            | Some selectedChoice when selectedChoice.disabledReason.IsSome ->
                host.Act ClientAction.CloseOmniPalette
                host.Act(ClientAction.Notice selectedChoice.disabledReason.Value)
            | Some selectedChoice ->
                host.Act ClientAction.CloseOmniPalette
                selectedChoice.run ()
            | None -> ()

        let moveOmni delta =
            let active = currentOmni ()

            let updated =
                active.completion.UpdateQuery(active.editor.Text, commandChoices).Move delta

            host.Act(ClientAction.SetOmniPalette { active with completion = updated })

        let renderOmniPalette (paletteEditor: TextEditor) (activeCompletion: CommandCompletion) =
            let count = activeCompletion.Matches.Length
            let cardWidth = max 28 (min (columns - 4) 88)
            let innerWidth = max 12 (cardWidth - 4)
            let visibleRows = max 1 (min (max 3 (lines - 8)) (min 10 (max 1 count)))
            let height = min (max 5 (lines - 2)) (visibleRows + 5)
            let listRows = max 1 (height - 5)
            let first = max 0 (activeCompletion.Index - listRows + 1)
            let left = max 0 ((columns - cardWidth) / 2)
            let top = max 0 ((lines - height) / 2)

            let drawResults (painter: Painter) =
                for y = 0 to painter.Height - 1 do
                    let index = first + y
                    let selected = index = activeCompletion.Index && count > 0

                    let style =
                        { Style.Default with
                            Foreground =
                                if selected then
                                    host.Palette.SelectedText
                                else
                                    host.Palette.Foreground
                            Background =
                                if selected then
                                    host.Palette.Selection
                                elif host.Palette.FloatingSurface <> Color.Default then
                                    host.Palette.FloatingSurface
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

                    let lineText =
                        if count = 0 then
                            "  No matching commands"
                        elif index < count then
                            let choice = activeCompletion.Matches[index]

                            let description =
                                match choice.disabledReason with
                                | Some reason -> " — Unavailable: " + reason
                                | None when choice.description = "" -> ""
                                | None -> " — " + choice.description

                            (if selected then (if simple then "> " else "› ") else "  ")
                            + choice.name
                            + description
                        else
                            ""

                    painter.Write(0, y, safe lineText, style) |> ignore

            let headerBar =
                let setPaletteEditor nextEditor =
                    let active = currentOmni ()

                    host.Act(
                        ClientAction.SetOmniPalette
                            { editor = nextEditor
                              completion = active.completion.UpdateQuery(nextEditor.Text, commandChoices) }
                    )

                Ui.editor
                    { Editor = paletteEditor
                      OnChange = setPaletteEditor
                      Prompt = if simple then "> " else "› "
                      PromptStyle = TerminalTheme.foreground host.Palette.Accent
                      Placeholder = "Type a command or search actions" + (if simple then "..." else "…")
                      Wrap = false
                      Multiline = false
                      MaximumRows = 1 }
                |> Ui.key "omni:editor"
                |> Ui.inRegion FocusRegion.Omni
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureEditing
                        paletteEditor
                        setPaletteEditor
                        (fun () -> host.Act ClientAction.CloseOmniPalette)
                        ignore
                        (fun () -> host.Act ClientAction.CloseOmniPalette)
                        bindings

                    TerminalKeys.configureEditorAccept
                        (fun () ->
                            let active = currentOmni ()

                            let chosen =
                                active.completion.UpdateQuery(active.editor.Text, commandChoices).Selected

                            acceptOmni chosen)
                        bindings

                    bindings.Bind(KeyPress.Of Key.Up, fun () -> moveOmni -1)
                    bindings.Bind(KeyPress.Of Key.Down, fun () -> moveOmni 1)
                    bindAction bindings KeyActionId.OmniPalette (fun () -> host.Act ClientAction.CloseOmniPalette))
                |> Ui.fixedHeight 1

            let divider =
                Ui.spans
                    Clip
                    [ [ Ui.span
                            (String.replicate innerWidth (if simple then "-" else "─"))
                            (TerminalTheme.foreground host.Palette.Hairline) ] ]
                |> Ui.fixedHeight 1

            let resultsCanvas =
                Ui.canvas
                    { Draw = drawResults
                      Measure = fun _ -> listRows
                      Focusable = false }
                |> Ui.fixedHeight listRows
                |> Ui.bind (fun bindings ->
                    bindings.Click <-
                        Some(fun args ->
                            let row = args.LocalRow

                            if row >= 0 && row < listRows && first + row < count then
                                let selectedChoice = (activeCompletion.Select(first + row)).Selected
                                acceptOmni selectedChoice)

                    bindings.Wheel <- Some(fun delta _ -> moveOmni (if delta < 0 then -1 else 1)))

            let footerHint =
                let hintText =
                    if simple then
                        "Enter run; Up/Down select; Esc close"
                    else
                        "Enter run · ↑↓ select · Esc close"

                Ui.spans Clip [ [ Ui.span hintText (TerminalTheme.foreground host.Palette.Muted) ] ]
                |> Ui.fixedHeight 1

            let card =
                Ui.vertical [ headerBar; divider; resultsCanvas; footerHint ]
                |> Ui.pad 1 1 0 0
                |> Ui.border
                    { Style = TerminalTheme.foreground host.Palette.Hairline
                      FocusedStyle = None
                      Title = "" }
                |> TerminalTheme.floating host.Palette
                |> Ui.key "omni-palette"
                |> Ui.fixedWidth cardWidth
                |> Ui.fixedHeight height

            Ui.placed left top card

        let renderCenteredModal
            (region: FocusRegion)
            (scrolling: bool)
            (pageId: int64)
            (panel: ClientPanel)
            dismissAction
            =
            let modalW, maxModalH = centeredModalSize panel

            let body = renderPanel region scrolling pageId panel

            let decorated =
                TerminalTheme.floating
                    host.Palette
                    (Ui.border
                        { Style = TerminalTheme.foreground host.Palette.Hairline
                          FocusedStyle = None
                          Title = "" }
                        (Ui.pad 1 1 0 0 body))

            let modalH =
                if
                    TerminalLayout.isBrowser panel.name
                    || panel.name = PanelKind.Settings
                    || panel.name = PanelKind.Reader
                    || panel.name = PanelKind.Rewind
                then
                    maxModalH
                else
                    let measured = UiMeasure.height (panelWidget pageId panel) (max 1 (modalW - 4))
                    max 6 (min maxModalH (measured + 3))

            let left = max 0 ((columns - modalW) / 2)
            let top = max 0 ((lines - modalH) / 2)

            [ Ui.layer screen
              Ui.scrimModal
                  (Some dismissAction)
                  (Ui.placed left top (decorated |> Ui.key "modal" |> Ui.fixedWidth modalW |> Ui.fixedHeight modalH)) ]

        let layers =
            if tooSmall then
                [ Ui.layer (Ui.wrapped "Resize terminal to continue." |> Ui.fill) ]
            elif omniActive && frameOmniCompletion.IsSome && lines >= 6 then
                let paletteEditor = currentOmni().editor

                [ Ui.layer screen
                  Ui.scrimModal
                      (Some(fun () -> host.Act ClientAction.CloseOmniPalette))
                      (renderOmniPalette paletteEditor frameOmniCompletion.Value) ]
            else
                match snapshot.panel with
                | None -> [ Ui.layer screen ]
                | Some panel ->
                    let activePageId = snapshot.activePanel.Value

                    match TerminalLayout.panelSurface panel.name with
                    | PanelSurface.DockedGate -> [ Ui.layer screen ]
                    | PanelSurface.RightDrawer when drawerPanel.IsSome -> [ Ui.layer screen ]
                    | PanelSurface.ReferencePopup ->
                        let height =
                            min
                                (max 1 layout.workRows)
                                (UiMeasure.height (panelWidget activePageId panel) (columns - 2) + 2)

                        [ Ui.layer screen
                          Ui.layer (
                              Ui.placed
                                  1
                                  (max 0 (layout.workRows - height))
                                  (TerminalTheme.floating host.Palette (panelWidget activePageId panel)
                                   |> Ui.fixedWidth (max 1 (columns - 2))
                                   |> Ui.fixedHeight height)
                          ) ]
                    | PanelSurface.RightDrawer
                    | PanelSurface.CenteredModal ->
                        let scrolling =
                            not (TerminalLayout.isBrowser panel.name) && panel.name <> PanelKind.Reader

                        renderCenteredModal FocusRegion.Panel scrolling activePageId panel escape


        member _.Render() =
            Ui.layers layers
            |> fun content ->
                match host.Avatar, avatarStage with
                | Some value, AvatarLayout.LeftStage stageCols when fullColumns > stageCols + 1 ->
                    let separator = TerminalTheme.foreground host.Palette.Hairline

                    let divider =
                        Ui.styled separator (String.replicate (max 1 fullLines) (if simple then "|\n" else "│\n"))
                        |> Ui.fixedWidth 1
                        |> Ui.fixedHeight fullLines

                    Ui.horizontal
                        [ value.RenderStage(stageCols, fullLines, host.Palette)
                          divider
                          content |> Ui.fill ]
                | Some value, AvatarLayout.TopCameo stageRows when stageRows > 0 && fullLines > stageRows ->
                    Ui.vertical [ value.RenderStage(fullColumns, stageRows, host.Palette); content |> Ui.fill ]
                | _ -> content
            |> Ui.paint
                { Style.Default with
                    Background = host.Palette.Background }
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings

                if avatarStage <> AvatarLayout.Hidden then
                    host.Avatar
                    |> Option.iter (fun value -> value.BindShortcuts(bindings, ClientKeys.reservedPresses))

                bindAction bindings KeyActionId.OmniPalette (fun () ->
                    if ClientComposer.omniPaletteVisible host.State then
                        host.Act ClientAction.CloseOmniPalette
                    else
                        host.Act ClientAction.OpenOmniPalette)

                bindAction bindings KeyActionId.PanelDismiss escape

                bindAction bindings KeyActionId.ComposerInterrupt (fun () -> host.Act ClientAction.DismissOrInterrupt))
