namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

module internal TranscriptPane =
    let private safe = OmniPalette.safe
    let private bindAction = TerminalKeys.bindAction

    let canEmptyBack (state: ClientSnapshot) =
        let editor = ClientState.composerEditor state

        ClientState.canNavigateHub state
        && ClientState.composerFocused state
        && editor.Length = 0
        && not editor.HasSelection
        && (state.interaction.reader state.readerKey).Selection.IsNone
        && state.interaction.historySearch.IsNone
        && not (ClientState.shellMode state)

    let private parent state =
        ClientState.selectedSession state |> Option.bind _.parent

    let back (state: ClientSnapshot) =
        let session = ClientState.selectedSession state

        match
            state.active,
            state.groupReturn,
            Option.bind (fun (view: SessionDetail) -> view.group_id) session,
            Option.bind (fun (view: SessionDetail) -> view.parent) session
        with
        | ActiveSurface.Group _, _, _, _ -> ClientActions.actOpenHub HubStart.Groups state
        | _, Some _, _, _ -> ClientGroups.returnToGroup state
        | _, None, Some cid, _ -> ClientGroups.openGroup cid state
        | _, None, None, Some id -> ClientState.selectSession true id state
        | _ -> ClientActions.actOpenPanel PanelKind.Hub state

    let private children parent (state: ClientSnapshot) =
        state.sessions.details
        |> Seq.filter (fun session -> session.parent = Some parent)
        |> Seq.toList

    let private adjacent delta selected values =
        values
        |> List.tryFindIndex ((=) selected)
        |> Option.map (fun index -> values[(index + delta + values.Length) % values.Length])

    let private openSibling delta (state: ClientSnapshot) =
        let members (view: GroupView) =
            view.snapshot.members |> List.map _.session_id

        match state.activeGroup with
        | Some view ->
            let endpoint = if delta < 0 then List.tryLast else List.tryHead

            match view |> members |> endpoint with
            | Some id -> ClientGroups.openSession id state
            | None -> state, []
        | None ->
            let peers =
                match state.groupReturn with
                | Some returning ->
                    state.groupView returning.groupId
                    |> Option.map members
                    |> Option.defaultValue []
                | None ->
                    parent state
                    |> Option.map (fun id -> children id state |> List.map _.session)
                    |> Option.defaultValue []

            let current = (ClientState.conversation state).session

            match current |> Option.bind (fun id -> adjacent delta id peers) with
            | Some id when Some id <> current ->
                let next, effects = ClientState.selectSession state.groupReturn.IsNone id state

                { next with
                    groupReturn = state.groupReturn
                },
                effects
            | _ -> state, []

    let spatial direction (state: ClientSnapshot) =
        match direction, state.panel with
        | SpatialNavigation.Back, Some panel when panel.name = PanelKind.Hub -> ClientState.closePanel state
        | _, Some _ -> state, []
        | _, None when not (ClientState.canNavigateHub state) -> state, []
        | SpatialNavigation.EmptyBack, None when not (canEmptyBack state) -> state, []
        | (SpatialNavigation.Back | SpatialNavigation.EmptyBack), None -> back state
        | SpatialNavigation.Forward, None ->
            match state.activeGroup with
            | Some view ->
                match List.tryHead view.snapshot.members with
                | Some member_ -> ClientGroups.openSession member_.session_id state
                | None -> state, []
            | None when state.groupReturn.IsNone && (parent state).IsNone ->
                match
                    (ClientState.conversation state).session
                    |> Option.bind (fun root ->
                        children root state
                        |> List.tryFind (fun child ->
                            child.state = SessionRunState.Running || child.state = SessionRunState.Waiting))
                with
                | Some child -> ClientState.selectSession true child.session state
                | None -> state, []
            | None -> state, []
        | SpatialNavigation.Previous, None -> openSibling -1 state
        | SpatialNavigation.Next, None -> openSibling 1 state

    let private sessionStrip (palette: TerminalPalette) dispatch width parent children =
        let button color key label action =
            ClientChrome.clickChip color key label (fun () -> dispatch action)

        [
            yield button palette.SecondaryAccent "strip.hub" "Hub" (ClientAction.OpenPanel PanelKind.Hub)
            for parentId in Option.toList parent do
                yield button palette.Accent "strip.parent" "↑ Parent" (ClientAction.SelectSession parentId)
            for (child: SessionDetail) in children do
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
                        (ClientAction.SelectSession child.session)
        ]
        |> ClientChrome.fitRow width
        |> Ui.horizontal
        |> Ui.key "subagents.strip"

    let private memberStrip (palette: TerminalPalette) dispatch width (view: GroupView) =
        let chip color key label action =
            ClientChrome.clickChip color key label (fun () -> dispatch action)

        let members = view.snapshot.members

        let pending =
            members |> List.filter (fun member_ -> member_.question.IsSome) |> List.length

        let manage = ClientAction.Group(GroupAction.Manage view.snapshot.group_id)
        let approvals = ClientAction.OpenPanel PanelKind.Question

        let fixedControls =
            [
                yield chip palette.SecondaryAccent "strip.hub" "Hub" ClientAction.OpenHubGroups
                yield chip palette.SecondaryAccent "strip.manage" "Manage" manage
                if pending > 0 then
                    yield chip palette.Attention "group:pending" ($"▲ {pending} pending") approvals
            ]

        let badges =
            [
                for index, member_ in List.indexed members do
                    let hue = palette.GroupColors[index % palette.GroupColors.Length]

                    let marker, color =
                        if member_.question.IsSome then
                            "▲ ", palette.Attention
                        elif member_.muted then
                            "", palette.Muted
                        elif member_.state = Some SessionRunState.Running then
                            "● ", hue
                        elif member_.pending_wakes > 0 then
                            "◌ ", hue
                        else
                            "", hue

                    let badge =
                        chip
                            color
                            ("group:member:" + member_.session_id)
                            (marker
                             + ClientChrome.abbreviate 14 (safe ("@" + member_.handle))
                             + GroupForms.memberLabel member_.is_coordinator member_.workspace)
                            (if member_.question.IsSome then
                                 ClientAction.OpenGroupQuestion member_.session_id
                             else
                                 ClientAction.OpenGroupSession member_.session_id)

                    yield badge, member_.question.IsSome
            ]

        let available = width - List.sumBy UiMeasure.width fixedControls

        let overflow shown =
            let hidden = List.skip shown badges
            let pending = hidden |> List.filter snd |> List.length

            let label =
                if pending > 0 then
                    $"+{hidden.Length} (!{pending})"
                else
                    $"+{hidden.Length}"

            chip
                (if pending > 0 then palette.Attention else palette.Muted)
                "group:overflow"
                label
                (if pending > 0 then approvals else manage)

        let shown =
            if List.sumBy (fst >> UiMeasure.width) badges <= available then
                List.map fst badges
            else
                [ badges.Length - 1 .. -1 .. 0 ]
                |> List.tryPick (fun count ->
                    let visible = List.take count badges |> List.map fst
                    let more = overflow count

                    if List.sumBy UiMeasure.width (more :: visible) <= available then
                        Some(visible @ [ more ])
                    else
                        None)
                |> Option.defaultValue []

        fixedControls @ shown
        |> ClientChrome.fitRow width
        |> Ui.horizontal
        |> Ui.key "group.members"

    type private TipMotion =
        | Spinning
        | Static of wakeInMs: int

    let private tip (reader: TranscriptState) (state: ClientSnapshot) =
        let view = ClientState.conversation state

        match state.activeGroup with
        | _ when not state.connected || not reader.Follow -> None
        | Some group when ClientState.runningGroupMembers group > 0 -> Some(struct ("Working…", Spinning))
        | Some _ -> None
        | None when ClientState.hasPendingCancel state.selected state -> Some(struct ("Stopping…", Spinning))
        | None when view.shellMode -> None
        | None ->
            let step =
                ClientState.selectedSession state
                |> Option.map (fun session ->
                    session,
                    (state.records.TryFind session.session
                     |> Option.map _.step
                     |> Option.defaultValue ModelStep.Inactive))

            let hasProse =
                step
                |> Option.exists (function
                    | session, ModelStep.Streaming after ->
                        let id = "stream:" + RecordProjection.turnAfter session.session after
                        reader.Entry id |> Option.exists (fun entry -> entry.text <> "")
                    | _, ModelStep.Inactive -> false)

            match step with
            | _ when hasProse -> None
            | _ when reader.Entries |> List.exists TranscriptPresentation.isSpinning ->
                Some(struct ("Working…", Spinning))
            | Some(session, step) when
                session.state = SessionRunState.Running
                && (session.stepping || step <> ModelStep.Inactive)
                && not (
                    ClientState.activeCalls session.session state
                    |> List.exists (fun call -> not call.target.isModel && call.state = CallRunState.Running)
                )
                ->
                let remaining =
                    state.turnTimings.TryFind session.session
                    |> Option.map (fun timing -> timing.stepStartedMs + 12000L - state.nowMs)

                match remaining with
                | Some ms when ms <= 0L ->
                    let provider = session.binding.provider |> Option.defaultValue "upstream"
                    Some(struct ("Waiting on " + ClientChrome.singleLine provider + "…", Static 0))
                | _ ->
                    let interval =
                        remaining
                        |> Option.map (min (int64 Int32.MaxValue) >> int)
                        |> Option.defaultValue 0

                    Some(struct ("Waiting for model…", Static interval))
            | _ -> None

    let internal transcriptTip reader state =
        tip reader state |> Option.map (fun struct (text, _) -> text)

    let internal pulseInterval (state: ClientSnapshot) (bounds: string -> Rect option) =
        let visible key =
            bounds key |> Option.filter (fun area -> area.Width > 0 && area.Height > 0)

        if
            state.setup.IsSome
            || Stage.hidden state
            || TerminalLayout.hasDrawer (ComposerTray.visiblePanel state)
        then
            0
        elif (visible "horizon.latest").IsSome && ClientChrome.latestSpins state then
            100
        else
            match visible "conversation" with
            | Some area ->
                let reader = state.interaction.reader state.readerKey

                if not reader.Follow then
                    0
                elif reader.VisibleRows |> Array.exists (ConversationView.spins reader) then
                    100
                elif area.Height > 1 then
                    match tip reader state with
                    | Some(struct (_, Spinning)) -> 100
                    | Some(struct (_, Static interval)) -> interval
                    | None -> 0
                else
                    0
            | None -> 0

    let internal conversationLayout (state: ClientSnapshot) width height reader =
        ConversationView.layout state.activeGroup.IsNone (transcriptTip reader state).IsSome width height reader

    let private conversationWidget (palette: TerminalPalette) dispatch framePulse (snapshot: ClientSnapshot) =
        let readerKey = snapshot.readerKey
        let reader = snapshot.interaction.reader readerKey

        let read action =
            dispatch (ClientAction.Reader(readerKey, action))

        let escape () = dispatch ClientAction.Escape

        let rewindScrub =
            snapshot.panel
            |> Option.bind (fun panel ->
                match panel.state.meta.transcriptOverlay with
                | TranscriptOverlay.GhostAfter target ->
                    (ClientState.conversation snapshot).timeline.Ordered
                    |> List.skipWhile (fun item -> item.id <> target)
                    |> function
                        | _ :: later -> Some(target, later |> List.map _.id |> Set.ofList)
                        | [] -> None
                | _ -> None)

        let pulse = ClientChrome.pulseGlyph framePulse

        let spineTip =
            tip reader snapshot
            |> Option.map (fun struct (description, motion) ->
                [
                    let glyph =
                        match motion with
                        | Spinning -> pulse
                        | Static _ -> "⠋"

                    Ui.span ("  " + glyph + " ") (TerminalTheme.foreground palette.Accent)
                    Ui.span description (TerminalTheme.foreground palette.Muted)
                ])

        ConversationView.elementWithChrome
            "conversation"
            palette
            reader
            read
            (fun bindings ->
                TerminalKeys.configureNavigation bindings

                if
                    ClientState.canChangeComposerSettings snapshot
                    && snapshot.activeGroup.IsNone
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
            snapshot.activeGroup.IsNone
        |> Ui.inRegion FocusRegion.Conversation
        |> Ui.fill

    let private workspaceName (workspace: string) =
        let trimmed = workspace.TrimEnd('/', '\\')

        if String.IsNullOrWhiteSpace trimmed then
            workspace
        else
            match System.IO.Path.GetFileName trimmed with
            | "" -> trimmed
            | name -> name

    let private landingHero (palette: TerminalPalette) (snapshot: ClientSnapshot) focusable =
        let view = ClientState.conversation snapshot

        let _, model, effort = ClientState.conversationBinding snapshot view

        let model, effort =
            match ClientState.selectedSession snapshot with
            | Some session -> Some session.binding.model, session.binding.reasoning_effort
            | None -> model, effort

        let span color text =
            Ui.span text (TerminalTheme.foreground color)

        let separator = span palette.Muted " · "

        let lines =
            [
                [ span palette.Accent "◇ Galatea" ]
                [
                    span
                        palette.Muted
                        (workspaceName (view.Workdir(snapshot.sessions))
                         + (ClientState.gitBranch snapshot
                            |> Option.map (fun branch -> " · ⌥ " + branch)
                            |> Option.defaultValue ""))
                ]
                match model with
                | Some model ->
                    [
                        span palette.Foreground model
                        match effort with
                        | Some value when not (String.IsNullOrWhiteSpace value) ->
                            separator
                            Ui.span value (TerminalTheme.reasoningEffortStyle palette value)
                        | _ -> ()
                        separator
                        span palette.Foreground (ClientState.permissionMode None snapshot).key
                    ]
                | None when ClientState.modelUnconfigured snapshot ->
                    [ span palette.Attention "No model configured. …standing by." ]
                    [ span palette.Muted "Press Enter or /setup (or edit ~/.galatea/config.json)." ]
                | None ->
                    [
                        span
                            palette.Muted
                            (if not snapshot.connected then
                                 "Offline · reconnect to load settings"
                             elif
                                 snapshot.pending
                                 |> Map.exists (fun _ pending ->
                                     pending.target = snapshot.selected
                                     && pending.context = RequestContext.Configuration
                                     && ClientState.currentDefaults pending snapshot)
                             then
                                 "Loading model settings…"
                             else
                                 "Model settings unavailable · /config or /setup")
                    ]
                if model.IsNone then
                    [ span palette.Muted "/ commands · @ files · ! shell · ? shortcuts" ]
            ]

        Ui.canvas
            {
                Focusable = focusable
                Measure = fun _ -> lines.Length
                Draw =
                    fun painter ->
                        let canvas = TerminalTheme.canvasStyle palette painter

                        if canvas.Background <> Color.Default then
                            painter.FillAll canvas

                        let x =
                            if painter.Width >= 60 then
                                max 2 ((painter.Width - 64) / 2)
                            else
                                1

                        let y = max 0 ((painter.Height - lines.Length) / 2)

                        for index, line in List.indexed lines do
                            let mutable column = x

                            for part in line do
                                column <-
                                    painter.Write(
                                        column,
                                        y + index,
                                        DisplayText.sanitize true None part.Text,
                                        part.Style
                                    )
            }

    let private landing palette snapshot showHero setupEnterEligible onBlankClick =
        let focusable = not setupEnterEligible

        if showHero then
            landingHero palette snapshot focusable
        else
            Ui.canvas
                {
                    Focusable = focusable
                    Measure = fun _ -> 0
                    Draw =
                        fun painter ->
                            let canvas = TerminalTheme.canvasStyle palette painter

                            if canvas.Background <> Color.Default then
                                painter.FillAll canvas
                }
        |> Ui.key "conversation"
        |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> onBlankClick ()))
        |> Ui.inRegion FocusRegion.Conversation
        |> Ui.fill

    let showsLanding (state: ClientSnapshot) =
        state.activeGroup.IsNone
        && (state.interaction.reader state.readerKey).Entries.IsEmpty
        && (ClientState.conversation state).session.IsNone
        && state.panel.IsNone
        && state.interaction.reference.IsNone
        && not (ClientState.hasQuestions state)

    let render palette dispatch pulse backdropActive (snapshot: ClientSnapshot) columns conversationRows scrim =
        let reader = snapshot.interaction.reader snapshot.readerKey

        let conversation =
            match snapshot.activeGroup with
            | Some view when view.snapshot.latest_seq = 0L && reader.Entries.IsEmpty ->
                Ui.vertical
                    [
                        Ui.wrapped (
                            if view.snapshot.members.IsEmpty then
                                "Use Manage to add members."
                            else
                                "No messages yet."
                        )
                        for tip in Option.toList (transcriptTip reader snapshot) do
                            Ui.text (ClientChrome.pulseGlyph pulse + " " + tip)
                    ]
                |> Ui.key "conversation"
            | _ when showsLanding snapshot ->
                let hero =
                    landing palette snapshot (not backdropActive) (Composer.setupEnterEligible snapshot) (fun () ->
                        dispatch (ClientAction.FocusRegion FocusRegion.Composer))

                let hero = if backdropActive then Ui.pointerTransparent hero else hero

                if Composer.showsStarter snapshot then
                    let keys =
                        if backdropActive then
                            "@ files  ·  / commands  ·  Alt+V hide/show UI"
                        else
                            "@ files  ·  / commands"

                    Ui.vertical
                        [
                            hero
                            Ui.vertical
                                [
                                    Ui.wrapped keys
                                    Ui.button Composer.starterPrompt (fun () ->
                                        dispatch (
                                            ClientAction.AppendToComposer(
                                                snapshot.active.target,
                                                Composer.starterPrompt
                                            )
                                        ))
                                    |> Ui.key "conversation:starter"
                                    |> Ui.inRegion FocusRegion.Conversation
                                ]
                            |> (if backdropActive then scrim else id)
                        ]
                    |> Ui.fill
                else
                    hero
            | _ -> conversationWidget palette dispatch pulse snapshot

        let strip =
            let width = max 0 (columns - 2)

            match snapshot.activeGroup with
            | Some view -> Some(memberStrip palette dispatch width view)
            | None ->
                let parent = ClientState.selectedSession snapshot |> Option.bind _.parent
                let children = ClientChrome.childSessions snapshot

                Some(sessionStrip palette dispatch width parent children)

        let padding = if conversationRows >= 8 then 1 else 0
        let padded = Ui.pad 1 1 0 padding conversation |> Ui.fill

        let occupied = not (snapshot.interaction.reader snapshot.readerKey).Entries.IsEmpty

        Ui.vertical
            [
                for strip in Option.toList strip do
                    let row = strip |> Ui.pad 1 1 0 0 |> Ui.fixedHeight 1
                    yield row
                match snapshot.activeGroup with
                | Some group ->
                    let cid = group.snapshot.group_id

                    if ClientGroups.historyPending cid snapshot then
                        yield Ui.text "Loading group messages…"
                    else
                        match ClientGroups.historyFailure cid snapshot with
                        | Some condition ->
                            yield
                                Ui.horizontal
                                    [
                                        Ui.text ("Group history unavailable. " + ClientChrome.singleLine condition.text)
                                        |> Ui.fillWidth
                                        if snapshot.connected then
                                            ClientChrome.hintControl
                                                palette
                                                "group.retry-history"
                                                "Retry history"
                                                (fun () -> dispatch (ClientAction.RetryGroupHistory cid))
                                    ]
                        | None -> ()

                    if ClientGroups.sendingPost cid snapshot then
                        yield Ui.text "Sending…"
                | None -> ()
                yield padded
            ]
        |> Ui.fill
        |> (if occupied then scrim else id)

    let bindNavigation dispatch (snapshot: ClientSnapshot) bindings =
        if ClientState.canNavigateHub snapshot then
            for key, direction in
                [
                    KeyActionId.SpaceBack, SpatialNavigation.Back
                    KeyActionId.SpaceForward, SpatialNavigation.Forward
                    KeyActionId.SpacePrevious, SpatialNavigation.Previous
                    KeyActionId.SpaceNext, SpatialNavigation.Next
                ] do
                bindAction bindings key (fun () -> dispatch (ClientAction.Navigate direction))
        elif snapshot.panel |> Option.exists (fun panel -> panel.name = PanelKind.Hub) then
            bindAction bindings KeyActionId.SpaceBack (fun () ->
                dispatch (ClientAction.Navigate SpatialNavigation.Back))
