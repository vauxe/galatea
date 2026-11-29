namespace Galatea.Tui

open Galatea.Protocol

open System
open Galatea.Terminal

module ConversationView =
    let private copyCodeLabel = ReaderInteraction.copyCodeLabel

    let private workspaceName (workspace: string) =
        let trimmed = workspace.TrimEnd('/', '\\')

        if String.IsNullOrWhiteSpace trimmed then
            workspace
        else
            match System.IO.Path.GetFileName trimmed with
            | null
            | "" -> trimmed
            | name -> name

    let private landingHero (palette: TerminalPalette) (snapshot: ClientSnapshot) focusable =
        let view = ClientState.conversation snapshot

        let inherited = ClientState.draft snapshot view.workdir
        let model = view.model |> Option.orElse inherited.model
        let effort = view.effort |> Option.orElse inherited.effort

        let lines =
            [ "◇ Galatea", palette.Accent
              DisplayText.sanitize true None (workspaceName view.workdir)
              + (ClientState.gitBranch snapshot
                 |> Option.map (fun branch -> " · ⌥ " + branch)
                 |> Option.defaultValue ""),
              palette.Muted
              match model with
              | Some model ->
                  model
                  + (effort |> Option.map (fun effort -> " · " + effort) |> Option.defaultValue "")
                  + " · "
                  + (ClientState.permissionMode None snapshot).key,
                  palette.Foreground
              | None when ClientState.modelUnconfigured snapshot ->
                  "No model configured. …standing by.", palette.Attention
                  "Press Enter or /setup (or edit ~/.galatea/config.json).", palette.Muted
              | None ->
                  (if snapshot.connected then
                       "Loading model settings…"
                   else
                       "Offline · reconnect to load settings"),
                  palette.Muted
              "/ commands · @ files · ! shell · ? shortcuts", palette.Muted ]

        Ui.canvas
            { Focusable = focusable
              Measure = fun _ -> lines.Length
              Draw =
                fun painter ->
                    let x =
                        if painter.Width >= 60 then
                            max 2 ((painter.Width - 64) / 2)
                        else
                            1

                    let y = max 0 ((painter.Height - lines.Length) / 2)

                    for index, (line, color) in List.indexed lines do
                        painter.Write(x, y + index, DisplayText.sanitize true None line, TerminalTheme.foreground color)
                        |> ignore }

    let internal landing palette snapshot showHero setupEnterEligible onBlankClick =
        let focusable = not setupEnterEligible

        if showHero then
            landingHero palette snapshot focusable
        else
            Ui.canvas
                { Focusable = focusable
                  Measure = fun _ -> 0
                  Draw = fun _ -> () }
        |> Ui.key "conversation"
        |> Ui.bind (fun bindings -> bindings.Click <- Some(fun _ -> onBlankClick ()))
        |> Ui.inRegion FocusRegion.Conversation
        |> Ui.fill

    let private selected
        (ranges: ((string * TranscriptRegion) * (int * int)) list)
        (row: TranscriptRow)
        (cell: TranscriptCell)
        =
        let region =
            if row.style = DetailHeader then
                TranscriptRegion.Summary
            else
                TranscriptRegion.Body

        ranges
        |> List.exists (fun ((id, selectedRegion), (start, finish)) ->
            id = row.entryId
            && selectedRegion = region
            && cell.sourceStart >= 0
            && cell.sourceEnd > start
            && cell.sourceStart < finish)

    /// The text color of a code or diff token, or None for the row color.
    let private tokenColor (palette: TerminalPalette) token =
        match token with
        | Plain -> None
        | Keyword -> Some palette.Keyword
        | Literal -> Some palette.Literal
        | Comment -> Some palette.Comment
        | Number -> Some palette.Number
        | TypeName -> Some palette.TypeName
        | Function -> Some palette.Function
        | Added -> Some palette.Added
        | Removed -> Some palette.Removed
        | Hunk -> Some palette.Hunk
        | Meta -> Some palette.Muted

    let private alertColor (palette: TerminalPalette) =
        function
        | AlertKind.Note -> palette.Accent
        | AlertKind.Tip -> palette.Added
        | AlertKind.Important -> palette.SecondaryAccent
        | AlertKind.Warning -> palette.Attention
        | AlertKind.Caution -> palette.Error

    /// How a cell is drawn from its row style and its own emphasis and token.
    let private cellStyle (palette: TerminalPalette) promoteStrong muted (row: Style) (cell: TranscriptCell) =
        let has flag = cell.emphasis.HasFlag flag

        let attributes =
            row.Attributes
            ||| (if has InlineStyle.Strong then
                     TextAttributes.Bold
                 else
                     TextAttributes.None)
            ||| (if has InlineStyle.Emphasis || cell.token = Comment then
                     TextAttributes.Italic
                 else
                     TextAttributes.None)
            ||| (if has InlineStyle.Strike then
                     TextAttributes.Strikethrough
                 else
                     TextAttributes.None)
            ||| (if has InlineStyle.Link then
                     TextAttributes.Underline
                 else
                     TextAttributes.None)
            ||| (if cell.token = Meta then
                     TextAttributes.Bold
                 else
                     TextAttributes.None)

        let foreground =
            if has InlineStyle.Math then
                if
                    not muted
                    && row.Foreground = palette.Foreground
                    && palette.TypeName <> Color.Default
                then
                    palette.TypeName
                else
                    row.Foreground
            elif not muted && has InlineStyle.TaskUnchecked then
                palette.Muted
            elif not muted && has InlineStyle.TaskChecked then
                palette.Added
            elif has InlineStyle.Link then
                palette.Link
            else
                tokenColor palette cell.token
                |> Option.defaultValue (
                    if
                        has InlineStyle.Code
                        && row.Foreground = palette.Foreground
                        && palette.Accent <> Color.Default
                    then
                        palette.Accent
                    elif promoteStrong && has InlineStyle.Strong && row.Foreground = palette.Foreground then
                        palette.Accent
                    else
                        row.Foreground
                )

        // Inline code reads as a chip on the code surface.
        let background =
            if has InlineStyle.Code then
                palette.Surface
            else
                row.Background

        let link =
            if
                cell.link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || cell.link.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            then
                cell.link
            else
                ""

        { row with
            Foreground = foreground
            Background = background
            Attributes = attributes
            Link = link }

    let internal transcriptHeight hasTip height (reader: TranscriptState) =
        if hasTip && reader.Follow && not reader.Entries.IsEmpty && height > 1 then
            height - 1
        else
            height

    let private draw
        (palette: TerminalPalette)
        (spineTip: Span list option)
        (rewindScrub: (string * Set<string>) option)
        (state: TranscriptState)
        (painter: Painter)
        =
        let hasActiveTip =
            spineTip |> Option.exists (fun spans -> not spans.IsEmpty && state.Follow)

        let rows = state.VisibleRows

        let cursorPosition = state.Cursor

        let ranges = state.SelectionRegionRanges

        for y = 0 to rows.Length - 1 do
            let row = rows[y]

            let entry = state.Entry row.entryId
            let entryState = entry |> Option.map _.state |> Option.defaultValue ItemState.None

            let secondary =
                row.kind = TranscriptKind.Tool || row.kind = TranscriptKind.Reasoning

            let statusRange =
                if secondary && row.style = DetailHeader then
                    entry |> Option.bind TranscriptSummaryLayout.summaryStatusRange
                else
                    None

            let policy = TranscriptPresentation.statePolicy entryState
            let failed = entryState = ItemState.Failed || entryState = ItemState.Refused

            let isRewindTarget =
                rewindScrub |> Option.exists (fun (targetId, _) -> targetId = row.entryId)

            let isRewindGhosted =
                rewindScrub |> Option.exists (fun (_, ghosted) -> ghosted.Contains row.entryId)

            let baseAttributes =
                match row.style with
                | Heading
                | Subheading
                | AlertHeader _
                | TableHeader -> TextAttributes.Bold
                | CodeHeader -> TextAttributes.Italic
                | DetailHeader when not secondary -> TextAttributes.Bold
                | _ when row.kind = UserMessage && row.style <> DetailHeader -> TextAttributes.Bold
                | _ when row.kind = Reasoning && row.style <> DetailHeader -> TextAttributes.Italic
                | _ -> TextAttributes.None

            let attributes =
                if isRewindGhosted then
                    baseAttributes ||| TextAttributes.Dim
                else
                    baseAttributes

            let rowColor =
                if isRewindGhosted then
                    palette.Muted
                else
                    match row.style with
                    | Heading when row.kind = TranscriptKind.Notice && failed -> palette.Error
                    | Heading when row.kind = TranscriptKind.Notice && policy.needsAttention -> palette.Attention
                    | Heading when row.kind = TranscriptKind.Notice -> palette.Accent
                    | Heading when row.kind <> TranscriptKind.Reasoning -> palette.Accent
                    | Subheading when row.kind <> TranscriptKind.Reasoning && palette.Function <> Color.Default ->
                        palette.Function
                    | Subheading -> palette.Foreground
                    | AlertHeader kind when row.kind <> Reasoning && row.kind <> Compacted -> alertColor palette kind
                    | TableHeader -> palette.Accent
                    | Rule
                    | TableDivider -> palette.Hairline
                    | CodeHeader -> palette.Muted
                    | DetailHeader when row.kind = TranscriptKind.Compacted -> palette.Muted
                    | DetailHeader when not secondary && failed -> palette.Error
                    | DetailHeader when not secondary && policy.needsAttention -> palette.Attention
                    | DetailHeader when not secondary && policy.active -> palette.Accent
                    | _ when row.kind = TranscriptKind.Reasoning || row.kind = TranscriptKind.Compacted -> palette.Muted
                    | Math when palette.TypeName <> Color.Default -> palette.TypeName
                    | Omission
                    | Quote -> palette.Muted
                    | _ -> palette.Foreground

            // Added and removed diff lines tint their whole row; user messages stay
            // cleanly on the canvas with a left modulation accent bar unless targeted by Rewind.
            let rowBackground =
                if isRewindTarget && row.DisplayWidth > 0 then
                    palette.Surface
                else
                    match row.style, row.FirstToken with
                    | CodeHeader, _ -> palette.RecessedWell
                    | Code, Some Added -> palette.AddedBackground
                    | Code, Some Removed -> palette.RemovedBackground
                    | Code, _ -> palette.RecessedWell
                    | TableHeader, _ -> palette.Surface
                    | _ -> palette.Background

            let rowStyle =
                { Style.Default with
                    Foreground = rowColor
                    Background = rowBackground
                    Attributes = attributes }

            painter.Fill(
                0,
                y,
                painter.Width,
                1,
                { rowStyle with
                    Attributes = TextAttributes.None }
            )

            let left = if row.horizontal then state.HorizontalOffset else 0

            let mutable index = row.FirstVisibleCell left
            let right = left + painter.Width

            while index < row.cells.Length && row.CellColumn(index + 1) <= right do
                let cell = row.cells[index]
                let x = row.CellColumn(index) - left
                index <- index + 1

                if x >= 0 && x + cell.width <= painter.Width then
                    let cursor =
                        match cursorPosition with
                        | Some(TranscriptPosition.Text pos) ->
                            row.style <> DetailHeader
                            && pos.entryId = row.entryId
                            && pos.offset = cell.sourceStart
                        | Some(TranscriptPosition.Summary pos) ->
                            row.style = DetailHeader
                            && pos.entryId = row.entryId
                            && pos.offset = cell.sourceStart
                        | None -> false

                    let isSelected = not ranges.IsEmpty && selected ranges row cell

                    let promoteStrong =
                        not failed
                        && not policy.needsAttention
                        && row.kind <> Reasoning
                        && (match row.style with
                            | AlertBody _ -> false
                            | _ -> true)

                    let drawn =
                        let muted = isRewindGhosted || row.kind = Reasoning || row.kind = Compacted
                        let normal = cellStyle palette promoteStrong muted rowStyle cell

                        let normal =
                            match row.style with
                            | AlertHeader kind
                            | AlertBody kind when cell.role = CellRole.QuoteRail ->
                                { normal with
                                    Foreground = if muted then palette.Muted else alertColor palette kind }
                            | _ when
                                row.kind = Reasoning
                                && cell.token = Plain
                                && cell.link = ""
                                && cell.sourceStart >= 0
                                ->
                                { normal with
                                    Foreground = palette.Muted }
                            | DetailHeader when row.kind = Message && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground = palette.SecondaryAccent }
                            | DetailHeader when row.kind = Compacted && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground =
                                        if cell.role = CellRole.CompactionEmblem then
                                            palette.Accent
                                        else
                                            palette.Hairline }
                            | _ when row.kind = UserMessage && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground =
                                        if isRewindGhosted then
                                            palette.Muted
                                        else
                                            palette.SecondaryAccent }
                            | Quote when cell.sourceStart < 0 && x < 6 ->
                                { normal with
                                    Foreground = palette.Accent }
                            | DetailHeader when secondary && cell.sourceStart < 0 && x < 3 ->
                                { normal with
                                    Foreground =
                                        if failed then palette.Error
                                        elif policy.needsAttention then palette.Attention
                                        elif policy.active then palette.Accent
                                        else palette.Hairline }
                            | _ when secondary && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground = palette.Hairline }
                            | _ -> normal

                        if
                            match statusRange with
                            | Some(start, finish) -> cell.sourceStart >= start && cell.sourceEnd <= finish
                            | None -> false
                        then
                            { normal with
                                Foreground =
                                    if failed then palette.Error
                                    elif policy.needsAttention then palette.Attention
                                    elif policy.active then palette.Accent
                                    else normal.Foreground
                                Attributes = normal.Attributes ||| TextAttributes.Bold }
                        else
                            normal

                    let style =
                        if isSelected then
                            TerminalTheme.selectionStyle palette drawn
                        elif cursor then
                            { drawn with
                                Attributes = drawn.Attributes ||| TextAttributes.Reverse }
                        else
                            drawn

                    painter.PlaceCell(
                        x,
                        y,
                        { Cell.space style with
                            Text = cell.text
                            Width = cell.width
                            NoSelect = row.style = Rule || row.style = TableDivider }
                    )

            if
                row.style = CodeHeader
                && painter.Width >= 12
                && state.CodeHeaderSource(y).IsSome
            then
                painter.Write(
                    painter.Width - copyCodeLabel.Length,
                    y,
                    copyCodeLabel,
                    { rowStyle with
                        Foreground = palette.Accent }
                )
                |> ignore

            let x = row.DisplayWidth - left

            if
                row.sourceEnd >= 0
                && x >= 0
                && x < painter.Width
                && (cursorPosition
                    |> Option.exists (function
                        | TranscriptPosition.Text pos -> pos.entryId = row.entryId && pos.offset = row.sourceEnd
                        | TranscriptPosition.Summary _ -> false))
            then
                painter.Write(
                    x,
                    y,
                    " ",
                    { Style.Default with
                        Foreground = rowColor
                        Background = rowBackground
                        Attributes = TextAttributes.Reverse }
                )
                |> ignore

        match spineTip with
        | Some spans when hasActiveTip && painter.Height > 0 ->
            let tipY = min (painter.Height - 1) rows.Length

            painter.Fill(
                0,
                tipY,
                painter.Width,
                1,
                { Style.Default with
                    Background = palette.Background }
            )

            let mutable tipX = 0

            for part in spans do
                if tipX < painter.Width then
                    tipX <- painter.Write(tipX, tipY, part.Text, part.Style)
        | _ -> ()

    let private configureReadingKeys dispatch (bindings: Bindings) =
        let key k action =
            bindings.Bind(KeyPress.Of k, fun () -> dispatch action)

        let shifted k action =
            bindings.Bind(KeyPress.Of(k, Modifiers.Shift), fun () -> dispatch action)

        bindings.Wheel <- Some(fun delta _ -> dispatch (ReaderAction.Scroll delta))
        key Key.Up (ReaderAction.MoveCursor(-1, false))
        key Key.Down (ReaderAction.MoveCursor(1, false))
        shifted Key.Up (ReaderAction.MoveCursor(-1, true))
        shifted Key.Down (ReaderAction.MoveCursor(1, true))
        key Key.PageUp (ReaderAction.Page -1)
        key Key.PageDown (ReaderAction.Page 1)
        key Key.End ReaderAction.JumpToLatest
        key Key.Left (ReaderAction.MoveHorizontal(-1, false))
        key Key.Right (ReaderAction.MoveHorizontal(1, false))
        shifted Key.Left (ReaderAction.MoveHorizontal(-1, true))
        shifted Key.Right (ReaderAction.MoveHorizontal(1, true))
        key Key.Space ReaderAction.ToggleSelection
        key Key.Enter ReaderAction.ExpandFocused
        bindings.Bind(KeyPress.Of(Key.Home, Modifiers.Ctrl), fun () -> dispatch ReaderAction.MoveToStart)
        bindings.Bind(KeyPress.Of(Key.End, Modifiers.Ctrl), fun () -> dispatch ReaderAction.MoveToEnd)
        key Key.Escape ReaderAction.ClearSelection

    let private readingElement
        key
        palette
        (snapshot: TranscriptState)
        dispatch
        configureKeys
        (spineTip: Span list option)
        rewindScrub
        =
        let hasTip = spineTip |> Option.exists (fun spans -> not spans.IsEmpty)

        let layout width height =
            snapshot.Layout(width, transcriptHeight hasTip height snapshot)

        let hit (bounds: Rect) column row =
            let shown = layout bounds.Width bounds.Height

            let code =
                if bounds.Width >= 12 && column >= bounds.Width - copyCodeLabel.Length && row >= 0 then
                    shown.CodeHeaderSource row
                else
                    None

            match code with
            | Some source -> PointerHit.Action(source.entryId, (shown.Entry source.entryId).Value.text, source.offset)
            | None ->
                match shown.HitDisclosure(column, row) with
                | Some id -> PointerHit.Action(id, "", 0)
                | None ->
                    match shown.HitTest(column, row) with
                    | Some(TranscriptPosition.Text source) ->
                        PointerHit.Content(source.entryId, (shown.Entry source.entryId).Value.text, source.offset)
                    | Some(TranscriptPosition.Summary source) ->
                        PointerHit.Header(source.entryId, (shown.Entry source.entryId).Value.label, source.offset)
                    | None -> PointerHit.Empty

        Ui.canvas
            { Draw = fun painter -> draw palette spineTip rewindScrub (layout painter.Width painter.Height) painter
              Measure = fun _ -> 0
              Focusable = true }
        |> Ui.key key
        |> Ui.pointerHit hit
        |> Ui.bind (fun bindings ->
            let displayed = layout bindings.Bounds.Width bindings.Bounds.Height

            let point (args: MouseArgs) =
                { displayed = displayed
                  column = args.LocalColumn
                  row = args.LocalRow
                  width = args.Bounds.Width
                  height = transcriptHeight hasTip args.Bounds.Height snapshot
                  screenPoint = struct (args.Column, args.Row) }

            configureReadingKeys dispatch bindings
            bindings.Click <- Some(point >> ReaderAction.Click >> dispatch)
            bindings.DoubleClick <- Some(point >> ReaderAction.SelectWord >> dispatch)

            bindings.Drag <-
                Some(fun start ->
                    let origin = point start

                    match displayed.HitTest(origin.column, origin.row) with
                    | None -> None
                    | Some _ ->
                        dispatch (ReaderAction.BeginDrag origin)

                        Some
                            { Move = fun moved -> dispatch (ReaderAction.Drag(origin, point moved))
                              Finish = fun released -> dispatch (ReaderAction.FinishDrag(origin, point released)) })

            configureKeys bindings)

    let elementWithChrome = readingElement

    let elementFromSnapshot key palette snapshot dispatch configureKeys =
        readingElement key palette snapshot dispatch configureKeys None None

    let element = elementFromSnapshot
