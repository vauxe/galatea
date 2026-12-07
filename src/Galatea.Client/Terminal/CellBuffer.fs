namespace Galatea.Terminal

open System
open System.Buffers
open System.Globalization

/// One terminal cell. `Width` is 1 or 2 for a cell that starts a character;
/// 0 marks the right half of the wide character to its left, whose `Text` is
/// empty. `Text` never contains a control character.
[<Struct>]
type Cell =
    {
        Text: string
        Width: int
        Style: Style
        NoSelect: bool
        BlankLine: bool
        SoftWrap: struct (int * int) voption
    }

    member this.SoftWrapped = this.SoftWrap.IsSome

    member internal this.SameOutput(other: Cell) =
        this.Width = other.Width && this.Text = other.Text && this.Style = other.Style

module Cell =
    let blank =
        {
            Text = " "
            Width = 1
            Style = Style.Default
            NoSelect = false
            BlankLine = false
            SoftWrap = ValueNone
        }

    let space style = { blank with Style = style }

/// One validated, displayable grapheme. Reuse it when drawing repeated glyphs.
type PreparedGlyph private (text: string, width: int) =
    member _.Text = text
    member _.Width = width

    static member Create(text: string) =
        ArgumentNullException.ThrowIfNull text
        let clusters = TextWidth.clusters text |> Seq.toArray

        if clusters.Length <> 1 then
            invalidArg "text" "A prepared glyph requires exactly one grapheme."

        let struct (start, length) = clusters[0]
        let width = TextWidth.cluster text start length

        if width < 1 || width > 2 then
            invalidArg "text" "A prepared glyph must occupy one or two columns."

        PreparedGlyph(TextWidth.display text start length, width)

[<RequireQualifiedAccess; Struct>]
type GraphicsFormat =
    | KittyPng
    | SixelDcs

/// Optional pixel graphics placement anchored to an unclipped cell rectangle.
[<Struct>]
type GraphicsPlacement<'Payload> =
    {
        Id: int
        Format: GraphicsFormat
        Column: int
        Row: int
        Columns: int
        Rows: int
        Payload: 'Payload
    }

    member internal this.MapPayload(map) =
        {
            Id = this.Id
            Format = this.Format
            Column = this.Column
            Row = this.Row
            Columns = this.Columns
            Rows = this.Rows
            Payload = map this.Payload
        }

type GraphicsPlacement = GraphicsPlacement<string>

/// Snapshots own their validated worker bytes. The public text API also accepts arbitrary UTF-16.
[<CustomEquality; NoComparison>]
type internal GraphicsPayload =
    | Ascii of byte array
    | OtherText of string

    static member FromText(text: string) =
        if
            not (obj.ReferenceEquals(text, (null: objnull)))
            && Text.Ascii.IsValid(text.AsSpan())
        then
            Ascii(Text.Encoding.ASCII.GetBytes text)
        else
            OtherText text

    member this.IsEmpty =
        match this with
        | Ascii bytes -> bytes.Length = 0
        | OtherText text -> String.IsNullOrEmpty text

    override this.ToString() =
        match this with
        | Ascii bytes -> Text.Encoding.ASCII.GetString bytes
        | OtherText text -> text

    override this.Equals(other) =
        match other with
        | :? GraphicsPayload as payload ->
            obj.ReferenceEquals(this, payload)
            || (match this, payload with
                | Ascii a, Ascii b -> a.AsSpan().SequenceEqual b
                | OtherText a, OtherText b -> a = b
                | _ -> false)
        | _ -> false

    override this.GetHashCode() =
        match this with
        | Ascii bytes ->
            let mutable hash = HashCode()
            hash.AddBytes(bytes)
            hash.ToHashCode()
        | OtherText text -> hash text

[<Struct>]
type GraphicsScrim =
    {
        Column: int
        Row: int
        Columns: int
        Rows: int
        Tint: struct (byte * byte * byte)
        Amount: float
    }

