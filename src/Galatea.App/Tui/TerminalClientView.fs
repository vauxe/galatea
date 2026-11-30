namespace Galatea.Tui

open System
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal

module internal TerminalClientView =
    type FrameInputs =
        { columns: int
          lines: int
          palette: TerminalPalette
          terminalLink: string option
          pulse: int
          dispatch: ClientAction -> unit

          nextCompanionDisplay: CellDisplay -> CellDisplay
          nextCompanionCharacter: string option
          renderAvatar: (int -> int -> AvatarInteraction -> (Element * Element option) option) option }

    let private frost (palette: TerminalPalette) (preferences: ClientPreferences) child =
        if preferences.backdropDim = 0 then
            child
        else
            Ui.frostedScrim palette.Scrim (float preferences.backdropDim / 100.) child

    let private safe = CommandSuggestions.safe
    let private bindAction = TerminalKeys.bindAction

    let private clickChip color key label action =
        let label = "[" + label + "]"

        Ui.spans Clip [ [ Ui.span label (TerminalTheme.foreground color) ] ]
        |> Ui.key key
        |> Ui.fixedWidth (TextWidth.measure label)
        |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> action ()))

    let private fitRow width (controls: Element list) =
        controls
        |> List.scan (fun (used, _) item -> used + UiMeasure.width item, Some item) (0, None)
        |> List.takeWhile (fun (used, _) -> used <= width)
        |> List.choose snd

    let private sessionStrip (palette: TerminalPalette) dispatch width parent children =
        let button color key label action =
            clickChip color key label (fun () -> dispatch action)

        [ yield
              button palette.SecondaryAccent "strip.workspace" "Workspace" (ClientAction.OpenPanel PanelKind.Workspace)
          for parentId in Option.toList parent do
              yield button palette.Accent "strip.parent" "↑ Parent" (ClientAction.SelectSession parentId)
          for (child: SessionSnapshot) in children do
              let color =
                  match child.state with
                  | SessionRunState.Running -> palette.Accent
                  | SessionRunState.Waiting -> palette.Attention
                  | _ -> palette.Foreground

              let title = ClientChrome.abbreviate 16 (safe (SessionDisplay.snapshot child))

              yield
                  button
                      color
                      ("strip.child:" + child.session)
                      (title + " · " + child.state.key)
                      (ClientAction.SelectSession child.session) ]
        |> fitRow width
        |> Ui.horizontal
        |> Ui.key "subagents.strip"

    let private memberStrip (palette: TerminalPalette) dispatch width (view: ChannelView) =
        let chip color key label action =
            clickChip color key label (fun () -> dispatch action)

        let members = view.snapshot.members

        let pending =
            members |> List.filter (fun member_ -> member_.question.IsSome) |> List.length

        let manage = ClientAction.Channel(ChannelAction.Manage view.snapshot.room_id)
        let approvals = ClientAction.OpenPanel PanelKind.Question

        [ yield chip palette.SecondaryAccent "strip.workspace" "Workspace" ClientAction.OpenWorkspaceRooms
          yield chip palette.SecondaryAccent "strip.manage" "Manage" manage
          if pending > 0 then
              yield chip palette.Attention "room:pending" (sprintf "▲ %d pending" pending) approvals
          for member_ in members do
              let marker, color =
                  if member_.question.IsSome then
                      "▲ ", palette.Attention
                  elif member_.muted then
                      "", palette.Muted
                  elif member_.state = Some SessionRunState.Running then
                      "● ", palette.Accent
                  elif member_.pending_wakes > 0 then
                      "◌ ", palette.Foreground
                  else
                      "", palette.Foreground

              yield
                  chip
                      color
                      ("room:member:" + member_.member_id)
                      (marker + ClientChrome.abbreviate 14 (safe ("@" + member_.handle)))
                      (if member_.question.IsSome then
                           ClientAction.OpenRoomQuestion member_.session_id
                       else
                           ClientAction.OpenChannelSession member_.session_id) ]
        |> fitRow width
        |> Ui.horizontal
        |> Ui.key "room.members"

    let private composerWidget (palette: TerminalPalette) dispatch (snapshot: ClientSnapshot) =
        let shell = ClientState.shellMode snapshot
        let editor = ClientState.composerEditor snapshot

        let setEditor value =
            if snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.Help) then
                dispatch ClientAction.ClosePanel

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

            if ClientNavigation.canEmptyBack snapshot then
                bindAction bindings KeyActionId.EmptySpaceBack (fun () ->
                    dispatch (ClientAction.Navigate SpatialNavigation.EmptyBack))

            bindings.Bind(KeyPress.Of Key.Backspace, fun () -> dispatch ClientAction.ComposerBackspace)

            if snapshot.panel.IsNone && not (ClientState.omniPaletteVisible snapshot) then
                bindAction bindings KeyActionId.OpenExternalEditor (fun () -> dispatch ClientAction.OpenExternalEditor)

                if snapshot.activeChannel.IsNone && not shell then
                    bindAction bindings KeyActionId.PasteImage (fun () -> dispatch ClientAction.PasteImage)

            for key, delta in [ Key.Up, -1; Key.Down, 1 ] do
                let textColumns = max 1 (bindings.Bounds.Width - TextWidth.measure prompt)
                bindings.Bind(KeyPress.Of key, fun () -> dispatch (ClientAction.ComposerVertical(delta, textColumns)))

            bindings.Bind(KeyPress.Of Key.Tab, fun () -> dispatch ClientAction.ComposerTab)

            if
                ClientState.panelFree snapshot
                && not (snapshot.interaction.reader snapshot.readerKey).Follow
            then
                bindings.Bind(KeyPress.Of Key.End, fun () -> dispatch ClientAction.JumpToLatest)

            if ClientState.panelFree snapshot && snapshot.activeChannel.IsNone && not shell then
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
                bindings.Bind(
                    KeyPress.Of(Key.Character "?"),
                    fun () -> dispatch (ClientAction.OpenPanel PanelKind.Help)
                )

            TerminalKeys.configurePointerCopy (fun _ -> dispatch ClientAction.CopyComposerSelection) bindings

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
              ShowPlaceholderWhenFocused = searching
              Placeholder =
                if searching then
                    "Search history…"
                elif shell then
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

    let private conversationWidget (inputs: FrameInputs) (snapshot: ClientSnapshot) =
        let dispatch = inputs.dispatch
        let readerKey = snapshot.readerKey
        let reader = snapshot.interaction.reader readerKey

        let read action =
            dispatch (ClientAction.Reader(readerKey, action))

        let escape () = dispatch ClientAction.Escape
        let framePulse = inputs.pulse

        let rewindScrub = RewindPanel.rewindScrub snapshot

        let pulse = ClientChrome.pulseGlyph framePulse

        let spineTip =
            ClientChrome.transcriptTip reader snapshot
            |> Option.map (fun description ->
                [ Ui.span ("  " + pulse + " ") (TerminalTheme.foreground inputs.palette.Accent)
                  Ui.span description (TerminalTheme.foreground inputs.palette.Muted) ])

        ConversationView.elementWithChrome
            "conversation"
            inputs.palette
            reader
            read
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

                bindAction bindings KeyActionId.ConversationSelect (fun () -> read ReaderAction.ToggleSelection)

                bindAction bindings KeyActionId.PanelDismiss escape

                if reader.Selection.IsSome then
                    bindAction bindings KeyActionId.ConversationClearSelection (fun () ->
                        read ReaderAction.ClearSelection))
            spineTip
            pulse
            rewindScrub
            snapshot.activeChannel.IsNone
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
        | Some activity ->
            match latestAssistantLine () with
            | Some line when
                reader.Entries
                |> List.tryLast
                |> Option.exists (fun e -> e.kind = TranscriptKind.AssistantMessage && e.state = ItemState.Streaming)
                ->
                Some(safe line, true)
            | _ -> Some(safe activity.description, false)
        | None -> latestAssistantLine () |> Option.map (fun line -> safe line, true)

    let private stageDisplayAction (inputs: FrameInputs) stage =
        match stage with
        | StageDisplay.Pmx _ -> StagePreferenceEdit.CyclePmxDisplay
        | StageDisplay.Companion mode -> StagePreferenceEdit.SetCompanionDisplay(inputs.nextCompanionDisplay mode)
        |> ClientAction.EditStagePreferences

    let private avatarHint
        (inputs: FrameInputs)
        columns
        backdropAvailable
        stage
        nextCharacter
        (snapshot: ClientSnapshot)
        =
        let avatar action = ClientAction.Avatar action

        let restore =
            clickChip inputs.palette.Accent "stage.restore" "Esc show UI" (fun () ->
                inputs.dispatch (avatar (AvatarAction.SetUiHidden false)))

        let control key label action =
            clickChip inputs.palette.Muted ("stage." + key) label (fun () -> inputs.dispatch action)

        let pad chip =
            chip |> Ui.pad 1 0 0 0 |> Ui.fixedWidth (UiMeasure.width chip + 1)

        let preferenceError =
            snapshot.feedback.conditions.TryFind(
                FeedbackOwner.Local(snapshot.active.target, ClientOperation.Preferences)
            )
            |> Option.filter (fun condition -> not condition.dismissed)
            |> Option.map (fun condition -> safe condition.text, inputs.palette.Error)

        let notice =
            preferenceError
            |> Option.orElseWith (fun () ->
                if backdropAvailable then
                    avatarSubtitle snapshot (snapshot.interaction.reader snapshot.readerKey)
                    |> Option.map (fun (text, reply) ->
                        text,
                        (if reply then
                             inputs.palette.Foreground
                         else
                             inputs.palette.Muted))
                else
                    Some(
                        safe (defaultArg snapshot.notice "Stage unavailable at this size or with the current assets."),
                        inputs.palette.Attention
                    ))

        let controls =
            [ yield!
                  ClientChrome.frameCopyRetry inputs.palette snapshot inputs.dispatch
                  |> Option.toList
              control "display" ClientKeys.avatarDisplayHint (stageDisplayAction inputs stage)
              control
                  "color"
                  ClientKeys.stageColorHint
                  (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor)
              match stage with
              | StageDisplay.Pmx _ ->
                  control "view" "Tab view" (avatar AvatarAction.CycleComposition)
                  control "reset" "r reset" (avatar AvatarAction.ResetCamera)
              | StageDisplay.Companion _ -> () ]
            |> List.map pad

        let available = columns - UiMeasure.width restore

        let noticeWidth =
            let minimum = min 18 (max 0 available)

            match preferenceError, nextCharacter with
            | Some(message, _), Some _ ->
                let remaining = available - List.sumBy UiMeasure.width controls
                max minimum (min remaining (TextWidth.measure (" · " + message)))
            | Some _, _ -> minimum
            | None, _ when not backdropAvailable -> minimum
            | None, _ -> 0

        let controls =
            [ yield! controls
              for action in Option.toList nextCharacter do
                  control "next" ClientKeys.companionNextHint action |> pad ]

        Ui.horizontal
            [ yield restore
              yield! fitRow (available - noticeWidth) controls
              for message, color in Option.toList notice do
                  yield
                      Ui.spans Ellipsis [ [ Ui.span (" · " + message) (TerminalTheme.foreground color) ] ]
                      |> Ui.fillWidth ]
        |> Ui.fixedHeight 1

    let private conversationPane
        (inputs: FrameInputs)
        (snapshot: ClientSnapshot)
        columns
        conversationRows
        scrim
        conversation
        =
        let strip =
            let width = max 0 (columns - 2)

            match snapshot.activeChannel with
            | Some view -> Some(memberStrip inputs.palette inputs.dispatch width view)
            | None ->
                let parent = ClientState.selectedSession snapshot |> Option.bind _.parent
                let children = ClientChrome.childSessions snapshot

                Some(sessionStrip inputs.palette inputs.dispatch width parent children)

        let padding = if conversationRows >= 8 then 1 else 0
        let padded = Ui.pad 1 1 0 padding conversation |> Ui.fill

        let occupied = not (snapshot.interaction.reader snapshot.readerKey).Entries.IsEmpty

        Ui.vertical
            [ for strip in Option.toList strip do
                  let row = strip |> Ui.pad 1 1 0 0 |> Ui.fixedHeight 1
                  yield row
              yield padded ]
        |> Ui.fill
        |> (if occupied then scrim else id)

    let private workPane effectiveWorkRows dockedGateRows conversationRows scrim dockedGate drawer conversationView =
        match dockedGate with
        | Some panel ->
            Ui.vertical
                [ if effectiveWorkRows > dockedGateRows then
                      yield conversationView |> Ui.fill
                  yield panel |> Ui.key "compact.dock" |> Ui.fixedHeight dockedGateRows |> scrim ]
            |> Ui.fill
        | _ ->
            match drawer with
            | Some(_, panel, rows) ->
                Ui.vertical
                    [ if conversationRows > 0 then
                          yield conversationView |> Ui.fill
                      yield panel |> Ui.key "inspector.sheet" |> Ui.fixedHeight rows |> scrim ]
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
            elif snapshot.interaction.historySearch.IsSome then
                [ Ui.layer screen
                  Ui.layer (InlineTray.history inputs.palette cardSurface columns layout.workRows snapshot dispatch) ]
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
                          (ClientChrome.frameCopyRetry inputs.palette snapshot dispatch)
                          (CommandSuggestions.omni omni snapshot)
                          (Some >> ClientAction.AcceptOmni >> dispatch)
                          (ClientAction.MoveOmni >> dispatch))
          | _ -> () ]

    let private agentLayers (inputs: FrameInputs) (snapshot: ClientSnapshot) columns lines backdropActive =
        let dispatch = inputs.dispatch
        let reader = snapshot.interaction.reader (snapshot.readerKey)
        let layout = ClientComposer.layout columns lines snapshot

        let emptyLanding =
            snapshot.activeChannel.IsNone
            && reader.Entries.IsEmpty
            && (snapshot.panel
                |> Option.forall (fun panel -> TerminalLayout.panelSurface panel.name = PanelSurface.InlineShortcuts))
            && not (ClientState.hasQuestions snapshot)

        let scrim child =
            if backdropActive then
                frost inputs.palette snapshot.preferences child
            else
                child

        let cardSurface = if backdropActive then Some scrim else None

        let conversationWidget =
            match snapshot.activeChannel with
            | Some view when view.snapshot.latest_seq = 0L && reader.Entries.IsEmpty ->
                Ui.wrapped (
                    if view.snapshot.members.IsEmpty then
                        "Use Manage to add members."
                    else
                        "No messages yet."
                )
                |> Ui.key "conversation"
            | _ when emptyLanding && (ClientState.conversation snapshot).session.IsNone ->
                let landing =
                    ConversationView.landing
                        inputs.palette
                        snapshot
                        (not backdropActive)
                        (CommandSuggestions.setupEnterEligible snapshot)
                        (fun () -> dispatch (ClientAction.FocusRegion FocusRegion.Composer))

                if backdropActive then
                    Ui.pointerTransparent landing
                else
                    landing
            | _ -> conversationWidget inputs snapshot

        let editorWidget = composerWidget inputs.palette dispatch snapshot

        let effectiveWorkRows = max 1 layout.workRows

        let dockedGateLimit =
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

        let drawerWidth = columns
        let drawerLimit = TerminalLayout.sheetHeight lines

        let panelWidget (panel: ClientPanel) =
            let width =
                match TerminalLayout.panelSurface panel.name with
                | PanelSurface.DockedGate -> columns
                | PanelSurface.BottomSheet -> drawerWidth
                | PanelSurface.ReferencePopup -> max 1 (columns - 2)
                | PanelSurface.InlineShortcuts -> columns

            let height =
                match TerminalLayout.panelSurface panel.name with
                | PanelSurface.DockedGate -> dockedGateLimit
                | PanelSurface.BottomSheet -> drawerLimit
                | PanelSurface.ReferencePopup -> max 1 (min 18 effectiveWorkRows - 2)
                | PanelSurface.InlineShortcuts -> layout.shortcutRows

            TerminalPanels.prepare dispatch inputs.palette inputs.terminalLink snapshot panel width height

        let preparedPanel = snapshot.panel |> Option.map panelWidget
        let panelWidget (_panel: ClientPanel) = preparedPanel.Value.element

        let dockedGate =
            match snapshot.panel with
            | Some panel when TerminalLayout.isDockedGate panel.name -> Some(panelWidget panel)
            | _ -> None

        let dockedGateRows =
            dockedGate
            |> Option.map (fun panel -> UiMeasure.height panel columns)
            |> Option.defaultValue 0

        let drawer =
            bottomSheetPanel
            |> Option.map (fun panel ->
                let content = panelWidget panel

                let rows = drawerLimit

                panel, content, rows)

        let conversationRows =
            drawer
            |> Option.map (fun (_, _, rows) -> max 0 (lines - rows))
            |> Option.defaultValue effectiveWorkRows

        let conversationView =
            conversationPane inputs snapshot columns conversationRows scrim conversationWidget

        let content =
            workPane effectiveWorkRows dockedGateRows conversationRows scrim dockedGate drawer conversationView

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
                     ShortcutTray.render inputs.palette layout.shortcutRows snapshot panel dispatch))
                (if backdropActive then Some scrim else None)
                dispatch

        overlays inputs snapshot columns lines layout cardSurface scrim panelWidget screen,
        (preparedPanel |> Option.map _.readers |> Option.defaultValue Map.empty)

    let prepare (inputs: FrameInputs) (snapshot: ClientSnapshot) =
        let dispatch = inputs.dispatch
        let columns, lines = max 1 inputs.columns, max 1 inputs.lines

        let backdrop =
            match inputs.renderAvatar, snapshot.interaction.avatar with
            | Some render, Some avatar when
                (match avatar.display with
                 | StageDisplay.Pmx _ -> TerminalLayout.pmxBackdropActive columns lines
                 | StageDisplay.Companion _ -> Galatea.Avatar.CompanionRenderer.shouldRender columns lines)
                ->
                render columns lines avatar
                |> Option.map (fun (character, diagnostics) ->
                    Ui.backdrop character,
                    diagnostics
                    |> Option.map (frost inputs.palette snapshot.preferences >> Ui.placed 2 1))
            | _ -> None

        let toggleUi () =
            dispatch (ClientAction.Avatar AvatarAction.ToggleUiOverlay)

        let escape () = dispatch ClientAction.Escape

        let layers, readers =
            if snapshot.interaction.avatar |> Option.exists _.uiHidden then
                [], Map.empty
            else
                agentLayers inputs snapshot columns lines backdrop.IsSome

        let element =
            match snapshot.interaction.avatar with
            | Some { uiHidden = true; display = stage } ->
                let nextCharacter =
                    match stage with
                    | StageDisplay.Companion _ ->
                        inputs.nextCompanionCharacter
                        |> Option.map (StagePreferenceEdit.SetCompanionCharacter >> ClientAction.EditStagePreferences)
                    | StageDisplay.Pmx _ -> None

                Ui.layers
                    [ match backdrop with
                      | Some(character, _) -> yield character
                      | None ->
                          yield
                              Ui.empty
                              |> Ui.focusable
                              |> Ui.inRegion FocusRegion.Avatar
                              |> Ui.key AvatarControl.Stage.key
                              |> Ui.fill
                              |> Ui.backdrop
                      yield
                          avatarHint inputs columns backdrop.IsSome stage nextCharacter snapshot
                          |> Ui.fixedWidth columns
                          |> frost inputs.palette snapshot.preferences
                          |> Ui.placed 0 (lines - 1)
                          |> Ui.layer ]
                |> Ui.bind (fun bindings ->
                    bindAction bindings KeyActionId.ToggleUiOverlay toggleUi
                    bindAction bindings KeyActionId.PanelDismiss escape

                    nextCharacter
                    |> Option.iter (fun action ->
                        TerminalKeys.bindPress bindings (KeyPress.Of Key.Tab) (fun () -> dispatch action))

                    if backdrop.IsNone then
                        let reset =
                            match stage with
                            | StageDisplay.Pmx _ ->
                                AvatarView.ConfigureCameraKeys(bindings, ClientAction.Avatar >> dispatch)
                                Some(fun () -> dispatch (ClientAction.Avatar AvatarAction.ResetCamera))
                            | StageDisplay.Companion _ -> None

                        TerminalKeys.configureStage
                            bindings
                            (fun () -> dispatch (stageDisplayAction inputs stage))
                            (fun () -> dispatch (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor))
                            reset)
            | _ ->
                Ui.layers
                    [ match backdrop with
                      | Some(character, diagnostics) ->
                          yield character
                          yield! diagnostics |> Option.map Ui.layer |> Option.toList
                      | None -> ()
                      yield! layers ]
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureNavigation bindings

                    if backdrop.IsSome then
                        bindAction bindings KeyActionId.ToggleUiOverlay toggleUi

                    if ClientState.panelFree snapshot then
                        for key, direction in
                            [ KeyActionId.SpaceBack, SpatialNavigation.Back
                              KeyActionId.SpaceForward, SpatialNavigation.Forward
                              KeyActionId.SpacePrevious, SpatialNavigation.Previous
                              KeyActionId.SpaceNext, SpatialNavigation.Next ] do
                            bindAction bindings key (fun () -> dispatch (ClientAction.Navigate direction))
                    elif snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.Workspace) then
                        bindAction bindings KeyActionId.SpaceBack (fun () ->
                            dispatch (ClientAction.Navigate SpatialNavigation.Back))

                    bindAction bindings KeyActionId.OpenModelPicker (fun () -> dispatch ClientAction.OpenModelSettings)
                    bindAction bindings KeyActionId.OmniPalette (fun () -> dispatch ClientAction.ToggleOmniPalette)
                    bindAction bindings KeyActionId.PanelDismiss escape

                    bindAction bindings KeyActionId.ComposerInterrupt (fun () ->
                        dispatch ClientAction.DismissOrInterrupt))

        { element = element; readers = readers }

    let render inputs snapshot = (prepare inputs snapshot).element
