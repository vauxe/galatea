namespace Galatea.Terminal

open System

/// One terminal cell. `Width` is 1 or 2 for a cell that starts a character;
/// 0 marks the right half of the wide character to its left, whose `Text` is
/// empty. `Text` never contains a control character.
[<Struct>]
type Cell =
    { Text: string
      Width: int
      Style: Style }

module Cell =
    let blank =
        { Text = " "
          Width = 1
          Style = Style.Default }

    let space style =
        { Text = " "; Width = 1; Style = style }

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

/// A grid of cells for one frame, indexed by column and row from the top left.
/// Writes outside the grid are ignored. A wide character is never split: a
/// write that would leave half of one replaces the remaining half with a space.
type CellBuffer(width: int, height: int) =
    do
        if width < 0 || height < 0 then
            invalidArg "width" "Buffer dimensions cannot be negative."

    let cells = Array.create (width * height) Cell.blank

    let index x y = y * width + x

    let inside x y =
        x >= 0 && y >= 0 && x < width && y < height

    /// Replace the other half of any wide character overlapping (x, y).
    let release x y =
        let current = cells[index x y]

        if current.Width = 0 && x > 0 then
            cells[index (x - 1) y] <- Cell.space cells[index (x - 1) y].Style
        elif current.Width = 2 && x + 1 < width then
            cells[index (x + 1) y] <- Cell.space current.Style

    let place x y (cell: Cell) =
        if inside x y then
            release x y

            if cell.Width = 2 then
                if x + 1 < width then
                    release (x + 1) y
                    cells[index x y] <- cell

                    cells[index (x + 1) y] <-
                        { Text = ""
                          Width = 0
                          Style = cell.Style }
                else
                    cells[index x y] <- Cell.space cell.Style
            else
                cells[index x y] <- cell

    member _.Width = width
    member _.Height = height

    member _.Item
        with get (x, y) =
            if inside x y then
                cells[index x y]
            else
                raise (ArgumentOutOfRangeException(nameof x, $"Cell (%d{x}, %d{y}) is outside %d{width}x%d{height}."))

    member _.Clear() = Array.Fill(cells, Cell.blank)

    /// Place a validated glyph without repeating Unicode segmentation.
    member _.WriteGlyph(x, y, glyph: PreparedGlyph, style: Style) =
        if x < 0 && x + glyph.Width > 0 then
            place 0 y (Cell.space style)
        else
            place
                x
                y
                { Text = glyph.Text
                  Width = glyph.Width
                  Style = style }

    /// Fill a rectangle with spaces in `style`, typically to paint a surface.
    member _.Fill(x, y, columns, rows, style: Style) =
        for row = max 0 y to min height (y + rows) - 1 do
            for column = max 0 x to min width (x + columns) - 1 do
                place column row (Cell.space style)

    /// Dim all buffer cells toward `tint` when true-color backgrounds exist, or
    /// mark palette/default cells with `TextAttributes.Dim` for backdrop scrims.
    member _.Dim(tint: Color, amount: float) =
        let factor = max 0. (min 1. amount)

        let dimRgb color =
            match color, tint with
            | Rgb(r1, g1, b1), Rgb(r2, g2, b2) ->
                let mix x y =
                    byte (Math.Round(float x * (1. - factor) + float y * factor))

                ValueSome(Rgb(mix r1 r2, mix g1 g2, mix b1 b2))
            | _ -> ValueNone

        for i = 0 to cells.Length - 1 do
            let cell = cells[i]
            let style = cell.Style

            let fg, attrs =
                match dimRgb style.Foreground with
                | ValueSome color -> color, style.Attributes &&& ~~~TextAttributes.Bold
                | ValueNone -> style.Foreground, (style.Attributes &&& ~~~TextAttributes.Bold) ||| TextAttributes.Dim

            let bg =
                match dimRgb style.Background with
                | ValueSome color -> color
                | ValueNone -> style.Background

            let ul =
                match dimRgb style.UnderlineColor with
                | ValueSome color -> color
                | ValueNone -> style.UnderlineColor

            cells[i] <-
                { cell with
                    Style =
                        { style with
                            Foreground = fg
                            Background = bg
                            UnderlineColor = ul
                            Attributes = attrs } }

    /// Write text on one row starting at column `x`, drawing only columns from
    /// `left` (default 0) up to `right` (default: the buffer width). Clipping on
    /// the left supports horizontal scrolling. Returns the column after the
    /// text, counting clipped columns, so consecutive writes can continue from it.
    member _.Write(x, y, text: string, style: Style, ?right, ?left) =
        let right = min width (defaultArg right width)
        let left = max 0 (defaultArg left 0)
        let mutable column = x
        let mutable stopped = false

        for struct (start, length) in TextWidth.clusters text do
            if not stopped then
                let columns = TextWidth.cluster text start length

                if columns > 0 then
                    if column >= right then
                        stopped <- true
                    elif column < left then
                        // A wide character straddling the left edge shows its visible half as a space.
                        if column + columns > left then
                            place left y (Cell.space style)

                        column <- column + columns
                    elif column + columns > right then
                        for rest = column to right - 1 do
                            place rest y (Cell.space style)

                        column <- right
                        stopped <- true
                    else
                        place
                            column
                            y
                            { Text = TextWidth.display text start length
                              Width = columns
                              Style = style }

                        column <- column + columns

        column

    /// The visible text of one row, for tests and diagnostics.
    member _.RowText(y) =
        String.Join("", Array.init width (fun x -> cells[index x y].Text))