/// A grid of cells for one frame, indexed by column and row from the top left.
/// Writes outside the grid are ignored. A wide character is never split: a
/// write that would leave half of one replaces the remaining half with a space.
type CellBuffer(initialWidth: int, initialHeight: int) =
    do
        if initialWidth < 0 || initialHeight < 0 then
            invalidArg "width" "Buffer dimensions cannot be negative."

    let mutable width = initialWidth
    let mutable height = initialHeight
    let mutable cells = Array.create (width * height) Cell.blank
    let scrims = ResizeArray<GraphicsScrim>()
    let mutable backdrop: Cell array = Array.empty
    let mutable hasBackdrop = false
    // Text writes keep an inherited background's scrim, while replacing foreground and underline.
    let mutable cellScrims: struct (float * float * Style) array = Array.empty
    let mutable backdropScrims: struct (float * float * Style) array = Array.empty
    let mutable hasScrim = false
    let mutable graphics: GraphicsPlacement<GraphicsPayload> voption = ValueNone

    let index x y = y * width + x

    let coveredByGraphics x y =
        match graphics with
        | ValueSome placement ->
            x >= placement.Column
            && x < placement.Column + placement.Columns
            && y >= placement.Row
            && y < placement.Row + placement.Rows
        | ValueNone -> false

    let scrimBackground x y =
        let mutable background = Default
        let mutable amount = 0.
        let mutable i = 0

        while i < scrims.Count do
            let scrim = scrims[i]

            if
                scrim.Amount > amount
                && x >= scrim.Column
                && x < scrim.Column + scrim.Columns
                && y >= scrim.Row
                && y < scrim.Row + scrim.Rows
            then
                let struct (r, g, b) = scrim.Tint
                background <- Rgb(r, g, b)
                amount <- scrim.Amount

            i <- i + 1

        background

    let erase (cell: Cell) =
        { Cell.space cell.Style with
            NoSelect = cell.NoSelect
        }

    /// Replace the other half of any wide character overlapping (x, y).
    let releaseAt idx x =
        let current = cells[idx]

        if current.Width = 0 && x > 0 then
            cells[idx - 1] <- erase cells[idx - 1]
        elif current.Width = 2 && x + 1 < width then
            cells[idx + 1] <- erase current

            if hasScrim then
                cellScrims[idx + 1] <- cellScrims[idx]

    let place x y (cell: Cell) =
        if uint x < uint width && uint y < uint height then
            let idx = y * width + x
            let current = cells[idx]

            let background =
                match cell.Style.Background, current.Style.Background with
                | Default, (Rgb _ as background) -> background
                | Default, Default when cell.Text <> " " && coveredByGraphics x y -> scrimBackground x y
                | background, _ -> background

            if current.Width <> 1 then
                releaseAt idx x

            if hasScrim then
                let struct (_, amount, original) = cellScrims[idx]

                cellScrims[idx] <-
                    if cell.Style.Background = Default && current.Style.Background = background then
                        struct (0., amount, original)
                    else
                        Unchecked.defaultof<_>

            let cell =
                { cell with
                    Style = Style.withBackground background cell.Style
                }

            if cell.Width = 2 then
                if x + 1 < width then
                    let nextIdx = idx + 1

                    if cells[nextIdx].Width <> 1 then
                        releaseAt nextIdx (x + 1)

                    cells[idx] <- cell

                    if hasScrim then
                        cellScrims[nextIdx] <- cellScrims[idx]

                    cells[nextIdx] <-
                        { cell with
                            Text = ""
                            Width = 0
                            SoftWrap = ValueNone
                        }
                else
                    cells[idx] <- erase cell
            else
                cells[idx] <- cell

    member internal _.Reset(columns, rows) =
        width <- columns
        height <- rows

        if cells.Length = columns * rows then
            Array.Fill(cells, Cell.blank)
        else
            cells <- Array.create (columns * rows) Cell.blank
            backdrop <- Array.empty

        if hasBackdrop then
            Array.Clear backdrop

        hasBackdrop <- false
        hasScrim <- false
        scrims.Clear()
        graphics <- ValueNone

    member internal _.HasBackdrop = hasBackdrop

    member internal _.CaptureBackdrop() =
        if backdrop.Length <> cells.Length then
            backdrop <- Array.zeroCreate cells.Length

        Array.Copy(cells, backdrop, cells.Length)

        if hasScrim then
            if backdropScrims.Length <> cells.Length then
                backdropScrims <- Array.zeroCreate cells.Length

            Array.Copy(cellScrims, backdropScrims, cells.Length)

        hasBackdrop <- true

    member internal _.PlaceCell(x, y, cell) = place x y cell

    member internal _.GraphicsScrims = List.ofSeq scrims

    member _.Width = width
    member _.Height = height
    member internal _.RawCells = cells

    member _.Graphics
        with get () = graphics |> ValueOption.map (fun placement -> placement.MapPayload(string))
        and set (value: GraphicsPlacement voption) =
            graphics <-
                value
                |> ValueOption.map (fun placement -> placement.MapPayload(GraphicsPayload.FromText))

    member internal _.HasGraphics = graphics.IsSome

    member internal _.Raster
        with get () = graphics
        and set value = graphics <- value

    member _.Item
        with get (x, y) =
            if uint x < uint width && uint y < uint height then
                cells[y * width + x]
            else
                raise (ArgumentOutOfRangeException(nameof x, $"Cell (%d{x}, %d{y}) is outside %d{width}x%d{height}."))

    /// Place a validated glyph without repeating Unicode segmentation.
    member _.WriteGlyph(x, y, glyph: PreparedGlyph, style: Style) =
        if x < 0 && x + glyph.Width > 0 then
            place 0 y (Cell.space style)
        else
            place
                x
                y
                { Cell.space style with
                    Text = glyph.Text
                    Width = glyph.Width
                }

    /// Fill a rectangle with spaces in `style`, typically to paint a surface.
    member private _.FillArea(x, y, columns, rows, style: Style, backgroundOnly) =
        let x0 = max 0 x
        let x1 = min width (x + columns) - 1
        let y0 = max 0 y
        let y1 = min height (y + rows) - 1

        if x0 <= x1 && y0 <= y1 then
            let spaceCell =
                { Cell.space style with
                    NoSelect = backgroundOnly
                }

            for row = y0 to y1 do
                let rowBase = row * width
                let leftIdx = rowBase + x0

                if cells[leftIdx].Width = 0 && x0 > 0 then
                    cells[leftIdx - 1] <- erase cells[leftIdx - 1]

                let rightIdx = rowBase + x1

                if cells[rightIdx].Width = 2 && x1 + 1 < width then
                    releaseAt rightIdx x1

                let length = x1 - x0 + 1

                if
                    hasBackdrop
                    && style.Background = Default
                    && not (style.Attributes.HasFlag TextAttributes.Reverse)
                then
                    if backgroundOnly then
                        for i = leftIdx to rightIdx do
                            let background =
                                match backdrop[i].Style.Background with
                                | Default when coveredByGraphics (i - rowBase) row -> scrimBackground (i - rowBase) row
                                | color -> color

                            cells[i] <-
                                { spaceCell with
                                    Style = Style.withBackground background style
                                }

                            if hasScrim then
                                let struct (_, amount, original) = backdropScrims[i]
                                cellScrims[i] <- struct (0., amount, original)
                    else
                        Array.Copy(backdrop, leftIdx, cells, leftIdx, length)

                        if hasScrim then
                            Array.Copy(backdropScrims, leftIdx, cellScrims, leftIdx, length)

                        if cells[leftIdx].Width = 0 then
                            cells[leftIdx] <- erase cells[leftIdx]

                        if cells[rightIdx].Width = 2 then
                            cells[rightIdx] <- erase cells[rightIdx]
                else
                    Array.Fill(cells, spaceCell, leftIdx, length)

                    if hasScrim then
                        Array.Clear(cellScrims, leftIdx, length)

    member this.Fill(x, y, columns, rows, style) =
        this.FillArea(x, y, columns, rows, style, false)

    member internal this.FillEditor(x, y, columns, rows, style) =
        this.FillArea(
            x,
            y,
            columns,
            rows,
            { style with
                Attributes = TextAttributes.None
            },
            true
        )

    /// Dim a clipped rectangle without changing its graphics placement.
    member _.DimRect(x, y, columns, rows, tint: Color, amount: float) =
        let factor = Math.Clamp(amount, 0., 1.)
        let x0, x1 = max 0 x, min width (x + columns) - 1
        let y0, y1 = max 0 y, min height (y + rows) - 1

        let dimColor color =
            match color, tint with
            | Rgb(r1, g1, b1), Rgb(r2, g2, b2) ->
                let mix x y =
                    byte (Math.Round(float x * (1. - factor) + float y * factor))

                Rgb(mix r1 r2, mix g1 g2, mix b1 b2)
            | _ -> color

        let dimCell column row i (target: Cell array) (applied: struct (float * float * Style) array) =
            let cell = target[i]

            if not (cell.SameOutput(Cell.blank) && coveredByGraphics column row) then
                let style = cell.Style
                let struct (fgAmount, bgAmount, basis) = applied[i]

                if factor > fgAmount || factor > bgAmount then
                    let foreground, underline =
                        if fgAmount = 0. then
                            style.Foreground, style.UnderlineColor
                        else
                            basis.Foreground, basis.UnderlineColor

                    let background = if bgAmount = 0. then style.Background else basis.Background
                    let originalAttrs = if fgAmount = 0. then style.Attributes else basis.Attributes
                    let attrs = originalAttrs &&& ~~~TextAttributes.Bold

                    let attrs =
                        match style.Foreground, tint with
                        | Rgb _, Rgb _ -> attrs
                        | _ -> attrs ||| TextAttributes.Dim

                    applied[i] <-
                        struct (max fgAmount factor,
                                max bgAmount factor,
                                { style with
                                    Foreground = foreground
                                    Background = background
                                    UnderlineColor = underline
                                    Attributes = originalAttrs
                                })

                    target[i] <-
                        { cell with
                            Style =
                                { style with
                                    Foreground =
                                        if factor > fgAmount then
                                            dimColor foreground
                                        else
                                            style.Foreground
                                    Background =
                                        if factor > bgAmount then
                                            dimColor background
                                        else
                                            style.Background
                                    UnderlineColor =
                                        if factor > fgAmount then
                                            dimColor underline
                                        else
                                            style.UnderlineColor
                                    Attributes = if factor > fgAmount then attrs else style.Attributes
                                }
                        }

        if factor > 0. && x0 <= x1 && y0 <= y1 then
            if not hasScrim then
                if cellScrims.Length <> cells.Length then
                    cellScrims <- Array.zeroCreate cells.Length
                else
                    Array.Clear cellScrims

                if hasBackdrop then
                    if backdropScrims.Length <> cells.Length then
                        backdropScrims <- Array.zeroCreate cells.Length
                    else
                        Array.Clear backdropScrims

                hasScrim <- true

            match tint with
            | Rgb(r, g, b) when hasBackdrop || graphics.IsSome ->
                scrims.Add
                    {
                        Column = x0
                        Row = y0
                        Columns = x1 - x0 + 1
                        Rows = y1 - y0 + 1
                        Tint = struct (r, g, b)
                        Amount = factor
                    }
            | _ -> ()

            for row = y0 to y1 do
                for column = x0 to x1 do
                    let i = index column row

                    dimCell column row i cells cellScrims

                    if hasBackdrop then
                        dimCell column row i backdrop backdropScrims

    /// A conventional modal scrim discards hardware graphics.
    member this.Dim(tint: Color, amount: float) =
        graphics <- ValueNone
        this.DimRect(0, 0, width, height, tint, amount)

    member internal _.WriteRange
        (x, y, text: string, first, finish, style: Style, right, left, noSelect, ranges: (int * int * Style) list)
        =
        let mutable remaining = ranges
        let right = min width right
        let left = max 0 left
        let mutable column = x
        let mutable start = first

        while start < finish && column < right do
            let length = StringInfo.GetNextTextElementLength(text.AsSpan(start, finish - start))
            let columns = TextWidth.cluster text start length
            let offsetInRange = start - first

            while not remaining.IsEmpty
                  && (let offset, count, _ = remaining.Head in offset + count <= offsetInRange) do
                remaining <- remaining.Tail

            let style =
                match remaining with
                | (offset, _, highlight) :: _ when offset < offsetInRange + length ->
                    { highlight with
                        Attributes = highlight.Attributes ||| style.Attributes
                    }
                | _ -> style

            if columns > 0 then
                if column < left then
                    // A wide character straddling the left edge shows its visible half as a space.
                    if column + columns > left then
                        place left y (Cell.space style)

                    column <- column + columns
                elif column + columns > right then
                    for rest = column to right - 1 do
                        place rest y (Cell.space style)

                    column <- right
                else
                    place
                        column
                        y
                        { Cell.space style with
                            Text = TextWidth.display text start length
                            Width = columns
                            NoSelect = noSelect
                        }

                    column <- column + columns

            start <- start + length

        column

    /// Write text on one row starting at column `x`, drawing only columns from
    /// `left` (default 0) up to `right` (default: the buffer width). Clipping on
    /// the left supports horizontal scrolling. Returns the column after the
    /// text, counting clipped columns, so consecutive writes can continue from it.
    member this.Write(x, y, text: string, style: Style, ?right, ?left, ?noSelect, ?ranges: (int * int * Style) list) =
        this.WriteRange(
            x,
            y,
            text,
            0,
            text.Length,
            style,
            defaultArg right width,
            defaultArg left 0,
            defaultArg noSelect false,
            defaultArg ranges []
        )

    /// The visible text of one row, for tests and diagnostics.
    member _.RowText(y) =
        String.Join("", Array.init width (fun x -> cells[index x y].Text))

    member internal _.MarkNoSelect(x, y, columns, rows) =
        for row = y to y + rows - 1 do
            let first = index x row
            let last = first + columns - 1

            if first <= last then
                let first = if cells[first].Width = 0 then first - 1 else first
                let last = if cells[last].Width = 2 then last + 1 else last

                for i = first to last do
                    cells[i] <- { cells[i] with NoSelect = true }

    member internal _.MarkBlankLine(x, y) =
        let i = index x y
        cells[i] <- { cells[i] with BlankLine = true }

    member internal _.MarkSoftWrap(x, y, indent, spaces) =
        let i = index x y
        let i = if cells[i].Width = 0 then i - 1 else i

        cells[i] <-
            { cells[i] with
                SoftWrap = ValueSome(struct (indent, spaces))
            }

