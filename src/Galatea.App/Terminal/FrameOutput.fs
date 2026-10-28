namespace Galatea.Terminal

open System
open System.Globalization
open System.Text

type ColorDepth =
    | TrueColor
    | Palette256
    | Palette16

/// Terminal features the writer may use, as established by capability probing.
type OutputOptions =
    {
        ColorDepth: ColorDepth
        /// Wrap each frame in DEC mode 2026 so the terminal shows it at once.
        SynchronizedOutput: bool
        /// Emit OSC 8 hyperlinks for cells with a `Link`.
        Hyperlinks: bool
        /// Emit underline styles and colors; otherwise draw a single underline.
        StyledUnderlines: bool
    }

    static member Conservative =
        { ColorDepth = Palette256
          SynchronizedOutput = false
          Hyperlinks = false
          StyledUnderlines = false }

/// A drawn frame: its cells and the terminal cursor, which is shown at the
/// given column and row or hidden when absent. Input methods draw their
/// composition at the visible cursor.
type Frame =
    { Cells: CellBuffer
      Cursor: struct (int * int) voption }

/// Palette reduction for terminals without 24-bit color.
module ColorPalette =
    // The xterm defaults: terminal themes vary, so these are only a reference
    // for choosing the nearest named color.
    let private named =
        [| struct (0, 0, 0)
           struct (205, 0, 0)
           struct (0, 205, 0)
           struct (205, 205, 0)
           struct (0, 0, 238)
           struct (205, 0, 205)
           struct (0, 205, 205)
           struct (229, 229, 229)
           struct (127, 127, 127)
           struct (255, 0, 0)
           struct (0, 255, 0)
           struct (255, 255, 0)
           struct (92, 92, 255)
           struct (255, 0, 255)
           struct (0, 255, 255)
           struct (255, 255, 255) |]

    let private cube = [| 0; 95; 135; 175; 215; 255 |]

    let private distance struct (r1: int, g1: int, b1: int) struct (r2: int, g2: int, b2: int) =
        let dr, dg, db = r1 - r2, g1 - g2, b1 - b2
        2 * dr * dr + 4 * dg * dg + 3 * db * db

    let private rgbValue (index: byte) =
        let index = int index

        if index < 16 then
            named[index]
        elif index < 232 then
            let value = index - 16
            struct (cube[value / 36], cube[value / 6 % 6], cube[value % 6])
        else
            let level = 8 + 10 * (index - 232)
            struct (level, level, level)

    /// The RGB value of a 256-color palette index.
    let rgbOfIndex index =
        let struct (r, g, b) = rgbValue index
        byte r, byte g, byte b

    let private nearestCube channel =
        let mutable best = 0
        let mutable difference = abs (cube[0] - channel)

        for index = 1 to cube.Length - 1 do
            let candidate = abs (cube[index] - channel)

            if candidate < difference then
                best <- index
                difference <- candidate

        best

    /// The nearest entry in the 6×6×6 cube or the gray ramp (16–255).
    let to256 (red: byte, green: byte, blue: byte) =
        let rgb = struct (int red, int green, int blue)
        let r, g, b = nearestCube (int red), nearestCube (int green), nearestCube (int blue)
        let cubeIndex = 16 + 36 * r + 6 * g + b
        let average = (int red + int green + int blue) / 3
        let grayIndex = 232 + (max 0 (min 23 ((average - 8 + 5) / 10)))

        if distance rgb (rgbValue (byte grayIndex)) < distance rgb (rgbValue (byte cubeIndex)) then
            byte grayIndex
        else
            byte cubeIndex

    /// The nearest named color (0–15).
    let to16 (red: byte, green: byte, blue: byte) =
        let rgb = struct (int red, int green, int blue)

        let mutable best = 0
        let mutable difference = distance rgb named[0]

        for index = 1 to named.Length - 1 do
            let candidate = distance rgb named[index]

            if candidate < difference then
                best <- index
                difference <- candidate

        byte best

