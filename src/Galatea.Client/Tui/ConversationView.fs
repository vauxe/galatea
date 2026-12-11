namespace Galatea.Tui

open Galatea.Protocol

open System
open Galatea.Terminal

module ConversationView =
    let private copyCodeLabel = ReaderInteraction.copyCodeLabel

    let private onCopyLabel width column =
        width >= 12 && column >= width - copyCodeLabel.Length && column < width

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
        | TokenKind.Plain -> None
        | TokenKind.Keyword -> Some palette.Keyword
        | TokenKind.Literal -> Some palette.Literal
        | TokenKind.Comment -> Some palette.Comment
        | TokenKind.Number -> Some palette.Number
        | TokenKind.TypeName -> Some palette.TypeName
        | TokenKind.Function -> Some palette.Function
        | TokenKind.Operator -> Some palette.Operator
        | TokenKind.Punctuation -> Some palette.Punctuation
        | TokenKind.Constant -> Some palette.Constant
        | TokenKind.Property -> Some palette.Property
        | TokenKind.Added -> Some palette.Added
        | TokenKind.Removed -> Some palette.Removed
        | TokenKind.Hunk -> Some palette.Hunk
        | TokenKind.Macro -> Some palette.Macro
        | TokenKind.Variable -> Some palette.Variable
        | TokenKind.Section -> Some palette.Section
        | TokenKind.Regex -> Some palette.Regex
        | TokenKind.MdHeading -> Some palette.Heading
        | TokenKind.MdHeadingPunctuation -> Some palette.HeadingPunctuation
        | TokenKind.MdQuote -> Some palette.Quote
        | TokenKind.MdCode -> Some palette.InlineCode
        | TokenKind.MdList -> Some palette.ListMarker
        | TokenKind.MdLink -> Some palette.Link
        | TokenKind.Meta -> Some palette.Muted
        | _ -> None

    let private alertColor (palette: TerminalPalette) =
        function
        | AlertKind.Note -> palette.AlertNote
        | AlertKind.Tip -> palette.AlertTip
        | AlertKind.Important -> palette.AlertImportant
        | AlertKind.Warning -> palette.AlertWarning
        | AlertKind.Caution -> palette.AlertCaution

    /// How a cell is drawn from its row style and its own emphasis and token.
    let private cellStyle (palette: TerminalPalette) semantic muted (row: Style) (cell: TranscriptCell) =
        let has flag = cell.emphasis.HasFlag flag

        let attributes =
            row.Attributes
            ||| (if has InlineStyle.Strong then
                     TextAttributes.Bold
                 else
                     TextAttributes.None)
            ||| (if has InlineStyle.Emphasis || cell.token = TokenKind.Comment then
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
            ||| (if cell.token = TokenKind.Meta then
                     TextAttributes.Bold
                 else
                     TextAttributes.None)

        let foreground =
            if not semantic then
                row.Foreground
            elif has InlineStyle.Link then
                palette.Link
            elif cell.token <> TokenKind.Plain then
                tokenColor palette cell.token |> Option.defaultValue row.Foreground
            elif muted then
                row.Foreground
            elif has InlineStyle.Math then
                palette.TypeName
            elif has InlineStyle.TaskUnchecked then
                palette.Muted
            elif has InlineStyle.TaskChecked then
                palette.Added
            elif has InlineStyle.Code then
                palette.InlineCode
            else
                row.Foreground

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
            Attributes = attributes
            Link = link
        }

    [<NoComparison>]
    type internal Viewport =
        {
            reader: TranscriptState
            active: string option
            previousUser: TranscriptEntry option
            height: int
            topInset: int
            bottomTip: bool
        }

    let internal spins (reader: TranscriptState) (row: TranscriptRow) =
        row.style = DetailHeader
        && (reader.Entry row.entryId |> Option.exists TranscriptPresentation.isSpinning)
        && (row.cells
            |> Array.exists (fun cell -> cell.role = CellRole.Disclosure && cell.text <> " "))

    let internal layout showPreviousUser hasTip width height (reader: TranscriptState) =
        let shown = reader.LayoutWidth width

        let previousUser =
            if showPreviousUser && not shown.Follow && height > 1 then
                shown.PreviousUserAtHeight(height - 1)
            else
                None

        let active =
            if shown.Follow then
                let rows = shown.Rows
                let first = max 0 (rows.Length - max 1 height)

                let mutable index = rows.Length - 1
                let mutable active = None

                while index >= first && active.IsNone do
                    let row = rows[index]

                    if spins shown row then
                        active <- Some row.entryId

                    index <- index - 1

                active
            else
                None

        let topInset = if previousUser.IsSome then 1 else 0
        let bottomTip = hasTip && shown.Follow && active.IsNone && height > 1
        let lines = height - topInset - (if bottomTip then 1 else 0)

        {
            reader = shown.Layout(width, lines)
            active = active
            previousUser = previousUser
            height = lines
            topInset = topInset
            bottomTip = bottomTip
        }

    let private draw
        (palette: TerminalPalette)
        (spineTip: Span list option)
        (viewport: Viewport)
        pulse
        (rewindScrub: (string * Set<string>) option)
        (painter: Painter)
        =
        let state = viewport.reader
        let active = viewport.active
        let rows = state.VisibleRows

        let hovered =
            painter.Hover
            |> Option.bind (fun struct (column, row) -> state.HitFoldBlock(column, row - viewport.topInset))

        let cursorPosition = state.Cursor

        let ranges = state.SelectionRegionRanges
        let hasBackdrop = painter.Buffer.HasBackdrop || painter.Buffer.HasGraphics
        let canvas = TerminalTheme.canvasStyle palette painter

        if not hasBackdrop && palette.Background <> Default then
            painter.FillAll canvas

        for line = 0 to rows.Length - 1 do
            let y = line + viewport.topInset
            let row = rows[line]

            let entry = state.Entry row.entryId
            let entryState = entry |> Option.map _.state |> Option.defaultValue ItemState.None

            let secondary =
                row.kind = TranscriptKind.Tool || row.kind = TranscriptKind.Reasoning

            let statusRange =
                if secondary && row.style = DetailHeader then
                    entry |> Option.bind TranscriptSummaryLayout.summaryStatus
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
                | CodeHeader
                | Quote -> TextAttributes.Italic
                | UserDivider -> TextAttributes.None
                | DetailHeader when not secondary -> TextAttributes.Bold
                | _ when row.kind = UserMessage && row.style <> DetailHeader -> TextAttributes.Bold
                | _ when row.kind = Reasoning && row.style <> DetailHeader -> TextAttributes.Italic
                | _ -> TextAttributes.None

            let attributes =
                if isRewindTarget then
                    baseAttributes ||| TextAttributes.Bold
                elif isRewindGhosted then
                    baseAttributes ||| TextAttributes.Dim
                else
                    baseAttributes

            let blockHovered = secondary && hovered = Some row.entryId

            let reasoningInk =
                if palette.Placeholder = Color.Default then
                    palette.Muted
                else
                    palette.Placeholder

            let rowColor =
                if isRewindGhosted then
                    palette.Muted
                else
                    match row.style with
                    | Heading when row.kind = TranscriptKind.Notice && failed -> palette.Error
                    | Heading when row.kind = TranscriptKind.Notice && policy.needsAttention -> palette.Attention
                    | Heading when row.kind = TranscriptKind.Notice -> palette.Info
                    | Heading when row.kind <> TranscriptKind.Reasoning -> palette.Heading
                    | Subheading when row.kind <> TranscriptKind.Reasoning -> palette.Heading
                    | AlertHeader kind when row.kind <> Reasoning && row.kind <> Compacted -> alertColor palette kind
                    | TableHeader when row.kind <> TranscriptKind.Reasoning -> palette.Heading
                    | Rule
                    | UserDivider -> palette.Hairline
                    | TableDivider ->
                        if row.kind = Reasoning || row.kind = Compacted then
                            palette.Muted
                        else
                            palette.TableBorder
                    | CodeHeader -> palette.Muted
                    | DetailHeader when row.kind = TranscriptKind.Compacted -> palette.Muted
                    | DetailHeader when not secondary && failed -> palette.Error
                    | DetailHeader when not secondary && policy.needsAttention -> palette.Attention
                    | DetailHeader when not secondary && policy.active -> palette.Accent
                    | _ when row.kind = TranscriptKind.Reasoning || row.kind = TranscriptKind.Compacted -> palette.Muted
                    | Math when palette.TypeName <> Color.Default -> palette.TypeName
                    | Omission
                    | ReadFailure -> palette.Muted
                    | Quote -> palette.Quote
                    | _ -> palette.Foreground

            let rowStyle =
                { Style.Default with
                    Foreground =
                        if isRewindTarget && row.style <> UserDivider then
                            palette.Accent
                        else
                            rowColor
                    Background =
                        if not hasBackdrop && row.style = Code then
                            match row.FirstSourceCell with
                            | Some { token = TokenKind.Added } -> palette.AddedBackground
                            | Some {
                                       token = TokenKind.Removed
                                       text = "-"
                                   } -> palette.RemovedBackground
                            | _ -> canvas.Background
                        else
                            canvas.Background
                    Attributes = attributes
                }

            painter.Fill(
                0,
                y,
                painter.Width,
                1,
                { rowStyle with
                    Attributes = TextAttributes.None
                }
            )

            let left = if row.horizontal then state.HorizontalOffset else 0

            let mutable index = row.FirstVisibleCell left
            let right = left + painter.Width
            let mutable lastSelectable = -1
            let isActive = active = Some row.entryId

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

                    let semantic = not failed && not policy.needsAttention

                    let drawn =
                        let muted =
                            isRewindGhosted
                            || (row.kind = Reasoning && not blockHovered)
                            || row.kind = Compacted

                        let normal = cellStyle palette semantic muted rowStyle cell

                        let normal =
                            match row.style, cell.role with
                            | _, CellRole.TableSeparator ->
                                { normal with
                                    Foreground = if muted then palette.Muted else palette.TableBorder
                                }
                            | _, CellRole.ListMarker ->
                                { normal with
                                    Foreground = if muted then palette.Muted else palette.ListMarker
                                }
                            | (AlertHeader kind | AlertBody kind), CellRole.QuoteRail _ ->
                                { normal with
                                    Foreground = if muted then palette.Muted else alertColor palette kind
                                }
                            | _, CellRole.QuoteRail depth ->
                                { normal with
                                    Foreground =
                                        if muted then
                                            palette.Muted
                                        else
                                            palette.IndentGuides[depth % palette.IndentGuides.Length]
                                }
                            | DetailHeader, _ when cell.role = CellRole.DetailSuccess ->
                                { normal with
                                    Foreground = palette.Added
                                }
                            | _ when
                                row.kind = Reasoning
                                && cell.token = TokenKind.Plain
                                && cell.link = ""
                                && cell.sourceStart >= 0
                                ->
                                if blockHovered then
                                    { normal with
                                        Foreground = palette.Foreground
                                    }
                                else
                                    { normal with
                                        Foreground = reasoningInk
                                        Attributes =
                                            if reasoningInk = Color.Default then
                                                normal.Attributes ||| TextAttributes.Dim
                                            else
                                                normal.Attributes
                                    }
                            | DetailHeader, _ when blockHovered || (isActive && cell.role = CellRole.Disclosure) ->
                                { normal with
                                    Foreground = palette.Accent
                                }
                            | DetailHeader, _ when semantic && not muted && cell.emphasis.HasFlag InlineStyle.Strong ->
                                { normal with
                                    Foreground = palette.Accent
                                }
                            | _ when cell.role = CellRole.DetailRail ->
                                { normal with
                                    Foreground = if blockHovered then palette.Accent else palette.Hairline
                                }
                            | DetailHeader, _ when row.kind = Message && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground = palette.SecondaryAccent
                                }
                            | DetailHeader, _ when row.kind = Compacted && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground =
                                        if cell.role = CellRole.CompactionEmblem then
                                            palette.Accent
                                        else
                                            palette.CheckpointRule
                                }
                            | _ when cell.role = CellRole.UserBeam && not isRewindGhosted ->
                                { normal with
                                    Foreground = palette.SecondaryAccent
                                }
                            | DetailHeader, _ when secondary && cell.sourceStart < 0 && x < 3 ->
                                { normal with
                                    Foreground =
                                        if failed then palette.Error
                                        elif policy.needsAttention then palette.Attention
                                        elif policy.active then palette.Accent
                                        else palette.Hairline
                                }
                            | _ when secondary && cell.sourceStart < 0 ->
                                { normal with
                                    Foreground = palette.Hairline
                                }
                            | _ when
                                blockHovered
                                && cell.token = TokenKind.Plain
                                && cell.link = ""
                                && (row.kind = Compacted
                                    || row.style = CodeHeader
                                    || row.style = Omission
                                    || row.style = ReadFailure)
                                ->
                                { normal with
                                    Foreground = palette.Foreground
                                }
                            | _ -> normal

                        match statusRange with
                        | Some(start, finish, status) when cell.sourceStart >= start && cell.sourceEnd <= finish ->
                            { normal with
                                Foreground =
                                    if failed then
                                        palette.Error
                                    elif policy.needsAttention || status = TranscriptPresentation.awaitingApproval then
                                        palette.Attention
                                    elif policy.active then
                                        palette.Accent
                                    else
                                        normal.Foreground
                                Attributes = (normal.Attributes &&& ~~~TextAttributes.Dim) ||| TextAttributes.Bold
                            }
                        | _ -> normal

                    let style =
                        if isSelected then
                            TerminalTheme.selectionStyle palette drawn
                        elif cursor then
                            { drawn with
                                Attributes = drawn.Attributes ||| TextAttributes.Reverse
                            }
                        else
                            drawn

                    let noSelect = cell.sourceStart < 0 || row.style = Rule || row.style = TableDivider

                    if not noSelect then
                        lastSelectable <- x + cell.width - 1

                    painter.PlaceCell(
                        x,
                        y,
                        { Cell.space style with
                            Text =
                                if isActive && cell.role = CellRole.Disclosure && cell.text <> " " then
                                    pulse
                                else
                                    cell.text
                            Width = cell.width
                            NoSelect = noSelect
                        }
                    )

            if
                not hasBackdrop
                && row.style = Code
                && (row.FirstToken = Some TokenKind.Added || row.FirstToken = Some TokenKind.Removed)
            then
                for x = lastSelectable + 1 to painter.Width - 1 do
                    painter.PlaceCell(
                        x,
                        y,
                        { Cell.space rowStyle with
                            NoSelect = true
                        }
                    )

            if
                lastSelectable >= 0
                && line + 1 < rows.Length
                && not row.hardBreakAfter
                && not row.horizontal
                && row.style <> DetailHeader
            then
                let next = rows[line + 1]

                if
                    next.entryId = row.entryId
                    && next.style = row.style
                    && next.sourceStart >= row.sourceEnd
                then
                    match entry, next.FirstSource with
                    | Some entry, Some first when first >= row.sourceEnd && row.sourceEnd >= 0 ->
                        let gap = entry.text.AsSpan(row.sourceEnd, first - row.sourceEnd)

                        if gap.IndexOfAny('\n', '\r') < 0 then
                            let indent =
                                next.cells
                                |> Seq.takeWhile (fun cell -> cell.sourceStart < 0)
                                |> Seq.sumBy _.width

                            painter.MarkSoftWrap(lastSelectable, y, 0, indent = indent)
                    | _ -> ()
            elif row.sourceStart >= 0 && row.sourceStart = row.sourceEnd then
                painter.MarkBlankLine y

            if
                row.style = CodeHeader
                && painter.Width >= 12
                && state.CodeHeaderSource(line).IsSome
            then
                let style =
                    { rowStyle with
                        Foreground = palette.Accent
                    }

                let style =
                    if
                        painter.Hover
                        |> Option.exists (fun struct (column, row) -> row = y && onCopyLabel painter.Width column)
                    then
                        UiDraw.inlineHoverStyle palette.Foreground palette.Hover style
                    else
                        style

                painter.Write(painter.Width - copyCodeLabel.Length, y, copyCodeLabel, style, noSelect = true)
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
                        Attributes = TextAttributes.Reverse
                    },
                    noSelect = true
                )
                |> ignore

        for entry in Option.toList viewport.previousUser do
            let hovered = painter.Hover |> Option.exists (fun struct (_, row) -> row = 0)

            let summary =
                entry.text.Split('\n')
                |> Array.tryFind (System.String.IsNullOrWhiteSpace >> not)
                |> Option.map (fun line -> DisplayText.sanitize false (Some ' ') (line.Trim()))
                |> Option.defaultValue "User message"

            let style =
                { Style.Default with
                    Foreground = if hovered then palette.Accent else palette.Muted
                    Attributes =
                        if hovered then
                            TextAttributes.Underline
                        else
                            TextAttributes.None
                }

            let spans =
                [
                    Ui.span "↑ " style
                    Ui.span
                        "▐ "
                        { style with
                            Foreground = palette.SecondaryAccent
                        }
                    Ui.span summary style
                ]

            let mutable x = 0

            for part in UiDraw.ellipsize spans painter.Width do
                x <- painter.Write(x, 0, part.Text, part.Style, noSelect = true)

        if viewport.bottomTip then
            for spans in Option.toList spineTip do
                let tipY = min (painter.Height - 1) rows.Length
                let mutable tipX = 0

                for part in spans do
                    if tipX < painter.Width then
                        tipX <- painter.Write(tipX, tipY, part.Text, part.Style, noSelect = true)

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
        pulse
        rewindScrub
        showPreviousUser
        =
        let mutable cached = ValueNone

        let layout width height =
            match cached with
            | ValueSome(struct (w, h, viewport)) when w = width && h = height -> viewport
            | _ ->
                let viewport = layout showPreviousUser spineTip.IsSome width height snapshot
                cached <- ValueSome(struct (width, height, viewport))
                viewport

        let hit (bounds: Rect) column row =
            let viewport = layout bounds.Width bounds.Height
            let shown = viewport.reader
            let line = row - viewport.topInset

            match viewport.previousUser with
            | Some entry when row = 0 -> PointerHit.Action(entry.id, "", 0)
            | _ ->
                let code =
                    if onCopyLabel bounds.Width column then
                        shown.CodeHeaderSource line
                    else
                        None

                match code with
                | Some source ->
                    PointerHit.Action(source.entryId, (shown.Entry source.entryId).Value.text, source.offset)
                | None ->
                    match shown.HitDisclosure(column, line), shown.LinkAt(column, line) with
                    | Some id, None ->
                        let entry = (shown.Entry id).Value
                        PointerHit.Action(id, "", if entry.expanded then 1 else 0)
                    | _ ->
                        match shown.HitTest(column, line) with
                        | Some(TranscriptPosition.Text source) ->
                            PointerHit.Content(source.entryId, (shown.Entry source.entryId).Value.text, source.offset)
                        | Some(TranscriptPosition.Summary source) ->
                            PointerHit.Header(source.entryId, (shown.Entry source.entryId).Value.label, source.offset)
                        | None -> PointerHit.Empty

        Ui.canvas
            {
                Draw =
                    fun painter ->
                        let viewport = layout painter.Width painter.Height
                        draw palette spineTip viewport pulse rewindScrub painter
                Measure = fun _ -> 0
                Focusable = true
            }
        |> Ui.key key
        |> Ui.pointerHit hit
        |> Ui.hoverHit (fun bounds column row ->
            let viewport = layout bounds.Width bounds.Height
            let line = row - viewport.topInset

            match viewport.previousUser with
            | Some entry when row = 0 -> ValueSome(struct (entry.id, -2))
            | _ ->
                let copy =
                    if onCopyLabel bounds.Width column then
                        viewport.reader.CodeHeaderSource line
                    else
                        None

                match copy with
                | Some source -> ValueSome(struct (source.entryId, source.offset))
                | None ->
                    viewport.reader.HitFoldBlock(column, line)
                    |> Option.map (fun id -> struct (id, -1))
                    |> ValueOption.ofOption)
        |> Ui.bind (fun bindings ->
            let viewport = layout bindings.Bounds.Width bindings.Bounds.Height
            let displayed = viewport.reader

            let point (args: MouseArgs) =
                {
                    displayed = displayed
                    column = args.LocalColumn
                    row = args.LocalRow - viewport.topInset
                    width = args.Bounds.Width
                    height = args.Bounds.Height
                    topInset = viewport.topInset
                    screenPoint = struct (args.Column, args.Row)
                }

            let click action (args: MouseArgs) =
                match viewport.previousUser with
                | Some entry when args.LocalRow = 0 -> dispatch (ReaderAction.JumpToPreviousUser entry.id)
                | _ -> point args |> action |> dispatch

            configureReadingKeys dispatch bindings
            bindings.Click <- Some(click ReaderAction.Click)
            bindings.DoubleClick <- Some(click ReaderAction.SelectWord)

            bindings.Drag <-
                Some(fun start ->
                    let origin = point start

                    match displayed.HitTest(origin.column, origin.row) with
                    | None -> None
                    | Some _ ->
                        dispatch (ReaderAction.BeginDrag origin)

                        Some
                            {
                                Move = fun moved -> dispatch (ReaderAction.Drag(origin, point moved))
                                Wheel =
                                    Some(fun amount moved ->
                                        dispatch (ReaderAction.ScrollDrag(amount, origin, point moved)))
                                Finish = fun released -> dispatch (ReaderAction.FinishDrag(origin, point released))
                            })

            configureKeys bindings)

    let internal elementWithChrome
        key
        palette
        snapshot
        dispatch
        configureKeys
        spineTip
        pulse
        rewindScrub
        showPreviousUser
        =
        readingElement key palette snapshot dispatch configureKeys spineTip pulse rewindScrub showPreviousUser

    let elementFromSnapshot key palette snapshot dispatch configureKeys =
        readingElement key palette snapshot dispatch configureKeys None "⠋" None false