[<Struct>]
type private SelectableCell =
    {
        Text: string
        Width: int
        NoSelect: bool
        BlankLine: bool
        SoftWrap: struct (int * int) voption
    }

module internal CellSelection =
    let private tokenPunctuation = SearchValues.Create("_/\\.:@%~+-?&=#".AsSpan())

    let private project (cell: Cell) =
        {
            Text = cell.Text
            Width = cell.Width
            NoSelect = cell.NoSelect
            BlankLine = cell.BlankLine
            SoftWrap = cell.SoftWrap
        }

    type Snapshot internal (buffer: CellBuffer) =
        let width, height = buffer.Width, buffer.Height
        let cells = Array.map project buffer.RawCells

        let leading i = if cells[i].Width = 0 then i - 1 else i

        let offset (struct (x, y)) =
            Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1) |> leading

        member private _.Range(anchor, endpoint) =
            let a, b = offset anchor, offset endpoint
            let last = max a b
            struct (min a b, last + cells[last].Width - 1)

        member this.Matches(buffer: CellBuffer, anchor, endpoint) =
            if cells.Length = 0 || width <> buffer.Width || height <> buffer.Height then
                false
            else
                let struct (first, last) = this.Range(anchor, endpoint)
                let actual = buffer.RawCells
                let mutable i = first

                let matches i =
                    let before, after = cells[i], actual[i]

                    before.NoSelect = after.NoSelect
                    && before.BlankLine = after.BlankLine
                    && (before.NoSelect
                        || (before.Text = after.Text
                            && before.Width = after.Width
                            && before.SoftWrap = after.SoftWrap))

                while i <= last && matches i do
                    i <- i + 1

                i > last

        member private this.IterRows(anchor, endpoint, visit) =
            let struct (first, last) = this.Range(anchor, endpoint)
            let firstRow = first / width

            let isTrailingPadding i =
                let cell = cells[i]
                cell.NoSelect || cell.Width = 0 || (cell.Text = " " && cell.SoftWrap.IsNone)

            let mutable precedingWrap =
                if firstRow = 0 then
                    ValueNone
                else
                    let previousStart = (firstRow - 1) * width
                    let mutable tail = previousStart + width - 1

                    while tail >= previousStart && isTrailingPadding tail do
                        tail <- tail - 1

                    if tail >= previousStart then
                        cells[tail].SoftWrap
                    else
                        ValueNone

            for row = firstRow to last / width do
                let rowStart = row * width
                let final = min last (rowStart + width - 1)
                let start = max first rowStart

                let start =
                    match precedingWrap with
                    | ValueSome(struct (indent, _)) when start < rowStart + indent ->
                        let marginEnd = rowStart + indent
                        let mutable i = start

                        while i < marginEnd
                              && (cells[i].NoSelect || cells[i].Width = 0 || cells[i].Text = " ") do
                            i <- i + 1

                        if i = marginEnd then min (final + 1) marginEnd else start
                    | _ -> start

                let mutable finalText = final
                let mutable hasDecoration = false
                let mutable explicitBlank = false

                // The wrap marker also identifies the last source cell before padding.
                while finalText >= start && isTrailingPadding finalText do
                    hasDecoration <- hasDecoration || cells[finalText].NoSelect
                    explicitBlank <- explicitBlank || cells[finalText].BlankLine
                    finalText <- finalText - 1

                if finalText >= start || explicitBlank || not hasDecoration then
                    visit start finalText precedingWrap

                    precedingWrap <-
                        if finalText >= start then
                            cells[finalText].SoftWrap
                        else
                            ValueNone

        member this.Extract(anchor, endpoint) =
            if cells.Length = 0 then
                None
            else
                let result = Text.StringBuilder()
                let mutable haveRow = false

                this.IterRows(
                    anchor,
                    endpoint,
                    fun start finalText precedingWrap ->
                        if haveRow then
                            match precedingWrap with
                            | ValueSome(struct (_, spaces)) -> result.Append(' ', spaces) |> ignore
                            | ValueNone -> result.Append('\n') |> ignore

                        for i = start to finalText do
                            let cell = cells[i]

                            if not cell.NoSelect && cell.Width > 0 then
                                result.Append(cell.Text) |> ignore

                        haveRow <- true
                )

                let text = result.ToString()
                if String.IsNullOrWhiteSpace text then None else Some text

        member this.Highlight(buffer: CellBuffer, anchor, endpoint, selectionStyle: Style -> Style) =
            if this.Matches(buffer, anchor, endpoint) then
                let target = buffer.RawCells

                this.IterRows(
                    anchor,
                    endpoint,
                    fun start finalText _ ->
                        if finalText >= start then
                            let rowEnd = (finalText / width + 1) * width - 1
                            let highlightEnd = min rowEnd (finalText + max 1 cells[finalText].Width - 1)

                            for i = start to highlightEnd do
                                if not cells[i].NoSelect then
                                    let cell = target[i]

                                    target[i] <-
                                        { cell with
                                            Style = selectionStyle cell.Style
                                        }
                )

        member _.WordAt(struct (x, y) as position) =
            if uint x >= uint width || uint y >= uint height then
                None
            else
                let i = offset position
                let cell = cells[i]

                if cell.NoSelect || String.IsNullOrWhiteSpace cell.Text then
                    None
                else
                    let isWord index =
                        let cell = cells[index]

                        not cell.NoSelect
                        && cell.Width > 0
                        && (let c = cell.Text[0] in

                            (Char.IsAsciiLetterOrDigit c || tokenPunctuation.Contains c)
                            || (not (Char.IsAscii c) && cell.Width = 1 && Char.IsLetterOrDigit c))

                    let isPadding index =
                        let cell = cells[index]
                        cell.NoSelect || cell.Width = 0 || cell.Text = " "

                    let rec wordStart index =
                        let start = index / width * width
                        let mutable first = index

                        while first > start && isWord (leading (first - 1)) do
                            first <- leading (first - 1)

                        let previousRow = max 0 (start - width)
                        let mutable previous = start - 1

                        while previous >= previousRow && isPadding previous do
                            previous <- previous - 1

                        if
                            previous >= previousRow
                            && cells[previous].SoftWrap = ValueSome(struct (first - start, 0))
                            && isWord previous
                        then
                            wordStart previous
                        else
                            first

                    let rec wordEnd index =
                        let nextRow = (index / width + 1) * width
                        let mutable last = index

                        while last + cells[last].Width < nextRow && isWord (last + cells[last].Width) do
                            last <- last + cells[last].Width

                        match cells[last].SoftWrap with
                        | ValueSome(struct (indent, 0)) when
                            nextRow < cells.Length && indent < width && isWord (nextRow + indent)
                            ->
                            let mutable after = last + cells[last].Width

                            while after < nextRow && isPadding after do
                                after <- after + 1

                            if after = nextRow then wordEnd (nextRow + indent) else last
                        | _ -> last

                    let first, last = if isWord i then wordStart i, wordEnd i else i, i
                    Some(struct (first % width, first / width), struct (last % width, last / width))
