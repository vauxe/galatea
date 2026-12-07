namespace Galatea.Terminal

open System
open System.Collections.Generic

/// Drawing of arranged elements.
module internal UiDraw =
    let inlineHoverStyle foreground background (normal: Style) =
        let style =
            if background = Default then
                normal
            else
                { normal with
                    Foreground = foreground
                    Background = background
                }

        { style with
            Attributes = style.Attributes ||| TextAttributes.Underline
        }

    let private resolve (inherited: Style) (style: Style) =
        { style with
            Foreground =
                if style.Foreground = Default then
                    inherited.Foreground
                else
                    style.Foreground
            Background =
                if style.Background = Default then
                    inherited.Background
                else
                    style.Background
        }

    let private borderGlyphs = "╭", "╮", "╰", "╯", "─", "│"

    let private highlightForeground (row: Style) focusedSelected reversed (resolved: Style) =
        match row.Background, resolved.Foreground with
        | _ when reversed -> row
        | Rgb _ as background, (Rgb _ as foreground) ->
            { resolved with
                Foreground = ColorPalette.ensureReadable background row.Foreground foreground
                Background = background
            }
        | Default, _ -> resolved
        | _ when focusedSelected -> row
        | background, _ -> Style.withBackground background resolved

    let private fittingPrefix (text: string) limit =
        let mutable finish = 0
        let mutable used = 0
        let mutable fitting = true

        while fitting && finish < text.Length do
            let length = Globalization.StringInfo.GetNextTextElementLength(text, finish)
            let size = TextWidth.cluster text finish length

            if used + size <= limit then
                finish <- finish + length
                used <- used + size
            else
                fitting <- false

        struct (finish, used)

    let ellipsize (line: Span list) width =
        if UiLayout.lineWidth line <= width then
            UiLayout.graphemeSpans line
        else
            let marker = if width > 0 then "…" else ""
            let mutable remaining = max 0 (width - TextWidth.measure marker)

            let kept =
                [
                    for part in UiLayout.graphemeSpans line do
                        if remaining > 0 then
                            let struct (finish, used) = fittingPrefix part.Text remaining

                            if finish = part.Text.Length then
                                remaining <- remaining - used

                                if finish > 0 then
                                    yield part
                            else
                                remaining <- 0

                                if finish > 0 then
                                    yield
                                        { part with
                                            Text = part.Text.Substring(0, finish)
                                        }
                ]

            let style =
                match List.tryLast line with
                | Some part -> part.Style
                | None -> Style.Default

            if marker <> "" then
                kept @ [ Ui.span marker style ]
            else
                kept

    /// Draw the tree. Returns the terminal cursor position for a focused editor.
    let rec draw
        (theme: Theme)
        (state: UiViewState)
        (focused: string)
        (focusWithin: HashSet<Arranged>)
        (hover: struct (int * int) voption)
        (inherited: Style)
        (buffer: CellBuffer)
        (arranged: Arranged)
        : struct (int * int) voption =
        let element = arranged.Element
        let painter = Painter(buffer, arranged.Bounds, arranged.Clip)

        let hovered =
            hover |> ValueOption.exists (fun struct (x, y) -> arranged.Clip.Contains(x, y))

        let isFocused = element.Key <> "" && element.Key = focused

        let children inheritedStyle =
            arranged.Children
            |> List.fold
                (fun cursor child ->
                    match draw theme state focused focusWithin hover inheritedStyle buffer child with
                    | ValueSome position -> ValueSome position
                    | ValueNone -> cursor)
                ValueNone

        match element.Node with
        | Empty -> ValueNone
        | Label(lines, mode) ->
            let writeRow y (softWrap: int voption) (line: Span list) =
                let mutable x = 0

                for part in line do
                    x <- painter.Write(x, y, part.Text, resolve inherited part.Style, noSelect = part.NoSelect)

                match softWrap with
                | ValueSome spaces when x > 0 -> painter.MarkSoftWrap(x - 1, y, spaces)
                | _ when
                    buffer.HasBackdrop
                    && not element.NoSelect
                    && (line |> List.forall (fun span -> String.IsNullOrWhiteSpace span.Text))
                    ->
                    painter.MarkBlankLine y
                | _ -> ()

            match mode with
            | Wrap ->
                arranged.WrappedRows
                |> List.iteri (fun y (line, softWrap) -> writeRow y softWrap line)
            | Ellipsis ->
                lines
                |> List.iteri (fun y line -> ellipsize line painter.Width |> writeRow y ValueNone)
            | Clip ->
                lines
                |> List.iteri (fun y line -> writeRow y ValueNone (UiLayout.graphemeSpans line))

            if element.NoSelect then
                painter.MarkNoSelect()

            ValueNone
        | Painted(style, _) ->
            let style = resolve inherited style
            painter.FillAll style
            children style
        | FrostedScrim(tint, amount, _) ->
            let area = arranged.Clip
            buffer.DimRect(area.X, area.Y, area.Width, area.Height, tint, amount)
            children { inherited with Background = Default }
        | Bordered(spec, _) ->
            let focusedStyle =
                spec.FocusedStyle |> Option.filter (fun _ -> focusWithin.Contains arranged)

            let style = resolve inherited (defaultArg focusedStyle spec.Style)

            let topLeft, topRight, bottomLeft, bottomRight, horizontal, vertical = borderGlyphs

            let width, height = painter.Width, painter.Height

            if width >= 2 && height >= 2 then
                let line = String(horizontal[0], width - 2)
                painter.Write(0, 0, topLeft + line + topRight, style, noSelect = true) |> ignore

                painter.Write(0, height - 1, bottomLeft + line + bottomRight, style, noSelect = true)
                |> ignore

                for y = 1 to height - 2 do
                    painter.Write(0, y, vertical, style, noSelect = true) |> ignore
                    painter.Write(width - 1, y, vertical, style, noSelect = true) |> ignore

                if spec.Title <> "" && width > 4 then
                    let titleStyle =
                        if focusedStyle.IsNone && spec.Style = theme.Border then
                            resolve inherited theme.Muted
                        else
                            style

                    let title = ellipsize [ Ui.span (" " + spec.Title + " ") titleStyle ] (width - 4)

                    let mutable x = 2

                    for part in title do
                        x <- painter.Write(x, 0, part.Text, part.Style)

            children inherited
        | Button spec ->
            let isFocused = isFocused && spec.Focusable

            if not spec.Framed then
                let normal = defaultArg spec.Style theme.Text

                let style =
                    if isFocused then
                        { normal with
                            Background = Default
                            Attributes = normal.Attributes ||| TextAttributes.Bold ||| TextAttributes.Underline
                        }
                    elif hovered then
                        inlineHoverStyle theme.Hover.Foreground theme.Hover.Background normal
                    else
                        normal

                painter.Write(0, 0, spec.Label, resolve inherited style) |> ignore
            elif isFocused then
                let style = resolve inherited theme.Selected

                let label =
                    if theme.Surface <> Default then
                        " " + spec.Label + " "
                    else
                        UiLayout.buttonText spec.Label

                painter.Write(0, 0, label, style) |> ignore
            elif hovered then
                let style = resolve inherited theme.Hover
                painter.Write(0, 0, UiLayout.buttonText spec.Label, style) |> ignore
            elif theme.Accent.Foreground <> Default then
                let labelStyle = defaultArg spec.Style theme.Text |> resolve inherited
                let bracketStyle = resolve inherited theme.Muted

                let col1 = painter.Write(0, 0, "[", bracketStyle)
                let col2 = painter.Write(col1, 0, spec.Label, labelStyle)
                painter.Write(col2, 0, "]", bracketStyle) |> ignore
            else
                let style = defaultArg spec.Style theme.Text |> resolve inherited
                painter.Write(0, 0, UiLayout.buttonText spec.Label, style) |> ignore

            ValueNone
        | ListBox spec ->
            let count = spec.Items.Length
            let current = state.ListIndex(element.Key, spec)
            let height = max 1 painter.Height

            let top =
                state.Scrolls
                |> Map.tryFind (spec.StateKey element.Key)
                |> Option.defaultValue 0

            for y = 0 to height - 1 do
                let index = top + y

                if index < count && spec.Dividers.Contains index then
                    painter.Write(0, y, String('─', painter.Width), resolve inherited theme.Border, noSelect = true)
                    |> ignore
                elif index < count then
                    let header = spec.SectionHeaders.Contains index
                    let selected = not header && index = current
                    let focusedSelected = selected && isFocused

                    let rowHovered =
                        not header
                        && (hover
                            |> ValueOption.exists (fun struct (x, row) ->
                                arranged.Clip.Contains(x, row) && row = arranged.Bounds.Y + y))

                    let style =
                        if header then theme.SectionHeader
                        elif focusedSelected then theme.ListSelected
                        elif rowHovered then theme.Hover
                        elif selected then theme.ListInactiveSelected
                        else theme.Text
                        |> resolve inherited

                    let ranges = spec.StyledRanges |> Map.tryFind index |> Option.defaultValue []
                    let fillRow = (selected || rowHovered) && style.Background <> Default
                    let reversed = style.Attributes.HasFlag TextAttributes.Reverse

                    if fillRow && ranges.IsEmpty then
                        painter.Fill(0, y, painter.Width, 1, style)

                    let showActiveBeam = isFocused || spec.ActiveWhenUnfocused

                    let marker =
                        if not selected then "  "
                        elif showActiveBeam then "❯ "
                        else "• "

                    painter.Write(
                        0,
                        y,
                        marker,
                        { style with
                            Foreground = theme.SecondaryAccent.Foreground
                            Attributes =
                                (style.Attributes ||| theme.SecondaryAccent.Attributes)
                                &&& ~~~TextAttributes.Reverse
                        }
                    )
                    |> ignore

                    let itemText = spec.Items[index]

                    let valueSplit =
                        if index < spec.ValueColumns.Length then
                            spec.ValueColumns[index]
                        else
                            None

                    match valueSplit with
                    | Some(valStart, tone) when valStart >= 0 && valStart < itemText.Length ->
                        let leftPart = itemText.Substring(0, valStart)
                        let valPart = itemText.Substring valStart

                        let valStyle =
                            match tone with
                            | ListValueTone.Styled custom ->
                                let resolved = resolve inherited custom

                                if
                                    focusedSelected
                                    || rowHovered
                                    || (selected && theme.ListInactiveSelected.Background <> Default)
                                then
                                    let attributes =
                                        if focusedSelected then
                                            TextAttributes.Bold
                                        else
                                            style.Attributes

                                    resolved
                                    |> Style.withAttributes attributes
                                    |> highlightForeground style focusedSelected (focusedSelected && reversed)
                                else
                                    resolved
                            | _ when focusedSelected && (style.Background <> Default || reversed) -> style
                            | _ when rowHovered && not focusedSelected -> style
                            | _ when theme.Accent.Foreground = Default -> style
                            | _ when focusedSelected ->
                                if tone = ListValueTone.Attention then
                                    { (resolve inherited theme.Attention) with
                                        Attributes = TextAttributes.Bold
                                    }
                                elif theme.SecondaryAccent.Foreground <> Default then
                                    { (resolve inherited theme.SecondaryAccent) with
                                        Attributes = TextAttributes.Bold
                                    }
                                else
                                    style
                            | ListValueTone.Attention -> resolve inherited theme.Attention
                            | ListValueTone.Muted -> resolve inherited theme.Muted
                            | ListValueTone.SecondaryAccent when theme.SecondaryAccent.Foreground <> Default ->
                                resolve inherited theme.SecondaryAccent
                            | _ -> resolve inherited theme.Accent

                        let x1 = painter.Write(2, y, leftPart, style)
                        painter.Write(x1, y, valPart, valStyle) |> ignore
                    | _ ->
                        let ranges =
                            ranges
                            |> List.map (fun (start, length, range) ->
                                let cellStyle =
                                    match range with
                                    | ListRangeStyle.Styled segment ->
                                        let resolved = resolve style segment

                                        if (selected || rowHovered) && (reversed || segment.Background = Default) then
                                            { (highlightForeground style focusedSelected reversed resolved) with
                                                Attributes = segment.Attributes
                                            }
                                        else
                                            resolved
                                    | ListRangeStyle.BackdropForeground color -> Style.foreground color

                                start, length, cellStyle)

                        let finish = painter.Write(2, y, itemText, style, ranges = ranges)

                        if fillRow && not ranges.IsEmpty && finish < painter.Width then
                            painter.Fill(finish, y, painter.Width - finish, 1, style)

            ValueNone
        | Edit(spec, masked) ->
            let editor = spec.Editor
            let text = editor.Text
            let promptWidth = TextWidth.measure spec.Prompt
            let columns = max 1 (painter.Width - promptWidth)
            let geometry = EditorLayout.geometryFor text columns spec.Wrap masked
            let rows = geometry.Rows
            let height = max 1 painter.Height
            let cursorRow = EditorLayout.rowOf rows editor.Cursor
            let cursorColumn = EditorLayout.columnAt geometry cursorRow editor.Cursor text
            let top = state.Scrolls |> Map.tryFind element.Key |> Option.defaultValue 0
            let left = state.Horizontal |> Map.tryFind element.Key |> Option.defaultValue 0

            let textStyle = resolve inherited theme.Text

            painter.FillEditor textStyle

            painter.Write(0, 0, spec.Prompt, resolve inherited spec.PromptStyle, noSelect = true)
            |> ignore

            let struct (selectionStart, selectionEnd) = editor.Selection
            let selectedStyle = resolve inherited theme.Selected

            for y = 0 to height - 1 do
                let index = top + y

                if index < rows.Length then
                    let row = rows[index]
                    let struct (positionStart, cells) = EditorLayout.visibleStart geometry index left
                    let mutable x = promptWidth + cells - left
                    let mutable position = positionStart
                    let mutable last = -1

                    while position < row.Finish && x < promptWidth do
                        let length =
                            Globalization.StringInfo.GetNextTextElementLength(
                                text.AsSpan(position, row.Finish - position)
                            )

                        x <-
                            x
                            + (if masked then
                                   1
                               else
                                   max 1 (TextWidth.cluster text position length))

                        position <- position + length

                    let writeSegment start finish style =
                        if start < finish && x < painter.Width then
                            let finish =
                                if masked then
                                    let mutable count = 0
                                    let mutable offset = start

                                    while offset < finish && count < painter.Width - x do
                                        offset <-
                                            offset
                                            + Globalization.StringInfo.GetNextTextElementLength(
                                                text.AsSpan(offset, finish - offset)
                                            )

                                        count <- count + 1

                                    painter.Write(x, y, String('•', count), style, noSelect = true)
                                else
                                    painter.Write(x, y, text, start, finish, style)

                            if finish <= painter.Width && finish > x then
                                last <- finish - 1

                            x <- finish

                    if
                        selectionStart < selectionEnd
                        && selectionStart < row.Finish
                        && selectionEnd > position
                    then
                        let first = max position selectionStart
                        let lastSelected = min row.Finish selectionEnd
                        writeSegment position first textStyle
                        writeSegment first lastSelected selectedStyle
                        writeSegment lastSelected row.Finish textStyle
                    else
                        writeSegment position row.Finish textStyle

                    if
                        not masked
                        && last >= 0
                        && index + 1 < rows.Length
                        && rows[index + 1].Start = row.Finish
                        && rows[index + 1].Finish > row.Finish
                    then
                        painter.MarkSoftWrap(last, y, 0, indent = promptWidth)
                    elif
                        not masked
                        && row.Start = row.Finish
                        && (index = 0 || rows[index - 1].Finish < row.Start)
                    then
                        painter.MarkBlankLine y

            if
                (not isFocused || spec.ShowPlaceholderWhenFocused)
                && text = ""
                && spec.Placeholder <> ""
                && columns > 1
            then
                let struct (finish, _) = fittingPrefix spec.Placeholder columns
                let hint = spec.Placeholder.Substring(0, finish)

                painter.Write(promptWidth, 0, hint, resolve inherited theme.Placeholder, noSelect = true)
                |> ignore

            if masked then
                painter.MarkNoSelect()

            if isFocused && cursorRow >= top && cursorRow < top + height then
                let x = arranged.Bounds.X + promptWidth + cursorColumn - left
                let y = arranged.Bounds.Y + cursorRow - top

                if
                    arranged.Clip.Contains(x, y)
                    || (x = arranged.Clip.Right && arranged.Clip.Contains(x - 1, y))
                then
                    ValueSome(struct (min x (buffer.Width - 1), y))
                else
                    ValueNone
            else
                ValueNone
        | Canvas spec ->
            spec.Draw(Painter(buffer, arranged.Bounds, arranged.Clip, ?hover = ValueOption.toOption hover))

            if element.NoSelect then
                painter.MarkNoSelect()

            ValueNone
        | Layers layers ->
            List.zip layers arranged.Children
            |> List.fold
                (fun cursor (layer, child) ->
                    if layer.Modal && not buffer.HasBackdrop then
                        buffer.Dim(theme.Scrim, 0.52)

                    let position = draw theme state focused focusWithin hover inherited buffer child

                    match layer.Kind with
                    | LayerKind.Backdrop -> buffer.CaptureBackdrop()
                    | _ -> ()

                    match position with
                    | ValueSome _ -> position
                    | ValueNone -> cursor)
                ValueNone
        | Stack _
        | Flow _
        | Padded _
        | Scroll _
        | Placed _ -> children inherited