/// Writes frames as terminal output, sending only the cells that changed.
module FrameOutput =
    let private escape = "\u001b"

    // Color channels and common cursor coordinates recur in every frame.
    let private numbers =
        Array.init 256 (fun value -> value.ToString(CultureInfo.InvariantCulture))

    let private invariant (value: int) =
        if uint value < uint numbers.Length then
            numbers[value]
        else
            value.ToString(CultureInfo.InvariantCulture)

    /// Reject hyperlink targets that could end or extend the OSC sequence.
    let private safeLink (target: string) =
        target.Length > 0
        && target.Length <= 2048
        && target
           |> Seq.forall (fun c -> c >= ' ' && c <> '\u007f' && (c < '\u0080' || c > '\u009f'))

    let private reduce depth color =
        match depth, color with
        | _, Default -> Default
        | TrueColor, _ -> color
        | Palette256, Rgb(r, g, b) -> Indexed(ColorPalette.to256 (r, g, b))
        | Palette256, Indexed _ -> color
        | Palette16, Rgb(r, g, b) -> Indexed(ColorPalette.to16 (r, g, b))
        | Palette16, Indexed index when index < 16uy -> color
        | Palette16, Indexed index -> Indexed(ColorPalette.to16 (ColorPalette.rgbOfIndex index))

    let private appendColor (builder: StringBuilder) ground color =
        match color with
        | Default -> ()
        | Indexed index when index < 8uy && ground <> 58 ->
            builder.Append(';').Append(invariant ((if ground = 38 then 30 else 40) + int index))
            |> ignore
        | Indexed index when index < 16uy && ground <> 58 ->
            builder.Append(';').Append(invariant ((if ground = 38 then 90 else 100) + int index - 8))
            |> ignore
        | Indexed index ->
            builder.Append(';').Append(invariant ground).Append(";5;").Append(invariant (int index))
            |> ignore
        | Rgb(r, g, b) ->
            builder
                .Append(';')
                .Append(invariant ground)
                .Append(";2;")
                .Append(invariant (int r))
                .Append(';')
                .Append(invariant (int g))
                .Append(';')
                .Append(invariant (int b))
            |> ignore

    /// A complete SGR sequence: reset, then every attribute of the style.
    let private appendStyle options (builder: StringBuilder) (style: Style) =
        let has flag = style.Attributes.HasFlag flag
        builder.Append(escape).Append("[0") |> ignore

        if has TextAttributes.Bold then
            builder.Append(";1") |> ignore

        if has TextAttributes.Dim then
            builder.Append(";2") |> ignore

        if has TextAttributes.Italic then
            builder.Append(";3") |> ignore

        if has TextAttributes.Underline then
            if options.StyledUnderlines && style.Underline <> UnderlineStyle.Single then
                builder.Append(";4:").Append(invariant (int style.Underline)) |> ignore
            else
                builder.Append(";4") |> ignore

        if has TextAttributes.Reverse then
            builder.Append(";7") |> ignore

        if has TextAttributes.Strikethrough then
            builder.Append(";9") |> ignore

        appendColor builder 38 (reduce options.ColorDepth style.Foreground)
        appendColor builder 48 (reduce options.ColorDepth style.Background)

        if options.StyledUnderlines && has TextAttributes.Underline then
            appendColor builder 58 (reduce options.ColorDepth style.UnderlineColor)

        builder.Append('m') |> ignore

    let private appendStyleChange options (builder: StringBuilder) (previous: Style) (next: Style) =
        if
            previous.Attributes = next.Attributes
            && previous.Underline = next.Underline
            && previous.UnderlineColor = next.UnderlineColor
        then
            let foreground = reduce options.ColorDepth next.Foreground
            let background = reduce options.ColorDepth next.Background

            let foregroundChanged = foreground <> reduce options.ColorDepth previous.Foreground

            let backgroundChanged = background <> reduce options.ColorDepth previous.Background

            if foregroundChanged || backgroundChanged then
                builder.Append(escape).Append('[') |> ignore
                let start = builder.Length

                let append ground color =
                    if color = Default then
                        builder.Append(';').Append(if ground = 38 then "39" else "49") |> ignore
                    else
                        appendColor builder ground color

                if foregroundChanged then
                    append 38 foreground

                if backgroundChanged then
                    append 48 background

                // appendColor prefixes parameters with a separator; no reset is needed.
                builder.Remove(start, 1).Append('m') |> ignore
        else
            appendStyle options builder next

    let private appendLink (builder: StringBuilder) (target: string) =
        builder.Append(escape).Append("]8;;").Append(target).Append(escape).Append('\\')
        |> ignore

    let private appendMove (builder: StringBuilder) column row =
        builder
            .Append(escape)
            .Append('[')
            .Append(invariant (row + 1))
            .Append(';')
            .Append(invariant (column + 1))
            .Append('H')
        |> ignore

    /// Whether a grapheme-aware terminal would join `text` to the cluster
    /// printed just before it. Every joining character is at or above U+0300.
    let private joins (previous: string) (text: string) =
        previous <> ""
        && text.Length > 0
        && text[0] >= '\u0300'
        && StringInfo.GetNextTextElementLength(previous + text, 0) > previous.Length

    /// Output that turns the screen showing `previous` into `next`. Without a
    /// previous frame of the same size, the whole screen is cleared and drawn.
    /// Returns an empty string when nothing visible changed.
    let render (options: OutputOptions) (previous: Frame voption) (next: Frame) =
        let cells = next.Cells
        let width, height = cells.Width, cells.Height

        let before =
            match previous with
            | ValueSome frame when frame.Cells.Width = width && frame.Cells.Height = height -> ValueSome frame
            | _ -> ValueNone

        let changed x y =
            match before with
            | ValueNone -> true
            // A wide character's right half follows from the character itself.
            | ValueSome frame -> cells[x, y] <> frame.Cells[x, y]

        let body = StringBuilder()
        let mutable column, row = -1, -1
        let mutable style = Style.Default
        let mutable styled = false
        let mutable link = ""
        let mutable printed = ""

        if before.IsNone then
            body.Append(escape).Append("[0m").Append(escape).Append("[2J") |> ignore

        for y = 0 to height - 1 do
            for x = 0 to width - 1 do
                let cell = cells[x, y]

                // After a full clear, default blank cells are already drawn.
                if cell.Width > 0 && changed x y && (before.IsSome || cell <> Cell.blank) then
                    // A cursor move ends the previous cluster, so adjacent cells stay separate.
                    if column <> x || row <> y || joins printed cell.Text then
                        appendMove body x y

                    let target =
                        if options.Hyperlinks && safeLink cell.Style.Link then
                            cell.Style.Link
                        else
                            ""

                    let visible = { cell.Style with Link = "" }

                    if not styled || visible <> style then
                        if styled then
                            appendStyleChange options body style visible
                        else
                            appendStyle options body visible

                        style <- visible
                        styled <- true

                    if target <> link then
                        appendLink body target
                        link <- target

                    body.Append(cell.Text) |> ignore
                    printed <- cell.Text
                    // After the last column the terminal defers wrapping, and no cell
                    // matches that column, so the next cell always moves explicitly.
                    column <- x + cell.Width
                    row <- y

        let previousCursor =
            match before with
            | ValueSome frame -> frame.Cursor
            | ValueNone -> ValueNone

        if body.Length = 0 && before.IsSome && previousCursor = next.Cursor then
            ""
        else
            let output = StringBuilder()

            if options.SynchronizedOutput then
                output.Append(escape).Append("[?2026h") |> ignore

            if body.Length > 0 then
                output.Append(escape).Append("[?25l").Append(body) |> ignore

                if link <> "" then
                    appendLink output ""

                if styled && style <> Style.Default then
                    output.Append(escape).Append("[0m") |> ignore

            match next.Cursor with
            | ValueSome(struct (x, y)) ->
                appendMove output (max 0 (min (width - 1) x)) (max 0 (min (height - 1) y))
                output.Append(escape).Append("[?25h") |> ignore
            | ValueNone when body.Length = 0 -> output.Append(escape).Append("[?25l") |> ignore
            | ValueNone -> ()

            if options.SynchronizedOutput then
                output.Append(escape).Append("[?2026l") |> ignore

            output.ToString()
