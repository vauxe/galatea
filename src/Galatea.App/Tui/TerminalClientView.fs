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
          renderAvatar: (int -> int -> AvatarInteraction -> Element * Element option) option }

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


    let private buildMembers (palette: TerminalPalette) dispatch compact width (view: ChannelView) =
        let controls =
            [ for member_ in view.snapshot.members do
                  let label = safe (ChannelPanels.memberText view.snapshot member_)

                  let tone =
                      if member_.question.IsSome then
                          palette.Attention
                      elif member_.state = Some SessionRunState.Running then
                          palette.Accent
                      else
                          palette.Foreground

                  if member_.actor_kind = ChannelActorKind.Session then
                      yield
                          Ui.styledButton
                              (TerminalTheme.foreground tone)
                              (ClientChrome.abbreviate (max 1 (width - 4)) label)
                              (fun () -> dispatch (ClientAction.OpenChannelSession member_.actor_id))
                          |> Ui.key ("channel:member:" + member_.actor_id)
                          |> Ui.bind TerminalKeys.configureControl
                  else
                      yield
                          Ui.spans Ellipsis [ [ Ui.span label (TerminalTheme.foreground tone) ] ]
                          |> Ui.fixedHeight 1 ]

        if compact then
            Ui.flow controls
            |> Ui.scroll
            |> Ui.key "channel.members"
            |> Ui.pad 1 1 0 0
            |> Ui.fixedHeight 1
        else
            Ui.vertical
                [ Ui.spans Ellipsis [ [ TerminalTheme.strong palette "Members" ] ]
                  |> Ui.fixedHeight 1
                  yield! controls ]
            |> Ui.scroll
            |> Ui.key "channel.members"
            |> Ui.pad 1 1 1 0
            |> Ui.fixedWidth width
            |> Ui.fillHeight

    let private composerWidget (palette: TerminalPalette) pulse dispatch (snapshot: ClientSnapshot) =
        let shell = ClientState.shellMode snapshot
        let editor = ClientState.composerEditor snapshot

        let setEditor value =
            if snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help) then
                dispatch ClientAction.ClosePanel

            dispatch (ClientAction.SetEditor(ClientState.composerKey snapshot, value))

        let prompt =
            if shell then
                "! "
            elif ClientState.executionActive snapshot then
                ClientChrome.pulseGlyph pulse + " "
            else
                "❯ "

        let promptColor =
            if shell then
                palette.Attention
            else
                match ClientState.permissionMode None snapshot with
                | SessionPermissionMode.Auto -> palette.Accent
                | SessionPermissionMode.Ask -> palette.SecondaryAccent
                | SessionPermissionMode.Plan -> palette.Attention
                | SessionPermissionMode.Bypass -> palette.Error

        let configureComposer (bindings: Bindings) =
            TerminalKeys.configureEditing
                editor
                setEditor
                (fun () -> dispatch ClientAction.HandleInterrupt)
                (fun () -> dispatch ClientAction.ComposerDelete)
                (fun () -> dispatch ClientAction.ComposerDismiss)
                bindings

            bindings.Bind(KeyPress.Of Key.Backspace, fun () -> dispatch ClientAction.ComposerBackspace)

            if snapshot.panel.IsNone && not (ClientState.omniPaletteVisible snapshot) then
                bindAction bindings KeyActionId.OpenExternalEditor (fun () -> dispatch ClientAction.OpenExternalEditor)

                if snapshot.activeChannel.IsNone && not shell then
                    bindAction bindings KeyActionId.PasteImage (fun () -> dispatch ClientAction.PasteImage)

            for key, delta in [ Key.Up, -1; Key.Down, 1 ] do
                let textColumns = max 1 (bindings.Bounds.Width - TextWidth.measure prompt)
                bindings.Bind(KeyPress.Of key, fun () -> dispatch (ClientAction.ComposerVertical(delta, textColumns)))

            bindings.Bind(KeyPress.Of Key.Tab, fun () -> dispatch ClientAction.ComposerTab)

            if not (snapshot.interaction.reader snapshot.readerKey).Follow then
                bindings.Bind(KeyPress.Of Key.End, fun () -> dispatch ClientAction.JumpToLatest)

            if ClientState.panelFree snapshot && snapshot.activeChannel.IsNone && not shell then
                bindAction bindings KeyActionId.PanelPreviousControl (fun () ->
                    dispatch ClientAction.CyclePermissionMode)

            if not (ClientState.omniPaletteVisible snapshot) then
                bindAction bindings KeyActionId.PromptHistory (fun () ->
                    dispatch (ClientAction.OpenPanel PanelKind.PromptHistory))

            if
                editor.Length = 0
                && not shell
                && snapshot.panel.IsNone
                && not (ClientState.omniPaletteVisible snapshot)
            then
                bindings.Bind(
                    KeyPress.Of(Key.Character "?"),
                    fun () -> dispatch (ClientAction.OpenPanel PanelKind.Help)
                )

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
                TerminalTheme.foreground promptColor
                |> Style.withAttributes (
                    if ClientState.composerFocused snapshot then
                        TextAttributes.Bold
                    else
                        TextAttributes.None
                )
              Placeholder =
                if shell then
                    "Enter a shell command"
                else if not snapshot.connected then
                    "Offline · reconnect to send"
                else
                    match snapshot.activeChannel with
                    | Some view ->
                        ClientChannels.postReason snapshot view
                        |> Option.defaultValue ("Message #" + safe view.snapshot.title)
                    | None -> "Message Galatea"
              Wrap = true
              Multiline = true
              MinimumRows = 1
              MaximumRows = 6 }
        |> Ui.composerKey ComposerControl.Editor
        |> Ui.bind configureComposer

    let private conversationWidget (inputs: FrameInputs) (snapshot: ClientSnapshot) backdropActive =
        let dispatch = inputs.dispatch
        let conversation = ClientState.conversation snapshot
        let readerKey = snapshot.readerKey
        let reader = snapshot.interaction.reader readerKey
        let currentReader () = inputs.currentReader readerKey

        let setReader value =
            dispatch (ClientAction.SetReader(readerKey, value))

        let escape () = dispatch ClientAction.Escape
        let framePulse = inputs.pulse

        let emptySigil =
            if
                not backdropActive
                && (snapshot.panel
                    |> Option.forall (fun panel ->
                        TerminalLayout.panelSurface panel.name = PanelSurface.InlineShortcuts))
                && snapshot.activeChannel.IsNone
                && conversation.session.IsNone
                && reader.Entries.IsEmpty
            then
                Some conversation.workdir
            else
                None

        let rewindScrub = RewindPanel.rewindScrub snapshot

        let spineTip =
            match ClientChrome.activity snapshot with
            | Some(_, desc) when reader.Follow ->
                let glyph = ClientChrome.pulseGlyph framePulse

                Some(
                    [ Ui.span ("  " + glyph + " ") (TerminalTheme.foreground inputs.palette.Accent)
                      Ui.span desc (TerminalTheme.foreground inputs.palette.Muted) ]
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
            (fun id ->
                if snapshot.activeChannel.IsNone then
                    dispatch (ClientAction.ToggleDetails id))
            (fun () ->
                if snapshot.activeChannel.IsNone && conversation.cursor.IsSome then
                    dispatch (ClientAction.LoadHistory(conversation.cursor, None)))
            (fun target -> dispatch (ClientAction.OpenConversationLink(snapshot.selected, target)))
            (fun () -> dispatch (ClientAction.FocusRegion FocusRegion.Composer))
            (fun bindings ->
                TerminalKeys.configureNavigation bindings

                if
                    ClientState.panelFree snapshot
                    && snapshot.activeChannel.IsNone
                    && not (ClientState.shellMode snapshot)
                then
                    bindAction bindings KeyActionId.PanelPreviousControl (fun () ->
                        dispatch ClientAction.CyclePermissionMode)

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
            rewindScrub
        |> Ui.inRegion FocusRegion.Conversation
        |> Ui.fill

    let private avatarSubtitle snapshot (reader: TranscriptState) =
        let latestAssistantLine () =
            reader.Entries
            |> List.tryFindBack (fun entry ->
                entry.kind = TranscriptKind.AssistantMessage
                && not (String.IsNullOrWhiteSpace entry.text))
            |> Option.bind (fun entry ->
                let text = entry.text
                let mutable finish = text.Length

                while finish > 0 && Char.IsWhiteSpace text[finish - 1] do
                    finish <- finish - 1

                if finish = 0 then
                    None
                else
                    let start = text.LastIndexOf('\n', finish - 1) + 1
                    Some(text.AsSpan(start, finish - start).TrimStart().ToString()))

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

    let private avatarHint (palette: TerminalPalette) columns dispatch snapshot reader =
        let showUi () =
            dispatch (ClientAction.Avatar(AvatarAction.SetUiHidden false))

        let restore = "Esc show UI"
        let display = " · " + ClientKeys.avatarDisplayHint
        let camera = " · Arrows orbit · +/- zoom · Space pause"

        let secondary =
            if TextWidth.measure (restore + camera + display) <= columns then
                camera + display
            elif TextWidth.measure (restore + display) <= columns then
                display
            else
                ""

        let controls =
            Ui.spans
                Ellipsis
                [ [ Ui.span restore (TerminalTheme.foreground palette.Accent)
                    Ui.span secondary (TerminalTheme.foreground palette.Muted) ] ]
            |> Ui.fixedWidth (TextWidth.measure (restore + secondary))
            |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> showUi ()))

        Ui.horizontal
            [ controls
              match avatarSubtitle snapshot reader with
              | Some(message, reply) ->
                  let color = if reply then palette.Foreground else palette.Muted

                  Ui.spans Ellipsis [ [ Ui.span ("  ·  " + message) (TerminalTheme.foreground color) ] ]
                  |> Ui.fillWidth
              | None -> () ]
        |> Ui.fixedHeight 1

    let private conversationPane
        (inputs: FrameInputs)
        (snapshot: ClientSnapshot)
        columns
        effectiveWorkRows
        conversationRows
        showRack
        scrim
        conversation
        =
        let dispatch = inputs.dispatch
        let channel = snapshot.activeChannel

        let childSessions =
            if channel.IsSome then
                []
            else
                ClientChrome.childSessions snapshot

        let parentSessionId =
            if channel.IsSome then
                None
            else
                ClientState.selectedSession snapshot |> Option.bind _.parent

        let hasRackSignals =
            showRack
            && (channel.IsSome || not childSessions.IsEmpty || parentSessionId.IsSome)

        let liveRackVisible =
            snapshot.panel.IsNone
            && columns >= 116
            && effectiveWorkRows >= 8
            && hasRackSignals

        let subagentStripVisible =
            not liveRackVisible
            && hasRackSignals
            && conversationRows >= (if channel.IsSome then 4 else 8)

        let padding = if conversationRows >= 8 then 1 else 0
        let padded = Ui.pad 1 1 0 padding conversation |> Ui.fill

        let withRack =
            if liveRackVisible then
                let rack =
                    match channel with
                    | Some view -> buildMembers inputs.palette dispatch false 28 view
                    | None -> buildLiveRack inputs.palette dispatch effectiveWorkRows parentSessionId childSessions 28

                Ui.horizontal [ padded |> Ui.fillWidth; rack ] |> Ui.fill
            else
                padded

        let content =
            if subagentStripVisible then
                Ui.vertical
                    [ (match channel with
                       | Some view -> buildMembers inputs.palette dispatch true (max 1 (columns - 2)) view
                       | None -> buildSubagentStrip inputs.palette parentSessionId childSessions)
                      withRack |> Ui.fill ]
                |> Ui.fill
            else
                withRack

        if
            (snapshot.interaction.reader snapshot.readerKey).Entries.IsEmpty
            && not hasRackSignals
        then
            content
        else
            scrim content

    let internal questionIsApproval question (snapshot: ClientSnapshot) =
        let visible =
            match snapshot.active with
            | ActiveSurface.Channel _ -> ClientChannels.currentQuestion snapshot |> Option.map (fun (_, _, q) -> q)
            | ActiveSurface.Session _ -> question

        visible |> Option.exists QuestionSnapshot.isApproval

    let private workPane
        (inputs: FrameInputs)
        (snapshot: ClientSnapshot)
        columns
        effectiveWorkRows
        dockedGateRows
        conversationRows
        scrim
        panelWidget
        drawer
        conversationView
        =
        let escape () = inputs.dispatch ClientAction.Escape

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

        match snapshot.panel with
        | Some gatePanel when TerminalLayout.isDockedGate gatePanel.name ->
            if effectiveWorkRows >= 10 then
                let dividerColor =
                    if gatePanel.name = PanelKind.Question then
                        let isApproval =
                            match gatePanel.state with
                            | PanelState.Question question -> questionIsApproval question snapshot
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
                      |> Ui.fixedHeight dockedGateRows
                      |> scrim ]
                |> Ui.fill
            else
                renderPanel gatePanel (panelWidget gatePanel) |> scrim
        | _ ->
            match drawer with
            | Some(active, panel, rows) ->
                let divider =
                    Ui.spans
                        Clip
                        [ [ Ui.span (String.replicate columns "─") (TerminalTheme.foreground inputs.palette.Hairline) ] ]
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
                      |> Ui.fixedHeight rows
                      |> scrim ]
                |> Ui.fill
            | None -> conversationView

    let private overlays
        (inputs: FrameInputs)
        (snapshot: ClientSnapshot)
        columns
        lines
        (layout: TerminalLayout)
        cardSurface
        scrim
        panelWidget
        screen
        =
        let dispatch = inputs.dispatch
        let shell = ClientState.shellMode snapshot
        let frameOmni = snapshot.interaction.omniPalette
        let frameSlashCompletion = CommandSuggestions.slash snapshot
        let tooSmall = columns < (if shell then 28 else 20) || lines < layout.minimumRows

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
                          InlineTray.render
                              inputs.palette
                              cardSurface
                              columns
                              layout.workRows
                              layout.workRows
                              slashComp
                              (ClientAction.AcceptSlash >> dispatch)
                              (ClientAction.MoveSlash >> dispatch)
                      ) ]
                | None ->
                    match snapshot.panel with
                    | Some panel when TerminalLayout.panelSurface panel.name = PanelSurface.ReferencePopup ->
                        let popup = panelWidget panel

                        let height = min (max 1 layout.workRows) (UiMeasure.height popup (columns - 2) + 2)
                        let top = max 0 (layout.workRows - height)

                        [ Ui.layer screen
                          Ui.layer (
                              Ui.placed
                                  1
                                  top
                                  (Ui.paint Style.Default popup
                                   |> Ui.fixedWidth (max 1 (columns - 2))
                                   |> Ui.fixedHeight height
                                   |> scrim)
                          ) ]
                    | _ -> [ Ui.layer screen ]


        [ yield! conversationLayers

          match frameOmni with
          | Some omni when not tooSmall && lines >= 6 ->
              yield
                  Ui.scrimModal
                      (Some(fun () -> dispatch ClientAction.CloseOmniPalette))
                      (OmniModal.render
                          inputs.palette
                          cardSurface
                          dispatch
                          (columns, lines)
                          omni.editor
                          (CommandSuggestions.omni omni snapshot)
                          (Some >> ClientAction.AcceptOmni >> dispatch)
                          (ClientAction.MoveOmni >> dispatch))
          | _ -> () ]

    let private agentLayers (inputs: FrameInputs) (snapshot: ClientSnapshot) columns lines backdropActive =
        let dispatch = inputs.dispatch
        let reader = snapshot.interaction.reader (snapshot.readerKey)
        let layout = ClientComposer.layout columns lines snapshot

        let frameOmni = snapshot.interaction.omniPalette
        let frameSlashCompletion = CommandSuggestions.slash snapshot

        let emptyLanding =
            snapshot.activeChannel.IsNone
            && reader.Entries.IsEmpty
            && (snapshot.panel
                |> Option.forall (fun panel -> TerminalLayout.panelSurface panel.name = PanelSurface.InlineShortcuts))
            && frameOmni.IsNone
            && frameSlashCompletion.IsNone
            && not (ClientState.hasQuestions snapshot)

        let frost amount child =
            if backdropActive then
                Ui.frostedScrim inputs.palette.Scrim amount child
            else
                child

        let chrome child =
            frost (if emptyLanding then 0.72 else 0.76) child

        let scrim child = frost 0.76 child
        let cardSurface = if backdropActive then Some scrim else None

        let conversationWidget =
            if backdropActive && emptyLanding then
                Ui.empty |> Ui.fill
            else
                conversationWidget inputs snapshot backdropActive

        let editorWidget = composerWidget inputs.palette inputs.pulse dispatch snapshot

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
                | PanelSurface.InlineShortcuts -> columns

            let height =
                match TerminalLayout.panelSurface panel.name with
                | PanelSurface.DockedGate -> dockedGateRows
                | PanelSurface.BottomSheet -> drawerLimit
                | PanelSurface.ReferencePopup -> max 1 (min 18 effectiveWorkRows - 2)
                | PanelSurface.InlineShortcuts -> layout.shortcutRows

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

        let conversationView =
            conversationPane
                inputs
                snapshot
                columns
                effectiveWorkRows
                conversationRows
                (not backdropActive || not emptyLanding)
                scrim
                conversationWidget

        let content =
            workPane
                inputs
                snapshot
                columns
                effectiveWorkRows
                dockedGateRows
                conversationRows
                scrim
                panelWidget
                drawer
                conversationView

        let screen =
            ClientBottomPane.render
                inputs.palette
                columns
                layout
                snapshot
                reader
                inputs.pulse
                content
                editorWidget
                (snapshot.panel
                 |> Option.filter (fun panel -> panel.name = PanelKind.Help)
                 |> Option.map (fun panel ->
                     ShortcutTray.render inputs.palette columns lines layout.shortcutRows snapshot panel dispatch))
                (if backdropActive then Some chrome else None)
                { dispatch = dispatch
                  reconnect = (fun () -> dispatch ClientAction.Reconnect)
                  jumpToLatest = (fun () -> dispatch ClientAction.JumpToLatest) }

        overlays inputs snapshot columns lines layout cardSurface scrim panelWidget screen

    let render (inputs: FrameInputs) (snapshot: ClientSnapshot) =
        let dispatch = inputs.dispatch
        let columns, lines = max 1 inputs.columns, max 1 inputs.lines

        let backdrop =
            match inputs.renderAvatar, snapshot.interaction.avatar with
            | Some render, Some avatar when TerminalLayout.avatarBackdropActive columns lines true ->
                let character, diagnostics = render columns lines avatar
                Some(avatar, Ui.backdrop character, diagnostics)
            | _ -> None

        let layers =
            match backdrop with
            | Some({ uiHidden = true }, character, _) ->
                let reader = snapshot.interaction.reader (snapshot.readerKey)

                [ character
                  avatarHint inputs.palette columns dispatch snapshot reader
                  |> Ui.fixedWidth columns
                  |> Ui.frostedScrim inputs.palette.Scrim 0.72
                  |> Ui.placed 0 (lines - 1)
                  |> Ui.layer ]
            | Some(_, character, diagnostics) ->
                [ yield character
                  yield! diagnostics |> Option.map Ui.layer |> Option.toList
                  yield! agentLayers inputs snapshot columns lines true ]
            | None -> agentLayers inputs snapshot columns lines false

        Ui.layers layers
        |> Ui.bind (fun bindings ->
            TerminalKeys.configureNavigation bindings

            if backdrop.IsSome then
                bindAction bindings KeyActionId.ToggleUiOverlay (fun () ->
                    dispatch (ClientAction.Avatar AvatarAction.ToggleUiOverlay))

            if ClientState.panelFree snapshot && snapshot.channelReturn.IsSome then
                bindings.Bind("Alt+Left", fun () -> dispatch ClientAction.ReturnToChannel)

            bindAction bindings KeyActionId.OpenModelPicker (fun () -> dispatch ClientAction.OpenModelSettings)
            bindAction bindings KeyActionId.OmniPalette (fun () -> dispatch ClientAction.ToggleOmniPalette)
            bindAction bindings KeyActionId.PanelDismiss (fun () -> dispatch ClientAction.Escape)
            bindAction bindings KeyActionId.ComposerInterrupt (fun () -> dispatch ClientAction.DismissOrInterrupt))
