namespace Galatea.Tui

open System
open System.Text
open Galatea.Protocol
open Galatea.Terminal

type FooterAction =
    | Details
    | Reconnect
    | Status
    | Question

[<RequireQualifiedAccess>]
type FooterTone =
    | Quiet
    | Progress
    | Confirmation
    | Attention

type ComposerFooter =
    {
        context: string
        hintParts: string list
        hub: bool
        noticeTone: FooterTone
        action: FooterAction option
    }

    member this.hints = String.concat " · " this.hintParts


module BottomChrome =
    let private singleLine = ClientChrome.singleLine

    let internal horizonSegments (palette: TerminalPalette) columns (pulseFrame: int) (state: ClientSnapshot) =
        let columns = max 0 columns
        let sep = " · "
        let conversation = ClientState.conversation state
        let session = ClientState.selectedSession state

        let ratioOpt =
            session
            |> Option.bind (fun value ->
                match value.context.estimated_tokens with
                | Some estimated when value.context.window_tokens > 0L ->
                    Some(Math.Clamp(float estimated / float value.context.window_tokens, 0.0, 1.0))
                | _ -> None)

        let secondary = TerminalTheme.foreground palette.Muted
        let accent = TerminalTheme.foreground palette.Accent
        let attention = TerminalTheme.foreground palette.Attention

        let gaugeStyle =
            match ratioOpt with
            | Some r when r >= 0.95 -> TerminalTheme.foreground palette.GaugeError
            | Some r when r >= 0.85 -> TerminalTheme.foreground palette.GaugeWarning
            | Some _ -> TerminalTheme.foreground palette.Gauge
            | _ -> secondary

        let pctText = ratioOpt |> Option.map (fun r -> $"{(r * 100.0), 3:F0}%%")

        let contextTokens =
            session
            |> Option.bind (fun value ->
                match value.context.estimated_tokens with
                | Some estimated when value.context.window_tokens > 0L ->
                    Some(
                        ClientChrome.formatTokens estimated
                        + "/"
                        + ClientChrome.formatTokens value.context.window_tokens
                    )
                | _ -> None)

        let chargedTokens =
            session
            |> Option.bind (fun value ->
                let budget =
                    ClientState.budgetOwner value state
                    |> Option.bind (fun root ->
                        root.budget_limit |> Option.map (fun limit -> root.tokens_charged, limit))

                match budget with
                | Some(spent, limit) ->
                    Some($"{(ClientChrome.formatTokens spent), 6}/{(ClientChrome.formatTokens limit), 6} tok")
                | None when value.tokens_charged > 0L ->
                    Some($"{(ClientChrome.formatTokens value.tokens_charged), 6} tok")
                | None -> None)

        let modelText =
            match session with
            | Some value -> Some value.binding.model
            | None -> conversation.model
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.map (singleLine >> ClientChrome.abbreviate (min 18 (max 8 (columns / 4))))

        let effort =
            match session with
            | Some value -> value.binding.reasoning_effort
            | None -> conversation.effort
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        let sessionBadge =
            match session with
            | Some value when value.state = SessionRunState.Closed -> Some(secondary, "Closed")
            | None when
                conversation.session.IsSome
                && ClientState.hasPendingMetadata (Some state.selected) state
                ->
                Some(secondary, "Loading…")
            | None when conversation.session.IsSome -> Some(attention, "Unavailable")
            | _ -> None

        let activeChildren = ClientChrome.childSessions state |> List.length

        let title =
            session
            |> Option.bind _.title
            |> Option.map (singleLine >> fun value -> value.Trim())
            |> Option.filter (fun value -> value <> "" && value <> "New session" && value <> "New conversation")
            |> Option.map (ClientChrome.abbreviate 16)

        let badgeParts =
            [
                if not state.connected then
                    attention, "Offline"
                if ClientChrome.waitingForInput state then
                    attention, "Waiting for you"
                yield! Option.toList sessionBadge
            ]

        let supportingParts =
            [
                if activeChildren > 0 then
                    accent,
                    System.String.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        "◈ {0} {1}",
                        (activeChildren),
                        ((if activeChildren = 1 then "subagent" else "subagents"))
                    )
                match ClientChrome.historyProgress state with
                | Some(failed, label, _) -> (if failed then attention else secondary), label
                | None -> ()
                if contextTokens.IsSome then
                    for text in Option.toList chargedTokens do
                        secondary, text
            ]

        let model = Some("horizon.model", ClientAction.OpenModelSettings)
        let context = Some("horizon.context", ClientAction.OpenPanel PanelKind.Context)

        let reader = state.interaction.reader state.readerKey

        let landmark =
            if reader.Follow then
                None
            else
                Some(ClientChrome.latestLabel pulseFrame reader state)

        let suffixSegments, suffixWidth =
            let candidates =
                // Keep status and usage visible first when the labels compete for space.
                [
                    yield!
                        badgeParts
                        |> List.mapi (fun index (style, text) -> index + 4, style, [ text ], None)
                    for text in Option.toList modelText do
                        0, accent, [ text ], model
                    for text in Option.toList pctText do
                        2, gaugeStyle, [ text ], context
                    for rawEffort in Option.toList effort do
                        let labels =
                            [
                                ClientChrome.abbreviate 16 (singleLine rawEffort)
                                match rawEffort.Trim().ToLowerInvariant() with
                                | "minimal" -> "min"
                                | "medium" -> "med"
                                | "xhigh" -> "xh"
                                | _ -> ()
                            ]

                        1, TerminalTheme.reasoningEffortStyle palette rawEffort, labels, None
                    for text in Option.toList (contextTokens |> Option.orElse chargedTokens) do
                        3, gaugeStyle, [ text ], context
                    yield!
                        supportingParts
                        |> List.mapi (fun index (style, text) -> index + 8, style, [ text ], None)
                    if columns >= 60 then
                        yield!
                            title
                            |> Option.map (fun text -> 11, TerminalTheme.foreground palette.Foreground, [ text ], None)
                            |> Option.toList
                ]

            let available =
                columns
                - (landmark
                   |> Option.map (fun label -> min (TextWidth.measure label + 2) (max 0 (columns - 12)))
                   |> Option.defaultValue 0)

            let fitted, width =
                (([], 0), candidates)
                ||> List.fold (fun (parts, used) (index, style, labels, action) ->
                    let overhead = if used = 0 then 2 else TextWidth.measure sep

                    let fit label =
                        let width = used + overhead + TextWidth.measure label
                        if width <= available then Some(label, width) else None

                    match List.tryPick fit labels with
                    | Some(label, width) -> (index, (style, label, action)) :: parts, width
                    | None -> parts, used)

            if fitted.IsEmpty then
                [], 0
            else
                let ordered = fitted |> List.sortBy fst |> List.map snd

                [
                    yield secondary, " ", None
                    for index, part in List.indexed ordered do
                        if index > 0 then
                            yield secondary, sep, None

                        yield part
                    yield secondary, " ", None
                ],
                width

        let prefixSpans, prefixWidth =
            match landmark with
            | Some label when columns - suffixWidth >= 8 ->
                let label = " " + ClientChrome.abbreviate (columns - suffixWidth - 2) label + " "
                [ Ui.span label (TerminalTheme.foreground palette.Accent) ], TextWidth.measure label
            | _ -> [], 0

        let trackWidth = max 0 (columns - prefixWidth - suffixWidth)

        let trackSpans =
            if trackWidth >= 4 then
                let emptyChar = "─"

                match ratioOpt with
                | None ->
                    [
                        Ui.decoration
                            (String.replicate trackWidth emptyChar)
                            (TerminalTheme.foreground palette.ComposerBorder)
                    ]
                | Some r ->
                    let filled = max 0 (min trackWidth (int (Math.Round(r * float trackWidth))))
                    let fillChar = "▰"

                    // The window is the input budget before automatic compaction, so a full track means compaction.
                    let acc = ResizeArray<Color * StringBuilder>()

                    let appendCell color (glyph: string) =
                        if acc.Count > 0 && fst acc[acc.Count - 1] = color then
                            (snd acc[acc.Count - 1]).Append(glyph) |> ignore
                        else
                            acc.Add(color, StringBuilder(glyph))

                    for idx = 0 to trackWidth - 1 do
                        if idx < filled then
                            appendCell gaugeStyle.Foreground fillChar
                        else
                            appendCell palette.ComposerBorder emptyChar

                    acc
                    |> Seq.map (fun (color, sb) -> Ui.decoration (sb.ToString()) (TerminalTheme.foreground color))
                    |> Seq.toList
            elif trackWidth > 0 then
                [
                    Ui.decoration (String.replicate trackWidth "─") (TerminalTheme.foreground palette.ComposerBorder)
                ]
            else
                []

        let suffixSpans =
            let rec controls =
                function
                | (style, pct, action) :: (separatorStyle, separator, None) :: (tokenStyle, tokens, next) :: rest when
                    action = context && action = next
                    ->
                    ([
                        Ui.span pct style
                        Ui.span separator separatorStyle
                        Ui.span tokens tokenStyle
                     ],
                     action)
                    :: controls rest
                | (style, text, action) :: rest -> ([ Ui.span text style ], action) :: controls rest
                | [] -> []

            controls suffixSegments

        [
            if not prefixSpans.IsEmpty then
                prefixSpans,
                (if reader.Follow then
                     None
                 else
                     Some("horizon.latest", ClientAction.JumpToLatest))
            if not trackSpans.IsEmpty then
                trackSpans, None
            yield! suffixSpans
        ]

    let horizonSpans palette columns pulseFrame state =
        horizonSegments palette columns pulseFrame state |> List.collect fst

    let private permissionLabel (state: ClientSnapshot) =
        if state.activeGroup.IsNone && not (ClientState.shellMode state) then
            ClientChrome.permissionLabel state
        else
            match ClientState.permissionMode None state with
            | SessionPermissionMode.Bypass -> "bypass permissions"
            | mode -> mode.key

    let private fitHints columns parts =
        (([], 0), parts)
        ||> List.fold (fun (fitted, used) part ->
            let width = TextWidth.measure part + (if used = 0 then 0 else 3)

            if used + width <= max 0 columns then
                part :: fitted, used + width
            else
                fitted, used)
        |> fst
        |> List.rev

    let supporting columns (state: ClientSnapshot) =
        let conversation = ClientState.conversation state
        let editor = ClientState.composerEditor state
        let shell = ClientState.shellMode state

        let typing =
            editor.Length > 0 || (not shell && not conversation.attachments.IsEmpty)

        let problem =
            state.feedback.current
            |> Option.bind state.feedback.conditions.TryFind
            |> Option.exists (fun condition -> not condition.dismissed)

        let question =
            ClientState.hasQuestions state
            && not (
                state.panel
                |> Option.exists (fun panel -> TerminalLayout.isDockedGate panel.state)
            )

        let notice =
            if state.interaction.backtrackPrimed && ClientState.canBacktrack state then
                None
            elif state.interaction.exiting then
                state.feedback.transient |> Option.orElse state.notice
            else
                state.notice

        let context, tone, action, workspace =
            match notice with
            | _ when state.reconnecting -> "Reconnecting…", FooterTone.Progress, None, false
            | Some notice ->
                singleLine notice,
                (if state.interaction.exiting then
                     FooterTone.Quiet
                 elif
                     problem
                     || (state.feedback.progress
                         |> Option.exists (fun progress -> progress.severity = NoticeSeverity.Attention))
                 then
                     FooterTone.Attention
                 elif
                     state.feedback.progress
                     |> Option.exists (fun progress -> progress.severity = NoticeSeverity.InProgress)
                 then
                     FooterTone.Progress
                 else
                     FooterTone.Confirmation),
                (if state.interaction.exiting then
                     None
                 elif
                     problem
                     || (state.feedback.progress
                         |> Option.exists (fun progress -> progress.severity = NoticeSeverity.Attention))
                     || (state.feedback.progress |> Option.exists _.details)
                 then
                     Some FooterAction.Details
                 elif question then
                     Some FooterAction.Question
                 else
                     None),
                false
            | None when not shell && not state.connected ->
                "Offline", FooterTone.Attention, Some FooterAction.Reconnect, false
            | None when state.interaction.shortcuts.IsSome -> "shortcuts", FooterTone.Quiet, None, false
            | None ->
                match
                    (if typing && not shell then
                         CommandRegistry.messageReason state
                     else
                         None)
                with
                | Some reason ->
                    "Cannot send: " + singleLine reason, FooterTone.Attention, Some FooterAction.Status, false
                | None ->
                    let context =
                        [ permissionLabel state; ClientChrome.workspaceLabel columns state ]
                        |> List.filter ((<>) "")
                        |> String.concat " · "

                    context, FooterTone.Quiet, (if question then Some FooterAction.Question else None), true

        let hints =
            if state.interaction.exiting then
                []
            elif state.reconnecting then
                []
            elif not state.connected && not shell then
                [ "Ctrl+P reconnect" ]
            elif state.interaction.backtrackPrimed then
                [ "Esc Esc rewind" ]
            elif state.interaction.shortcuts.IsSome then
                []
            elif state.interaction.reference.IsSome then
                [ "Enter insert"; "Tab insert"; "Esc back" ]
            elif
                state.panel
                |> Option.exists (fun panel ->
                    TerminalLayout.isBottomSheet panel.state
                    || TerminalLayout.isDockedGate panel.state)
            then
                []
            elif state.focusOrigin.key = Some ComposerControl.Sharing.key then
                [
                    if conversation.shareShell then
                        "Enter keep output local"
                    else
                        "Enter share output"
                ]
            elif state.panel.IsSome || state.focusOrigin.region <> FocusRegion.Composer then
                [ "Esc Back" ]
            elif not (ClientState.composerFocused state) then
                [ "Enter Activate"; "Esc Back" ]
            elif state.activeGroup.IsNone && ClientState.hasPendingCancel state.selected state then
                [ "Stopping…" ]
            elif shell then
                if ClientState.executionActive state then
                    [ "Esc interrupt" ]
                elif typing then
                    [ "Enter run"; "Esc exit" ]
                else
                    [ "Esc exit" ]
            elif state.activeGroup.IsSome && typing then
                [ "Enter send"; "Shift+Enter newline" ]
            elif state.activeGroup.IsNone && ClientState.executionActive state then
                if columns < 35 then
                    [ "Esc interrupt"; "Enter queue" ]
                else
                    [ "Enter queue"; "Esc interrupt" ]
            elif typing then
                [ "Enter send"; "Shift+Enter newline" ]
            elif columns < 60 then
                [ "/ commands"; "? keys" ]
            else
                [ "Shift+Tab mode"; "? keys" ]

        let hints =
            if
                state.interaction.avatar.IsSome
                && not state.interaction.exiting
                && ClientState.canNavigateHub state
            then
                hints @ [ "Alt+V Hide UI" ]
            else
                hints

        let hints =
            if
                ClientState.canNavigateHub state
                && state.groupReturn.IsNone
                && (ClientState.selectedSession state
                    |> Option.forall (fun session -> session.parent.IsNone))
            then
                hints @ [ "Alt+← Hub" ]
            else
                hints

        let hintWidth =
            if
                state.focusOrigin.key = Some ComposerControl.Sharing.key
                || ClientState.executionActive state
            then
                max 0 (columns - 6)
            elif columns < 35 then
                max 0 (columns - 6)
            elif columns < 60 then
                columns / 2
            else
                max 0 (columns - 10)

        {
            context = context
            hintParts = fitHints hintWidth hints
            hub = workspace
            noticeTone = tone
            action = action
        }

    let private datumSegments (palette: TerminalPalette) columns stageAvailable (snapshot: ClientSnapshot) =
        let footer = supporting columns snapshot

        let privateChat =
            snapshot.activeGroup.IsNone && not (ClientState.shellMode snapshot)

        let modeLabel, modeColor =
            ClientChrome.permissionStyle palette (ClientState.permissionMode None snapshot)

        let modeReserve = if privateChat then TextWidth.measure modeLabel + 3 else 0

        let left, color =
            match footer.noticeTone with
            | FooterTone.Quiet
            | FooterTone.Progress -> footer.context, palette.Muted
            | FooterTone.Confirmation -> ("✓ " + footer.context), palette.Accent
            | FooterTone.Attention -> ("! " + footer.context), palette.Attention

        let hints =
            if
                footer.noticeTone <> FooterTone.Quiet
                && TextWidth.measure (left + footer.hints) + 10 + modeReserve > columns
            then
                []
            else
                footer.hintParts
                |> List.filter (fun hint -> stageAvailable || hint <> "Alt+V Hide UI")
                |> fitHints (columns - 7 - modeReserve)

        let rightWidth =
            if hints.IsEmpty then
                0
            else
                TextWidth.measure (String.concat " · " hints) + 4

        let leftWidth = max 0 (columns - rightWidth - 5)

        let segment color text action =
            [ Ui.span text (TerminalTheme.foreground color) ], action

        let hairline text =
            [ Ui.decoration text (TerminalTheme.foreground palette.ComposerBorder) ], None

        let muted text = segment palette.Muted text None

        let context =
            if footer.hub then
                let mode =
                    ClientChrome.abbreviate leftWidth (if privateChat then modeLabel else permissionLabel snapshot)

                let folder, branch = ClientChrome.workspaceParts columns snapshot

                let folder =
                    ClientChrome.abbreviate (max 0 (leftWidth - TextWidth.measure mode - 3)) folder

                [
                    if mode <> "" then
                        let action =
                            if
                                ClientState.canChangeComposerSettings snapshot
                                && snapshot.activeGroup.IsNone
                                && not (ClientState.shellMode snapshot)
                            then
                                Some("footer.permission", ClientAction.CyclePermissionMode)
                            else
                                None

                        yield segment (if privateChat then modeColor else color) mode action
                    if folder <> "" then
                        yield muted " · "
                        let browse = ClientAction.BrowseSetting(FormField.Session SettingField.Workdir)

                        let action =
                            if
                                ClientState.canChangeComposerSettings snapshot
                                && (CommandRegistry.reason snapshot browse).IsNone
                            then
                                Some("footer.workdir", browse)
                            else
                                None

                        yield segment color folder action

                        for branch in Option.toList branch do
                            let width = leftWidth - TextWidth.measure (mode + " · " + folder) - 3

                            if width > 0 then
                                yield muted (" · " + ClientChrome.abbreviate width branch)
                ]
            else if privateChat then
                let mode = ClientChrome.abbreviate leftWidth modeLabel

                let notice =
                    ClientChrome.abbreviate (max 0 (leftWidth - TextWidth.measure mode - 3)) left

                [
                    if mode <> "" then
                        yield segment modeColor mode None
                    if notice <> "" then
                        yield muted " · "
                        yield segment color notice None
                ]
            else
                let left = ClientChrome.abbreviate leftWidth left
                if left = "" then [] else [ segment color left None ]

        let contextWidth =
            context
            |> List.sumBy (fst >> List.sumBy (fun span -> TextWidth.measure span.Text))

        let used = 3 + contextWidth + (if context.IsEmpty then 0 else 1) + rightWidth

        [
            yield hairline "── "
            yield! context
            if not context.IsEmpty then
                yield muted " "
            yield hairline (String.replicate (max 0 (columns - used)) "─")
            if not hints.IsEmpty then
                yield muted " "

                for index, hint in List.indexed hints do
                    if index > 0 then
                        yield muted " · "

                    let action =
                        match hint with
                        | "? keys" -> Some("footer.keys", ClientAction.OpenShortcuts)
                        | "Alt+← Hub" -> Some("footer.hub", ClientAction.Navigate SpatialNavigation.Back)
                        | "Alt+V Hide UI" -> Some("footer.hide", ClientAction.Avatar AvatarAction.ToggleUiOverlay)
                        | _ -> None

                    yield segment palette.Muted hint action

                yield hairline " ──"
        ]

    let datumSpans palette columns state =
        datumSegments palette columns state.interaction.avatar.IsSome state
        |> List.collect fst

    let private ruleSegments dispatch (segments: (Span list * (string * ClientAction) option) list) =
        Ui.horizontal
            [
                for spans, control in segments do
                    let width = spans |> List.sumBy (fun span -> TextWidth.measure span.Text)

                    if width > 0 then
                        let label = Ui.spans Clip [ spans ] |> Ui.fixedWidth width

                        yield
                            match control with
                            | Some(key, action) when key = "horizon.model" || key = "horizon.context" ->
                                let style = spans.Head.Style
                                let text = spans |> List.map _.Text |> String.concat ""

                                Ui.inlineButton style text (fun () -> dispatch action)
                                |> Ui.key key
                                |> Ui.fixedWidth width
                                |> Ui.bind TerminalKeys.configureNavigation
                            | Some(key, action) ->
                                label
                                |> Ui.key key
                                |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> dispatch action))
                            | None -> label
            ]

    let private todoStrip (palette: TerminalPalette) columns rows session items dispatch =
        let glyph, counts, title = TodoItemSnapshot.summary items

        let label prefix title =
            match title with
            | Some title when TextWidth.measure prefix + 3 < columns ->
                prefix
                + " · "
                + ClientChrome.abbreviate (columns - TextWidth.measure prefix - 3) title
            | _ -> ClientChrome.abbreviate columns prefix

        let color =
            match glyph with
            | "▸" -> palette.Accent
            | "✗" -> palette.Error
            | _ -> palette.Muted

        let scrollKey = "composer:todo-items:" + session

        Ui.vertical
            [
                Ui.inlineButton (TerminalTheme.foreground color) (label (glyph + " " + counts) title) (fun () ->
                    dispatch (ClientAction.ToggleTodo session))
                |> Ui.key ComposerControl.Todo.key
                |> Ui.fillWidth
                |> Ui.fixedHeight 1
                |> Ui.bind TerminalKeys.configureControl
                if rows > 1 then
                    let list =
                        [
                            for item in items do
                                let mark, color =
                                    match item.status with
                                    | "in_progress" -> "▸", palette.Accent
                                    | "done" -> "✓", palette.Muted
                                    | "skipped" -> "–", palette.Muted
                                    | "failed" -> "✗", palette.Error
                                    | _ -> "○", palette.Foreground

                                let prefix = "  " + mark + " "

                                let title =
                                    ClientChrome.abbreviate (max 0 (columns - TextWidth.measure prefix)) item.title

                                Ui.spans Clip [ [ Ui.span (prefix + title) (TerminalTheme.foreground color) ] ]
                                |> Ui.fixedHeight 1
                        ]
                        |> Ui.vertical

                    if items.Length >= rows then
                        list
                        |> Ui.scroll
                        |> Ui.key scrollKey
                        |> Ui.focusable
                        |> Ui.fixedHeight (rows - 1)
                    else
                        list
            ]
        |> Ui.fixedHeight rows
        |> Ui.inRegion FocusRegion.Composer

    let render
        (palette: TerminalPalette)
        columns
        (layout: TerminalLayout)
        (snapshot: ClientSnapshot)
        (reader: TranscriptState)
        (pulseFrame: int)
        content
        editorWidget
        shortcutWidget
        (avatarChrome: (Element -> Element) option)
        (dispatch: ClientAction -> unit)
        =
        let conversation = ClientState.conversation snapshot
        let chrome = defaultArg avatarChrome id
        let composerSurface = defaultArg avatarChrome TerminalTheme.composer

        let button key label action =
            Ui.button label action |> Ui.key key |> Ui.bind TerminalKeys.configureControl

        let copyControls =
            let composerSelected = (ClientState.composerEditor snapshot).HasSelection
            let readerSelected = reader.Selection.IsSome && reader.SelectedText <> ""

            [
                if composerSelected && (ClientState.composerFocused snapshot || not readerSelected) then
                    ClientChrome.hintControl palette "composer:copy-selection" "Copy selection" (fun () ->
                        dispatch ClientAction.CopyComposerSelection)
                elif readerSelected then
                    ClientChrome.hintControl palette "conversation:copy-selection" "Copy selection" (fun () ->
                        dispatch (ClientAction.CopySelection snapshot.readerKey))
                yield! ClientChrome.frameCopyRetry palette snapshot dispatch |> Option.toList
            ]
            |> List.scan
                (fun (remaining, _) control -> remaining - UiMeasure.width control, Some control)
                (columns, None)
            |> List.takeWhile (fun (remaining, _) -> remaining >= 0)
            |> List.choose snd

        let supporting = supporting columns snapshot

        let horizon =
            let alert = "!" + string<int> snapshot.attention.Count

            let alertWidth =
                if snapshot.attention.IsEmpty then
                    0
                else
                    TextWidth.measure alert + 2

            let back =
                snapshot.groupReturn
                |> Option.bind (fun returning -> snapshot.groups.TryFind returning.groupId)
                |> Option.map (fun group ->
                    "Return to group #"
                    + ClientChrome.abbreviate (max 1 (columns / 4)) (singleLine group.snapshot.title))

                |> Option.orElseWith (fun () ->
                    ClientState.selectedSession snapshot
                    |> Option.bind _.group_id
                    |> Option.filter (fun _ -> snapshot.activeGroup.IsNone)
                    |> Option.map (fun _ -> "Post in Group"))

            let backWidth =
                back |> Option.map (TextWidth.measure >> (+) 2) |> Option.defaultValue 0

            let sharing =
                if conversation.shareShell then
                    "Share output: on"
                else
                    "Share output: off"

            let sharingWidth =
                if ClientState.shellMode snapshot then
                    TextWidth.measure sharing + 1
                else
                    0

            let copies = if layout.supportingRows = 0 then copyControls else []

            let continueGroup =
                snapshot.activeGroup
                |> Option.filter (ClientGroups.canContinue snapshot)
                |> Option.map (fun _ ->
                    button "group:continue" "Continue" (fun () -> dispatch ClientAction.GroupContinue))
                |> Option.toList

            let groupControls =
                match snapshot.activeGroup with
                | Some _ ->
                    [
                        button "group:order" "Order" (fun () -> dispatch ClientAction.ToggleGroupOrder)
                        button "group:note" "Note" (fun () -> dispatch ClientAction.ToggleGroupNote)
                    ]
                | None -> []

            let ruleColumns =
                columns
                - List.sumBy UiMeasure.width groupControls
                - List.sumBy UiMeasure.width continueGroup
                - alertWidth
                - backWidth
                - sharingWidth
                - List.sumBy UiMeasure.width copies

            let segments =
                match snapshot.activeGroup with
                | Some view ->
                    let hint =
                        if view.snapshot.archived then
                            "Archived"
                        else
                            ClientGroups.targetLabel view (ClientState.composerEditor snapshot).Text

                    let hint = ClientChrome.abbreviate (max 1 (ruleColumns - 2)) hint
                    let remaining = max 0 (ruleColumns - TextWidth.measure hint - 3)
                    let title = ClientChrome.abbreviate remaining ("#" + singleLine view.snapshot.title)

                    [
                        [
                            Ui.span hint (TerminalTheme.foreground palette.SecondaryAccent)
                            if title <> "" then
                                Ui.span (" · " + title) (TerminalTheme.foreground palette.Muted)
                        ],
                        None
                    ]
                | None when ClientState.shellMode snapshot ->
                    let landmark =
                        if reader.Follow then
                            []
                        else
                            let label =
                                ClientChrome.abbreviate
                                    (max 0 (ruleColumns - 6))
                                    (ClientChrome.latestLabel pulseFrame reader snapshot)

                            [
                                [ Ui.span (label + " ") (TerminalTheme.foreground palette.Accent) ],
                                Some("horizon.latest", ClientAction.JumpToLatest)
                            ]

                    let remaining =
                        ruleColumns
                        - (landmark
                           |> List.sumBy (fst >> List.sumBy (fun span -> TextWidth.measure span.Text)))

                    let label =
                        "! Shell · "
                        + ClientChrome.directory (max 1 (min 28 (remaining - 10))) conversation.workdir

                    let style = TerminalTheme.foreground palette.Attention

                    let label = ClientChrome.abbreviate (max 0 (remaining - 2)) label

                    [
                        yield! landmark
                        [
                            Ui.span (label + " ") style
                            Ui.decoration
                                (String.replicate (max 0 (remaining - TextWidth.measure label - 1)) "─")
                                (TerminalTheme.foreground palette.ComposerBorder)
                        ],
                        None
                    ]
                | None -> horizonSegments palette ruleColumns pulseFrame snapshot

            Ui.horizontal
                [
                    ruleSegments dispatch segments |> Ui.fillWidth
                    yield! copies
                    yield! groupControls
                    yield! continueGroup
                    if sharingWidth > 0 then
                        Ui.canvas
                            {
                                Focusable = true
                                Measure = fun _ -> 1
                                Draw =
                                    fun painter ->
                                        painter.Write(1, 0, sharing, TerminalTheme.foreground palette.Attention)
                                        |> ignore
                            }
                        |> Ui.key ComposerControl.Sharing.key
                        |> Ui.fixedWidth sharingWidth
                        |> Ui.bind (fun bindings ->
                            let toggle () =
                                dispatch (ClientAction.SetShellSharing(not conversation.shareShell))

                            TerminalKeys.configureControl bindings
                            bindings.Bind(KeyPress.Of Key.Enter, toggle)
                            bindings.Bind(KeyPress.Of Key.Space, toggle)
                            bindings.Click <- Some(fun _ -> toggle ()))
                    for label in Option.toList back do
                        button "group:back" label (fun () -> dispatch ClientAction.ReturnToGroupOrParent)
                        |> Ui.fixedWidth backWidth
                    if alertWidth > 0 then
                        Ui.styledButton (TerminalTheme.foreground palette.Attention) alert (fun () ->
                            dispatch ClientAction.OpenAttention)
                        |> Ui.key "status.attention"
                        |> Ui.fixedWidth alertWidth
                        |> Ui.bind TerminalKeys.configureControl
                ]
            |> Ui.key "composer:horizon"
            |> Ui.fixedHeight layout.composerGapRows

        if TerminalLayout.hasDrawer snapshot.panel then
            Ui.vertical [ content |> Ui.fillHeight ]
        else
            Ui.vertical
                [
                    content |> Ui.fillHeight
                    Ui.vertical
                        [
                            if layout.todoRows > 0 then
                                for session in ClientState.selectedSession snapshot |> Option.toList do
                                    todoStrip
                                        palette
                                        columns
                                        layout.todoRows
                                        session.session
                                        (Composer.todos snapshot)
                                        dispatch
                            if layout.composerGapRows > 0 then
                                horizon |> Ui.inRegion FocusRegion.Composer
                            if layout.attachmentRows > 0 then
                                Composer.attachments columns snapshot
                                |> List.map (fun images ->
                                    images
                                    |> List.map (fun image ->
                                        let label =
                                            ClientChrome.abbreviate
                                                (max 1 (columns / images.Length - 11))
                                                (singleLine image.label)

                                        button
                                            ("composer:attachment:" + image.id)
                                            ("Image: " + label + " ×")
                                            (fun () -> dispatch (ClientAction.RemoveAttachment image.id)))
                                    |> Ui.horizontal)
                                |> Ui.vertical
                                |> Ui.scroll
                                |> Ui.key "composer:attachments"
                                |> Ui.fixedHeight layout.attachmentRows
                                |> Ui.inRegion FocusRegion.Composer
                            Ui.horizontal
                                [
                                    editorWidget |> Ui.fillWidth
                                    if layout.supportingRows = 0 && layout.composerGapRows = 0 then
                                        yield! copyControls
                                    for label, action in Composer.controls columns snapshot do
                                        let key = "composer:" + label.ToLowerInvariant()
                                        let caption = "[" + label + "]"

                                        ruleSegments
                                            dispatch
                                            [
                                                [ Ui.span caption (TerminalTheme.foreground palette.Accent) ],
                                                Some(key, action)
                                            ]
                                        |> Ui.fixedWidth (TextWidth.measure caption)
                                ]
                            |> Ui.fixedHeight layout.composerRows
                            |> Ui.inRegion FocusRegion.Composer
                            if layout.supportingRows > 0 then
                                let pending = QuestionActions.questions snapshot |> List.length

                                let footerControls =
                                    [
                                        if not snapshot.connected && not snapshot.reconnecting then
                                            yield "footer.reconnect", "Reconnect", ClientAction.Reconnect
                                        match supporting.action with
                                        | Some FooterAction.Details ->
                                            yield "footer.details", "Details", ClientAction.OpenPanel PanelKind.Notice
                                        | Some FooterAction.Status ->
                                            yield "footer.status", "Status", ClientAction.OpenPanel PanelKind.Status
                                        | Some FooterAction.Question when pending = 0 ->
                                            yield
                                                "question.answer",
                                                "Answer question",
                                                ClientAction.OpenPanel PanelKind.Question
                                        | _ -> ()
                                        if pending > 0 then
                                            yield
                                                "group:answer",
                                                $"Answer ({pending})",
                                                ClientAction.OpenPanel PanelKind.Question
                                    ]

                                let controlsWidth =
                                    (footerControls |> List.sumBy (fun (_, label, _) -> TextWidth.measure label + 2))
                                    + List.sumBy UiMeasure.width copyControls

                                let controlsWidth = if controlsWidth > 0 then controlsWidth + 4 else 0

                                Ui.horizontal
                                    [
                                        datumSegments
                                            palette
                                            (max 0 (columns - controlsWidth))
                                            avatarChrome.IsSome
                                            snapshot
                                        |> ruleSegments dispatch
                                        |> Ui.fillWidth
                                        if controlsWidth > 0 then
                                            Ui.text " " |> Ui.fixedWidth 1
                                        yield! copyControls
                                        for key, label, action in footerControls do
                                            button key label (fun () -> dispatch action)
                                        if controlsWidth > 0 then
                                            Ui.spans
                                                Clip
                                                [
                                                    [
                                                        Ui.decoration
                                                            " ──"
                                                            (TerminalTheme.foreground palette.ComposerBorder)
                                                    ]
                                                ]
                                            |> Ui.fixedWidth 3
                                    ]
                                |> Ui.key "footer.supporting"
                                |> Ui.fixedHeight 1
                        ]
                    |> Ui.fixedHeight (
                        layout.composerRows
                        + layout.composerGapRows
                        + layout.attachmentRows
                        + layout.todoRows
                        + layout.supportingRows
                    )
                    |> composerSurface
                    yield! shortcutWidget |> Option.map chrome |> Option.toList
                ]
