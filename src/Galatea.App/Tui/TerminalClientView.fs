namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

module internal TerminalClientView =
    type FrameInputs =
        { columns: int
          lines: int
          palette: TerminalPalette
          pulse: int
          dispatch: ClientAction -> unit
          copy: string -> unit
          currentReader: ReaderKey -> TranscriptState
          prepareReader: ReaderKey -> TranscriptState -> unit
          renderAvatar: (int -> int -> AvatarInteraction -> bool -> (string * bool) option -> Element) option }

    let private safe = CommandSuggestions.safe
    let private bindAction = TerminalKeys.bindAction

    let private buildLiveRack
        (palette: TerminalPalette)
        (act: ClientAction -> unit)
        (effectiveWorkRows: int)
        (parentSessionId: string option)
        (childSessions: SessionSnapshot list)
        (rackWidth: int)
        =
        let sectionTitle label action =
            Ui.spans
                Ellipsis
                [ [ Ui.span
                        ("◇ " + label)
                        (TerminalTheme.foreground palette.Accent
                         |> Style.withAttributes TextAttributes.Bold) ] ]
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> action ()))


        let items =
            [ yield sectionTitle "Subagents" (fun () -> act (ClientAction.OpenPanel PanelKind.Sessions))

              for parentId in Option.toList parentSessionId do
                  yield
                      Ui.spans
                          Ellipsis
                          [ [ Ui.span "  ↑ Parent Session" (TerminalTheme.foreground palette.SecondaryAccent) ] ]
                      |> Ui.fixedHeight 1
                      |> Ui.bind (fun bindings ->
                          bindings.Click <- Some(fun _ -> act (ClientAction.SelectSession parentId)))

              for child in List.truncate 5 childSessions do
                  let stateColor =
                      match child.state with
                      | SessionRunState.Running -> palette.Accent
                      | SessionRunState.Waiting -> palette.Attention
                      | _ -> palette.Muted

                  let title = safe (SessionDisplay.snapshot child)

                  yield
                      Ui.spans
                          Ellipsis
                          [ [ Ui.span "  ● " (TerminalTheme.foreground stateColor)
                              Ui.span title (TerminalTheme.foreground palette.Foreground) ] ]
                      |> Ui.fixedHeight 1
                      |> Ui.bind (fun bindings ->
                          bindings.Click <- Some(fun _ -> act (ClientAction.SelectSession child.session))) ]

        let topPad = if effectiveWorkRows >= 8 then 1 else 0

        Ui.vertical items
        |> Ui.pad 1 1 topPad 0
        |> Ui.key "live.rack"
        |> Ui.fixedWidth rackWidth
        |> Ui.fillHeight

    let private buildSubagentStrip
        (palette: TerminalPalette)
        (parentSessionId: string option)
        (childSessions: SessionSnapshot list)
        =
        let spans =
            [ yield Ui.span "◇ Subagents  " (TerminalTheme.foreground palette.SecondaryAccent)
              if parentSessionId.IsSome then
                  yield Ui.span "↑Parent  " (TerminalTheme.foreground palette.Accent)
              for index = 0 to min 3 (childSessions.Length - 1) do
                  let child = childSessions[index]

                  let title = ClientChrome.abbreviate 16 (safe (SessionDisplay.snapshot child))

                  yield Ui.span (sprintf "%s (%s)  " title child.state.key) (TerminalTheme.foreground palette.Muted) ]

        Ui.spans Ellipsis [ spans ]
        |> Ui.pad 1 1 0 0
        |> Ui.key "subagents.strip"
        |> Ui.fixedHeight 1


    let private composerWidget (palette: TerminalPalette) dispatch (snapshot: ClientSnapshot) =
        let conversation = ClientState.conversation snapshot
        let editor = ClientState.composerEditor snapshot

        let setEditor value =
            dispatch (ClientAction.SetEditor(ClientState.composerKey snapshot, value))

        let prompt =
            if conversation.shellMode then "┃! "
            elif ClientState.executionActive snapshot then "┃· "
            else "┃ "

        let configureComposer (bindings: Bindings) =
            TerminalKeys.configureEditing
                editor
                setEditor
                (fun () -> dispatch ClientAction.HandleInterrupt)
                (fun () -> dispatch ClientAction.ComposerDelete)
                (fun () -> dispatch ClientAction.ComposerDismiss)
                bindings

            bindings.Bind(KeyPress.Of Key.Backspace, fun () -> dispatch ClientAction.ComposerBackspace)

            for key, delta in [ Key.Up, -1; Key.Down, 1 ] do
                let textColumns = max 1 (bindings.Bounds.Width - TextWidth.measure prompt)
                bindings.Bind(KeyPress.Of key, fun () -> dispatch (ClientAction.ComposerVertical(delta, textColumns)))

            bindings.Bind(KeyPress.Of Key.Tab, fun () -> dispatch ClientAction.ComposerTab)

            let copySelection () =
                dispatch ClientAction.CopyComposerSelection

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
                                        copySelection () }))

            let doubleClick = bindings.DoubleClick

            bindings.DoubleClick <-
                Some(fun args ->
                    doubleClick |> Option.iter (fun handler -> handler args)
                    copySelection ())

            bindings.Text <-
                Some(fun text ->
                    dispatch (ClientAction.TypeComposerText text)
                    true)

            let referenceOpen =
                snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.Reference)

            bindings.TextBatchBoundary <-
                Some(fun part ->
                    part = "/"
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
            { Editor = editor
              OnChange = setEditor
              Prompt = prompt
              PromptStyle =
                TerminalTheme.foreground (
                    if conversation.shellMode then
                        palette.Attention
                    elif ClientState.composerFocused snapshot then
                        palette.Accent
                    else
                        palette.Foreground
                )
                |> Style.withAttributes (
                    if ClientState.composerFocused snapshot then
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

    let private conversationWidget (inputs: FrameInputs) (snapshot: ClientSnapshot) avatarStage columns =
        let dispatch = inputs.dispatch
        let conversation = ClientState.conversation snapshot
        let readerKey = ReaderKey.Conversation snapshot.selected
        let reader = snapshot.interaction.reader readerKey
        let currentReader () = inputs.currentReader readerKey

        let setReader value =
            dispatch (ClientAction.SetReader(readerKey, value))

        let escape () = dispatch ClientAction.Escape
        let framePulse = inputs.pulse

        let emptySigil =
            if
                avatarStage = AvatarLayout.Hidden
                && snapshot.panel.IsNone
                && conversation.session.IsNone
                && reader.Entries.IsEmpty
            then
                Some conversation.workdir
            else
                None

        let choreo = OscilloscopeView.choreography snapshot
        let rewindScrub = RewindPanel.rewindScrub snapshot

        let spineTip =
            match ClientChrome.activity snapshot with
            | Some(_, desc) when reader.Follow ->
                let glyph = ClientChrome.pulseGlyph framePulse

                let waveTail =
                    if inputs.renderAvatar.IsNone && columns >= 64 then
                        [ Ui.span
                              ("  " + OscilloscopeView.compactStrip choreo framePulse)
                              (TerminalTheme.foreground inputs.palette.Accent
                               |> Style.withAttributes TextAttributes.Dim) ]
                    else
                        []

                Some(
                    [ Ui.span ("  " + glyph + " ") (TerminalTheme.foreground inputs.palette.Accent)
                      Ui.span desc (TerminalTheme.foreground inputs.palette.Muted) ]
                    @ waveTail
                )
            | _ -> None

        ConversationView.elementWithChrome
            "conversation"
            inputs.palette
            reader
            currentReader
            setReader
            inputs.copy
            (fun () -> dispatch (ClientAction.CopySelection readerKey))
            (ClientAction.ToggleDetails >> dispatch)
            (fun () ->
                if conversation.cursor.IsSome then
                    dispatch (ClientAction.LoadHistory(conversation.cursor, None)))
            (fun target -> dispatch (ClientAction.OpenConversationLink(snapshot.selected, target)))
            (fun () -> dispatch (ClientAction.FocusRegion FocusRegion.Composer))
            (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindings.Remove(KeyPress.Of Key.Space)
                bindings.Remove(KeyPress.Of Key.Escape)

                bindAction bindings KeyActionId.ConversationSelect (fun () ->
                    setReader ((currentReader ()).ToggleKeyboardSelection()))

                bindAction bindings KeyActionId.PanelDismiss escape

                if reader.Selection.IsSome then
                    bindAction bindings KeyActionId.ConversationClearSelection (fun () ->
                        setReader ((currentReader ()).ClearSelection())))
            emptySigil
            spineTip
            (choreo, framePulse)
            rewindScrub
        |> Ui.inRegion FocusRegion.Conversation
        |> Ui.fill

    let private fullStageSubtitle snapshot (reader: TranscriptState) =
        let latestAssistantLine () =
            reader.Entries
            |> List.tryFindBack (fun entry ->
                entry.kind = TranscriptKind.AssistantMessage
                && not (String.IsNullOrWhiteSpace entry.text))
            |> Option.bind (fun entry ->
                entry.text.Split('\n')
                |> Array.map _.Trim()
                |> Array.tryFindBack (fun line -> line <> ""))

        match ClientChrome.activity snapshot with
        | Some(_, desc) ->
            match latestAssistantLine () with
            | Some line when
                reader.Entries
                |> List.tryLast
                |> Option.exists (fun e -> e.kind = TranscriptKind.AssistantMessage && e.state = ItemState.Streaming)
                ->
                Some(safe line, true)
            | _ -> Some(safe desc, false)
        | None -> latestAssistantLine () |> Option.map (fun line -> safe line, true)

    let render (inputs: FrameInputs) (snapshot: ClientSnapshot) =
        let dispatch = inputs.dispatch
        let escape () = dispatch ClientAction.Escape
        let framePulse = inputs.pulse
        let fullColumns, fullLines = max 1 inputs.columns, max 1 inputs.lines
        let avatarStage = ClientComposer.avatarLayout fullColumns fullLines snapshot

        let columns, lines =
            match avatarStage with
            | AvatarLayout.LeftStage stageCols when fullColumns > stageCols ->
                max 1 (fullColumns - stageCols), fullLines
            | AvatarLayout.TopCameo stageRows when fullLines > stageRows -> fullColumns, max 1 (fullLines - stageRows)
            | _ -> fullColumns, fullLines

        let conversation = ClientState.conversation snapshot
        let reader = snapshot.interaction.reader (ReaderKey.Conversation snapshot.selected)
        let layout = ClientComposer.layout columns lines snapshot
        let conversationWidget = conversationWidget inputs snapshot avatarStage columns
        let editorWidget = composerWidget inputs.palette dispatch snapshot

        let childSessions = ClientChrome.childSessions snapshot
        let parentSessionId = ClientState.selectedSession snapshot |> Option.bind _.parent

        let frameOmni = snapshot.interaction.omniPalette
        let frameSlashCompletion = CommandSuggestions.slash snapshot

        let effectiveWorkRows = max 1 layout.workRows

        let dockedGateRows =
            match snapshot.panel with
            | Some panel when
                panel.name = PanelKind.Rename
                || panel.name = PanelKind.Close
                || panel.name = PanelKind.Leave
                ->
                min 7 effectiveWorkRows
            | _ when effectiveWorkRows >= 12 -> min 12 (max 7 (effectiveWorkRows * 45 / 100))
            | _ -> effectiveWorkRows

        let bottomSheetPanel =
            match snapshot.panel with
            | Some panel when TerminalLayout.isBottomSheet panel.name -> Some panel
            | _ -> None

        let drawerWidth = max 1 (columns - 4)
        let drawerLimit = TerminalLayout.drawerHeight lines layout.headerRows lines

        let panelWidget (panel: ClientPanel) =
            let width =
                match TerminalLayout.panelSurface panel.name with
                | PanelSurface.DockedGate -> columns
                | PanelSurface.BottomSheet -> drawerWidth
                | PanelSurface.ReferencePopup -> max 1 (columns - 6)

            let height =
                match TerminalLayout.panelSurface panel.name with
                | PanelSurface.DockedGate -> dockedGateRows
                | PanelSurface.BottomSheet -> drawerLimit
                | PanelSurface.ReferencePopup -> max 1 (min 18 effectiveWorkRows - 2)

            TerminalPanels.render
                dispatch
                inputs.palette
                snapshot
                panel
                width
                height
                inputs.currentReader
                inputs.prepareReader

        let drawer =
            bottomSheetPanel
            |> Option.map (fun panel ->
                let content = panelWidget panel

                let rows =
                    if panel.name = PanelKind.PathPicker then
                        drawerLimit
                    else
                        TerminalLayout.drawerHeight lines layout.headerRows (UiMeasure.height content drawerWidth)

                panel, content, rows)

        let conversationRows =
            drawer
            |> Option.map (fun (_, _, rows) -> lines - layout.headerRows - 1 - rows)
            |> Option.defaultValue effectiveWorkRows

        let hasRackSignals = not childSessions.IsEmpty || parentSessionId.IsSome

        let liveRackVisible =
            snapshot.panel.IsNone
            && columns >= 116
            && effectiveWorkRows >= 8
            && hasRackSignals

        let subagentStripVisible =
            not liveRackVisible
            && (not childSessions.IsEmpty || parentSessionId.IsSome)
            && conversationRows >= 8

        let conversationView =
            let padding = if conversationRows >= 8 then 1 else 0
            let padded = Ui.pad 1 1 padding padding conversationWidget |> Ui.fill

            let withRack =
                if liveRackVisible then
                    let rack =
                        buildLiveRack inputs.palette dispatch effectiveWorkRows parentSessionId childSessions 28

                    Ui.horizontal [ padded |> Ui.fillWidth; rack ] |> Ui.fill
                else
                    padded

            if subagentStripVisible then
                Ui.vertical
                    [ buildSubagentStrip inputs.palette parentSessionId childSessions
                      withRack |> Ui.fill ]
                |> Ui.fill
            else
                withRack

        let renderPanel (panel: ClientPanel) content =
            let content =
                if not (TerminalPanels.isSelfScrolling panel.name) then
                    Ui.scroll content
                    |> Ui.key (PanelControlKey.scroll panel.name PanelScroll.Content)
                    |> Ui.fill
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureNavigation bindings
                        bindAction bindings KeyActionId.PanelDismiss escape)
                else
                    content.Fill()

            Ui.vertical [ content ]
            |> Ui.inRegion FocusRegion.Panel
            |> Ui.fill
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureNavigation bindings
                bindAction bindings KeyActionId.PanelDismiss escape)

        let content =
            match snapshot.panel with
            | Some gatePanel when TerminalLayout.isDockedGate gatePanel.name ->
                if effectiveWorkRows >= 10 then
                    let dividerColor =
                        if gatePanel.name = PanelKind.Question then
                            let isApproval =
                                match gatePanel.state with
                                | PanelState.Question(Some q) -> (ClientState.userApprovalCall q.id snapshot).IsSome
                                | _ -> false

                            if isApproval then
                                inputs.palette.SecondaryAccent
                            else
                                inputs.palette.Attention
                        else
                            inputs.palette.Hairline

                    let divider =
                        Ui.spans
                            Clip
                            [ [ Ui.span (String.replicate (max 1 columns) "─") (TerminalTheme.foreground dividerColor) ] ]
                        |> Ui.fixedHeight 1

                    Ui.vertical
                        [ conversationView |> Ui.fill
                          divider
                          Ui.pad 1 1 0 0 (renderPanel gatePanel (panelWidget gatePanel))
                          |> Ui.fixedHeight dockedGateRows ]
                    |> Ui.fill
                else
                    renderPanel gatePanel (panelWidget gatePanel)
            | _ ->
                match drawer with
                | Some(active, panel, rows) ->
                    let divider =
                        Ui.spans
                            Clip
                            [ [ Ui.span
                                    (String.replicate columns "─")
                                    (TerminalTheme.foreground inputs.palette.Hairline) ] ]
                        |> Ui.key "drawer.divider"
                        |> Ui.fixedHeight 1

                    Ui.vertical
                        [ if conversationRows > 0 then
                              conversationView
                          divider
                          renderPanel active panel
                          |> Ui.pad 2 2 0 0
                          |> Ui.key "inspector.sheet"
                          |> Ui.focusScope
                          |> Ui.fixedHeight rows ]
                    |> Ui.fill
                | None -> conversationView

        let screen =
            ClientBottomPane.render
                inputs.palette
                columns
                layout
                snapshot
                reader
                framePulse
                content
                editorWidget
                { dispatch = dispatch
                  reconnect = (fun () -> dispatch ClientAction.Reconnect)
                  exitShell = (fun () -> dispatch (ClientAction.SetShellMode false))
                  jumpToLatest = (fun () -> dispatch ClientAction.JumpToLatest) }

        let tooSmall =
            columns < (if conversation.shellMode then 28 else 20)
            || lines < layout.minimumRows

        let conversationLayers =
            if tooSmall then
                [ Ui.layer (Ui.wrapped "Resize terminal to continue." |> Ui.fill) ]
            elif frameOmni.IsSome then
                [ Ui.layer screen ]
            else
                match (if lines >= 6 then frameSlashCompletion else None) with
                | Some slashComp ->
                    [ Ui.layer screen
                      Ui.layer (
                          CommandCard.render
                              inputs.palette
                              dispatch
                              snapshot
                              (columns, lines)
                              (fun height -> max layout.headerRows (layout.headerRows + layout.workRows - height))
                              None
                              slashComp
                              (ClientAction.AcceptSlash >> dispatch)
                              (ClientAction.MoveSlash >> dispatch)
                      ) ]
                | None ->
                    match snapshot.panel with
                    | Some panel when TerminalLayout.panelSurface panel.name = PanelSurface.ReferencePopup ->
                        let popup = panelWidget panel

                        let height = min (max 1 layout.workRows) (UiMeasure.height popup (columns - 2) + 2)
                        let top = max layout.headerRows (layout.headerRows + layout.workRows - height)

                        [ Ui.layer screen
                          Ui.layer (
                              Ui.placed
                                  1
                                  top
                                  (Ui.paint
                                      { Style.Default with
                                          Background = Color.Default }
                                      popup
                                   |> Ui.fixedWidth (max 1 (columns - 2))
                                   |> Ui.fixedHeight height)
                          ) ]
                    | _ -> [ Ui.layer screen ]


        let viewport = Ui.layers conversationLayers

        let baseViewport =
            match inputs.renderAvatar, snapshot.interaction.avatar, avatarStage with
            | Some renderAvatar, Some avatar, AvatarLayout.FullStage ->
                renderAvatar fullColumns fullLines avatar true (fullStageSubtitle snapshot reader)
            | Some renderAvatar, Some avatar, AvatarLayout.LeftStage stageCols when fullColumns > stageCols ->
                Ui.horizontal [ renderAvatar stageCols fullLines avatar false None; viewport |> Ui.fill ]
            | Some renderAvatar, Some avatar, AvatarLayout.TopCameo stageRows when
                stageRows > 0 && fullLines > stageRows
                ->
                Ui.vertical [ renderAvatar fullColumns stageRows avatar false None; viewport |> Ui.fill ]
            | _ -> viewport

        let rootLayers =
            match frameOmni with
            | Some omni when not tooSmall && fullLines >= 6 ->
                [ Ui.layer baseViewport
                  Ui.scrimModal
                      (Some(fun () -> dispatch ClientAction.CloseOmniPalette))
                      (CommandCard.render
                          inputs.palette
                          dispatch
                          snapshot
                          (fullColumns, fullLines)
                          (fun height -> max 0 ((fullLines - height) / 2))
                          (Some omni.editor)
                          (CommandSuggestions.omni omni snapshot)
                          (Some >> ClientAction.AcceptOmni >> dispatch)
                          (ClientAction.MoveOmni >> dispatch)) ]
            | _ -> [ Ui.layer baseViewport ]

        Ui.layers rootLayers
        |> Ui.paint
            { Style.Default with
                Background = inputs.palette.Background }
        |> Ui.bind (fun bindings ->
            TerminalKeys.configureNavigation bindings

            bindAction bindings KeyActionId.OmniPalette (fun () -> dispatch ClientAction.ToggleOmniPalette)

            bindAction bindings KeyActionId.PanelDismiss escape

            bindAction bindings KeyActionId.ComposerInterrupt (fun () -> dispatch ClientAction.DismissOrInterrupt))
