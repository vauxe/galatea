namespace Galatea.Tui

open Galatea.Protocol

open System
open Galatea.Terminal

module ConversationView =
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

    /// How a cell is drawn from its row style and its own emphasis and token.
    let private cellStyle (palette: TerminalPalette) (row: Style) (cell: TranscriptCell) =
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
            if has InlineStyle.Link then
                palette.Link
            else
                tokenColor palette cell.token
                |> Option.defaultValue (
                    if has InlineStyle.Strong && row.Foreground = palette.Foreground then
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

        // Only web addresses become terminal hyperlinks; file links open in the reader.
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

    let private draw (palette: TerminalPalette) (state: TranscriptState) (painter: Painter) =
        let state = state.Layout(painter.Width, painter.Height)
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
                    entry |> Option.bind TranscriptLayout.summaryStatusRange
                else
                    None

            let policy = TranscriptPresentation.statePolicy entryState
            let failed = entryState = ItemState.Failed || entryState = ItemState.Refused

            let attributes =
                match row.style with
                | Heading -> TextAttributes.Bold
                | DetailHeader when not secondary -> TextAttributes.Bold
                | _ -> TextAttributes.None

            let rowColor =
                match row.style with
                | Heading when row.kind = TranscriptKind.Notice && failed -> palette.Error
                | Heading when row.kind = TranscriptKind.Notice && policy.needsAttention -> palette.Attention
                | Heading when row.kind = TranscriptKind.Notice -> palette.Accent
                | Heading when row.kind <> TranscriptKind.Reasoning -> palette.Accent
                | DetailHeader when not secondary && failed -> palette.Error
                | DetailHeader when not secondary && policy.needsAttention -> palette.Attention
                | DetailHeader when not secondary && policy.active -> palette.Accent
                | _ when row.kind = TranscriptKind.Reasoning -> palette.Muted
                | Omission
                | Quote -> palette.Muted
                | _ -> palette.Foreground

            // Added and removed diff lines tint their whole row.
            let rowBackground =
                match row.style, row.FirstToken with
                | Code, Some Added -> palette.AddedBackground
                | Code, Some Removed -> palette.RemovedBackground
                | Code, _ -> palette.Surface
                | _ when row.kind = UserMessage && (row.sourceStart >= 0 || row.style = InputPadding) -> palette.Surface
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

            if row.style = InputPadding && palette.Surface = Color.Default then
                painter.Write(
                    0,
                    y,
                    String.replicate painter.Width (if state.SimpleSymbols then "-" else "─"),
                    { rowStyle with
                        Foreground = palette.Outline
                        Attributes = TextAttributes.Dim }
                )
                |> ignore

            let left = if row.horizontal then state.HorizontalOffset else 0

            for x, cell in row.VisibleCells(left, painter.Width) do
                if x >= 0 && x + cell.width <= painter.Width then
                    let cursor =
                        cursorPosition
                        |> Option.exists (function
                            | TranscriptPosition.Text pos ->
                                row.style <> DetailHeader
                                && pos.entryId = row.entryId
                                && pos.offset = cell.sourceStart
                            | TranscriptPosition.Summary pos ->
                                row.style = DetailHeader
                                && pos.entryId = row.entryId
                                && pos.offset = cell.sourceStart)

                    let isSelected = selected ranges row cell

                    let drawn =
                        let normal = cellStyle palette rowStyle cell

                        let normal =
                            if row.kind = Reasoning && cell.token = Plain && cell.link = "" then
                                { normal with
                                    Foreground = palette.Muted }
                            elif row.kind = UserMessage && cell.sourceStart < 0 then
                                { normal with
                                    Foreground = palette.Accent }
                            else
                                normal

                        if
                            statusRange
                            |> Option.exists (fun (start, finish) ->
                                cell.sourceStart >= start && cell.sourceEnd <= finish)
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
                            { rowStyle with
                                Foreground = palette.SelectedText
                                Background = palette.Selection
                                Attributes =
                                    if palette.Selection = Color.Default && palette.SelectedText = Color.Default then
                                        rowStyle.Attributes ||| TextAttributes.Reverse
                                    else
                                        rowStyle.Attributes }
                        elif cursor then
                            { drawn with
                                Attributes = drawn.Attributes ||| TextAttributes.Reverse }
                        else
                            drawn

                    painter.Write(x, y, cell.text, style) |> ignore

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

    /// A focusable reading surface for a transcript. The caller supplies
    /// clipboard behavior; copyOnSelect controls automatic pointer copies.
    let element
        (key: string)
        (palette: TerminalPalette)
        (current: unit -> TranscriptState)
        (onChange: TranscriptState -> unit)
        (copyOnSelect: bool)
        (onCopy: string -> unit)
        (onCopySelection: unit -> unit)
        (onExpand: string -> unit)
        (onLoadEarlier: unit -> unit)
        (onAction: string -> unit)
        (onLink: string -> unit)
        (onBlankClick: unit -> unit)
        (configureKeys: Bindings -> unit)
        : Element =
        let expand id =
            (current ()).Entries
            |> List.tryFind (fun entry -> entry.id = id)
            |> Option.iter (fun entry ->
                if entry.kind = Tool || entry.kind = Reasoning || entry.kind = Shell then
                    onExpand id)

        let snapshot = current ()

        let configure (bindings: Bindings) =
            let mutable pressedLink: (int * int * string * TranscriptPosition) option = None
            let mutable completedLink: (int * int * string * TranscriptPosition) option = None

            // Pointer coordinates belong to the frame that was drawn, even if a
            // newer transcript has been committed but has not been painted yet.
            let displayed () =
                snapshot.Layout(bindings.Bounds.Width, bindings.Bounds.Height)

            let state () =
                (current ()).Layout(bindings.Bounds.Width, bindings.Bounds.Height)

            let sourceStillAt (column: int) (row: int) (position: TranscriptPosition) =
                let before =
                    snapshot.Entries |> List.tryFind (fun entry -> entry.id = position.EntryId)

                let after =
                    (current ()).Entries |> List.tryFind (fun entry -> entry.id = position.EntryId)

                match before, after with
                | Some original, Some latest when
                    original.kind = latest.kind
                    && (match position with
                        | TranscriptPosition.Text _ -> original.text = latest.text
                        | TranscriptPosition.Summary _ -> original.label = latest.label && original.state = latest.state)
                    ->
                    (state ()).HitTest(column, row) = Some position
                | _ -> false

            let change action = onChange (action (state ()))

            let scroll amount =
                let next = (state ()).Scroll amount
                onChange next

                if amount < 0 && next.AtStart then
                    onLoadEarlier ()

            let finishSelection () =
                let next = state ()

                let selected = next.SelectedText

                if selected <> "" && copyOnSelect then
                    onCopy selected
                elif selected = "" then
                    onChange (next.ClearSelection())

            let key k action = bindings.Bind(KeyPress.Of k, action)

            let shifted k action =
                bindings.Bind(KeyPress.Of(k, Modifiers.Shift), action)

            bindings.Wheel <- Some(fun delta _ -> scroll delta)
            key Key.Up (fun () -> change (fun value -> value.MoveCursor(-1, false)))
            key Key.Down (fun () -> change (fun value -> value.MoveCursor(1, false)))
            shifted Key.Up (fun () -> change (fun value -> value.MoveCursor(-1, true)))
            shifted Key.Down (fun () -> change (fun value -> value.MoveCursor(1, true)))
            key Key.PageUp (fun () -> scroll -(max 1 (state ()).VisibleRows.Length))
            key Key.PageDown (fun () -> scroll (max 1 (state ()).VisibleRows.Length))
            key Key.Left (fun () -> change (fun value -> value.MoveHorizontal(-1, false)))
            key Key.Right (fun () -> change (fun value -> value.MoveHorizontal(1, false)))
            shifted Key.Left (fun () -> change (fun value -> value.MoveHorizontal(-1, true)))
            shifted Key.Right (fun () -> change (fun value -> value.MoveHorizontal(1, true)))
            key Key.Space (fun () -> change _.ToggleKeyboardSelection())
            key Key.Enter (fun () -> (state ()).FocusedEntryId |> Option.iter expand)

            bindings.Bind(
                KeyPress.Of(Key.Home, Modifiers.Ctrl),
                fun () ->
                    change _.MoveToStart()
                    onLoadEarlier ()
            )

            bindings.Bind(KeyPress.Of(Key.End, Modifiers.Ctrl), fun () -> change _.MoveToEnd())
            key Key.Escape (fun () -> change _.ClearSelection())

            bindings.RightClick <-
                Some(fun args ->
                    let selected = (state ()).SelectedText

                    if selected <> "" then
                        onCopySelection ()
                    else
                        match (displayed ()).HitTest(args.LocalColumn, args.LocalRow) with
                        | Some position when sourceStillAt args.LocalColumn args.LocalRow position ->
                            change (fun value -> value.SetCursor position)
                            onAction position.EntryId
                        | _ -> ())

            bindings.DoubleClick <-
                Some(fun args ->
                    completedLink <- None

                    match (displayed ()).HitTest(args.LocalColumn, args.LocalRow) with
                    | None when
                        (state ()).HitTest(args.LocalColumn, args.LocalRow).IsNone
                        && (displayed ()).HitDisclosure(args.LocalColumn, args.LocalRow).IsNone
                        ->
                        onBlankClick ()
                    | Some position when sourceStillAt args.LocalColumn args.LocalRow position ->
                        change (fun value -> value.SelectWordAt position)
                        finishSelection ()
                    | _ -> ())

            bindings.Click <-
                Some(fun args ->
                    let link =
                        completedLink
                        |> Option.filter (fun (column, row, _, position) ->
                            column = args.LocalColumn
                            && row = args.LocalRow
                            && sourceStillAt column row position)
                        |> Option.map (fun (_, _, target, _) -> target)

                    completedLink <- None

                    match link with
                    | Some target -> onLink target
                    | None when args.LocalColumn >= 0 && args.LocalRow >= 0 ->
                        match (displayed ()).HitTest(args.LocalColumn, args.LocalRow) with
                        | None when (displayed ()).HitDisclosure(args.LocalColumn, args.LocalRow).IsSome ->
                            (displayed ()).HitDisclosure(args.LocalColumn, args.LocalRow)
                            |> Option.iter expand
                        | None when (state ()).HitTest(args.LocalColumn, args.LocalRow).IsNone -> onBlankClick ()
                        | Some position when sourceStillAt args.LocalColumn args.LocalRow position ->
                            change (fun value -> value.SetCursor position)
                        | _ ->
                            (displayed ()).HitDisclosure(args.LocalColumn, args.LocalRow)
                            |> Option.iter expand
                    | None -> ())

            bindings.Drag <-
                Some(fun start ->
                    completedLink <- None

                    let pressed =
                        (displayed ()).HitTest(start.LocalColumn, start.LocalRow)
                        |> Option.filter (sourceStillAt start.LocalColumn start.LocalRow)

                    pressedLink <-
                        pressed
                        |> Option.bind (fun position ->
                            (displayed ()).LinkAt(start.LocalColumn, start.LocalRow)
                            |> Option.map (fun target -> start.LocalColumn, start.LocalRow, target, position))

                    match pressed with
                    | None -> None
                    | Some position ->
                        change (fun value -> value.BeginSelectionAt position)

                        Some
                            { Move =
                                fun moved ->
                                    pressedLink <- None
                                    let initial = (current ()).Layout(moved.Bounds.Width, moved.Bounds.Height)

                                    let vertical =
                                        if moved.LocalRow < 0 then -1
                                        elif moved.LocalRow >= initial.VisibleRows.Length then 1
                                        else 0

                                    let next = if vertical = 0 then initial else initial.Scroll vertical

                                    let horizontal =
                                        if moved.LocalColumn < 0 then -1
                                        elif moved.LocalColumn >= moved.Bounds.Width then 1
                                        else 0

                                    let next =
                                        if horizontal = 0 then
                                            next
                                        else
                                            next.ScrollHorizontal horizontal

                                    let line = max 0 (min (next.VisibleRows.Length - 1) moved.LocalRow)

                                    let hit =
                                        next.HitTest(moved.LocalColumn, line)
                                        |> Option.bind (fun endpoint ->
                                            let origin = position
                                            let target = endpoint

                                            let forward =
                                                if target.EntryId = origin.EntryId then
                                                    let key value =
                                                        match value with
                                                        | TranscriptPosition.Summary pos -> 0, pos.offset
                                                        | TranscriptPosition.Text pos -> 1, pos.offset

                                                    key target > key origin
                                                    || (key target = key origin
                                                        && moved.LocalColumn > start.LocalColumn)
                                                else
                                                    let index id =
                                                        next.Entries |> List.tryFindIndex (fun entry -> entry.id = id)

                                                    match index origin.EntryId, index target.EntryId with
                                                    | Some first, Some last -> last > first
                                                    | _ -> false

                                            if forward then
                                                next.HitTestAfter(moved.LocalColumn, line)
                                            else
                                                Some endpoint)

                                    let next =
                                        hit
                                        |> Option.map (fun position -> next.ExtendSelectionAt position)
                                        |> Option.defaultValue next

                                    onChange next

                                    if vertical < 0 && next.AtStart then
                                        onLoadEarlier ()
                              Finish =
                                fun released ->
                                    completedLink <-
                                        pressedLink
                                        |> Option.filter (fun (column, row, target, position) ->
                                            column = released.LocalColumn
                                            && row = released.LocalRow
                                            && sourceStillAt column row position
                                            && (state ()).LinkAt(column, row) = Some target)

                                    pressedLink <- None
                                    finishSelection () })

            configureKeys bindings

        Ui.canvas
            { Draw = draw palette snapshot
              Measure = fun _ -> 0
              Focusable = true }
        |> Ui.key key
        |> Ui.bind configure
