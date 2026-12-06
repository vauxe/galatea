namespace Galatea.Terminal

open System
open System.Buffers
open System.Globalization
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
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
        {
            ColorDepth = Palette256
            SynchronizedOutput = false
            Hyperlinks = false
            StyledUnderlines = false
        }

/// A drawn frame: its cells and the terminal cursor, which is shown at the
/// given column and row or hidden when absent. Input methods draw their
/// composition at the visible cursor.
[<NoComparison>]
type Frame =
    {
        CursorColor: Color
        Cells: CellBuffer
        Cursor: struct (int * int) voption
    }

    static member Create(cells, cursor) =
        {
            Cells = cells
            Cursor = cursor
            CursorColor = Default
        }

/// Palette reduction for terminals without 24-bit color.
module ColorPalette =
    // The xterm defaults: terminal themes vary, so these are only a reference
    // for choosing the nearest named color.
    let private named =
        [|
            struct (0, 0, 0)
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
            struct (255, 255, 255)
        |]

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

    let private channels (color: Color) =
        match color with
        | Rgb(r, g, b) -> r, g, b
        | Indexed index -> rgbOfIndex index
        | Default -> 0uy, 0uy, 0uy

    let internal luminance (color: Color) =
        let r, g, b = channels color

        let linear (channel: byte) =
            let value = float channel / 255.

            if value <= 0.04045 then
                value / 12.92
            else
                ((value + 0.055) / 1.055) ** 2.4

        0.2126 * linear r + 0.7152 * linear g + 0.0722 * linear b

    /// The WCAG contrast ratio between two colors.
    let internal contrast a b =
        let a, b = luminance a, luminance b
        (max a b + 0.05) / (min a b + 0.05)

    let internal blend (a: Color) (b: Color) amount =
        let r1, g1, b1 = channels a
        let r2, g2, b2 = channels b

        let mix (x: byte) (y: byte) =
            byte (Math.Round(float x * (1. - amount) + float y * amount))

        Rgb(mix r1 r2, mix g1 g2, mix b1 b2)

    let internal ensureReadable background ink color =
        let readable candidate = contrast candidate background >= 4.5

        if readable color then
            color
        else
            let ink =
                if readable ink then
                    ink
                elif contrast (Rgb(0uy, 0uy, 0uy)) background >= 4.5 then
                    Rgb(0uy, 0uy, 0uy)
                else
                    Rgb(255uy, 255uy, 255uy)

            // Keep the readable end of the interval through RGB channel rounding.
            let rec search remaining low high =
                if remaining = 0 then
                    blend color ink high
                else
                    let mid = (low + high) / 2.

                    if readable (blend color ink mid) then
                        search (remaining - 1) low mid
                    else
                        search (remaining - 1) mid high

            search 12 0. 1.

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

module private KittyChunks =
    [<Literal>]
    let Size = 2048

    let last = "\u001b\\\u001b_Gq=2,m=0;"

    let iter length write =
        let mutable offset = 0

        while offset < length do
            let count = min Size (length - offset)

            let header =
                if offset = 0 then ""
                elif offset + count < length then "\u001b\\\u001b_Gq=2,m=1;"
                else last

            write header offset count
            offset <- offset + count

/// A prepared frame retains its raster bytes separately from the surrounding terminal text.
[<RequireQualifiedAccess>]
type internal TerminalOutput =
    | Text of string
    | Raster of prefix: string * format: GraphicsFormat * payload: byte array * suffix: string

    static member private RasterLength(format, payload: byte array) =
        let continuations =
            if format = GraphicsFormat.KittyPng && payload.Length > 0 then
                (payload.Length - 1) / KittyChunks.Size
            else
                0

        payload.Length + continuations * KittyChunks.last.Length

    member this.Length =
        match this with
        | TerminalOutput.Text text -> text.Length
        | TerminalOutput.Raster(prefix, format, payload, suffix) ->
            prefix.Length + TerminalOutput.RasterLength(format, payload) + suffix.Length

    /// The synchronous consumer may use the rented bytes until its call returns.
    member this.WithUtf8(consume: byte array -> int -> 'a) =
        let prefix, rasterLength, suffix =
            match this with
            | TerminalOutput.Text text -> text, 0, ""
            | TerminalOutput.Raster(prefix, format, payload, suffix) ->
                prefix, TerminalOutput.RasterLength(format, payload), suffix

        let capacity =
            Encoding.UTF8.GetMaxByteCount(prefix.Length + suffix.Length) + rasterLength

        let buffer = ArrayPool<byte>.Shared.Rent capacity

        try
            let mutable offset = Encoding.UTF8.GetBytes(prefix.AsSpan(), buffer.AsSpan())

            match this with
            | TerminalOutput.Text _ -> ()
            | TerminalOutput.Raster(_, GraphicsFormat.SixelDcs, payload, _) ->
                payload.AsSpan().CopyTo(buffer.AsSpan(offset))
                offset <- offset + payload.Length
            | TerminalOutput.Raster(_, GraphicsFormat.KittyPng, payload, _) ->
                KittyChunks.iter payload.Length (fun (header: string) source count ->
                    offset <- offset + Encoding.UTF8.GetBytes(header.AsSpan(), buffer.AsSpan(offset))
                    payload.AsSpan(source, count).CopyTo(buffer.AsSpan(offset))
                    offset <- offset + count)

            offset <- offset + Encoding.UTF8.GetBytes(suffix.AsSpan(), buffer.AsSpan(offset))
            consume buffer offset
        finally
            ArrayPool<byte>.Shared.Return buffer

    member this.AsText() =
        match this with
        | TerminalOutput.Text text -> text
        | TerminalOutput.Raster _ -> this.WithUtf8(fun buffer length -> Encoding.UTF8.GetString(buffer, 0, length))

/// Writes frames as terminal output, sending only the cells that changed.
module FrameOutput =
    let private sharedBuilder =
        new Threading.ThreadLocal<StringBuilder>(fun () -> StringBuilder(4096))

    let private acquireBuilder () =
        let existing = sharedBuilder.Value
        existing.Clear() |> ignore
        existing

    let private finishBuilder (builder: StringBuilder) =
        let result = builder.ToString()

        if builder.Capacity > 1048576 then
            builder.Clear() |> ignore
            builder.Capacity <- 65536

        result

    let private escape = "\u001b"

    // Color channels and common cursor coordinates recur in every frame.
    let private numbers =
        Array.init 256 (fun value -> value.ToString(CultureInfo.InvariantCulture))

    let private invariant (value: int) =
        if uint value < uint numbers.Length then
            numbers[value]
        else
            value.ToString(CultureInfo.InvariantCulture)

    let private linkControls =
        SearchValues.Create(Array.init 65 (fun index -> char (if index < 32 then index else index + 95)))

    /// Reject hyperlink targets that could end or extend the OSC sequence.
    let private safeLink (target: string) =
        target.Length > 0
        && target.Length <= 2048
        && not (target.AsSpan().ContainsAny linkControls)

    let private reduce depth color =
        match depth, color with
        | _, Default -> Default
        | TrueColor, _ -> color
        | Palette256, Rgb(r, g, b) -> Indexed(ColorPalette.to256 (r, g, b))
        | Palette256, Indexed _ -> color
        | Palette16, Rgb(r, g, b) -> Indexed(ColorPalette.to16 (r, g, b))
        | Palette16, Indexed index when index < 16uy -> color
        | Palette16, Indexed index -> Indexed(ColorPalette.to16 (ColorPalette.rgbOfIndex index))

    let private appendColor (builder: StringBuilder) (sep: bool) ground color =
        match color with
        | Default -> false
        | Indexed index when index < 8uy && ground <> 58 ->
            if sep then
                builder.Append(';') |> ignore

            builder.Append(invariant ((if ground = 38 then 30 else 40) + int index))
            |> ignore

            true
        | Indexed index when index < 16uy && ground <> 58 ->
            if sep then
                builder.Append(';') |> ignore

            builder.Append(invariant ((if ground = 38 then 90 else 100) + int index - 8))
            |> ignore

            true
        | Indexed index ->
            if sep then
                builder.Append(';') |> ignore

            builder.Append(invariant ground).Append(";5;").Append(invariant (int index))
            |> ignore

            true
        | Rgb(r, g, b) ->
            if sep then
                builder.Append(';') |> ignore

            builder
                .Append(invariant ground)
                .Append(";2;")
                .Append(invariant (int r))
                .Append(';')
                .Append(invariant (int g))
                .Append(';')
                .Append(invariant (int b))
            |> ignore

            true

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

        appendColor builder true 38 (reduce options.ColorDepth style.Foreground)
        |> ignore

        appendColor builder true 48 (reduce options.ColorDepth style.Background)
        |> ignore

        if options.StyledUnderlines && has TextAttributes.Underline then
            appendColor builder true 58 (reduce options.ColorDepth style.UnderlineColor)
            |> ignore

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
                let mutable hasParam = false

                if foregroundChanged then
                    if foreground = Default then
                        builder.Append("39") |> ignore
                        hasParam <- true
                    else
                        hasParam <- appendColor builder false 38 foreground

                if backgroundChanged then
                    if background = Default then
                        if hasParam then
                            builder.Append(';') |> ignore

                        builder.Append("49") |> ignore
                    else
                        appendColor builder hasParam 48 background |> ignore

                builder.Append('m') |> ignore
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

    [<Literal>]
    let private joinCapacity = 64

    [<Struct; InlineArray(joinCapacity)>]
    type private JoinBuffer =
        val mutable First: char

    let private joinsIn (buffer: Span<char>) (previous: string) (text: string) =
        previous.AsSpan().CopyTo buffer
        text.AsSpan().CopyTo(buffer.Slice(previous.Length))
        StringInfo.GetNextTextElementLength(Span<char>.op_Implicit(buffer)) > previous.Length

    let internal joins (previous: string) (text: string) =
        if previous.Length = 0 || text.Length = 0 then
            false
        elif previous[previous.Length - 1] <= '~' && text[0] >= ' ' && text[0] <= '~' then
            false
        else
            let length = previous.Length + text.Length

            if length <= joinCapacity then
                let mutable storage = JoinBuffer()
                joinsIn (MemoryMarshal.CreateSpan(&storage.First, length)) previous text
            else
                let pool = ArrayPool<char>.Shared
                let rented = pool.Rent length

                try
                    joinsIn (rented.AsSpan(0, length)) previous text
                finally
                    pool.Return rented

    let inline private coveredBy (placement: GraphicsPlacement<GraphicsPayload> voption) x y =
        match placement with
        | ValueSome g -> x >= g.Column && x < g.Column + g.Columns && y >= g.Row && y < g.Row + g.Rows
        | ValueNone -> false

    /// Output that turns the screen showing `previous` into `next`. Without a
    /// previous frame of the same size, the whole screen is cleared and drawn.
    /// Empty text means nothing visible changed.
    let internal renderFrom
        (options: OutputOptions)
        (previous: Frame voption)
        (previousCursorColor: Color)
        (staleGraphics: GraphicsPlacement<GraphicsPayload> voption)
        (next: Frame)
        =
        let cells = next.Cells
        let width, height = cells.Width, cells.Height

        let before =
            match previous with
            | ValueSome frame when frame.Cells.Width = width && frame.Cells.Height = height -> ValueSome frame
            | _ -> ValueNone

        let previousCursor =
            match before with
            | ValueSome frame -> frame.Cursor
            | ValueNone -> ValueNone

        let previousGraphics =
            match previous with
            | ValueSome frame -> frame.Cells.Raster
            | ValueNone -> staleGraphics

        let activeGraphics = cells.Raster

        let sixel placement =
            placement
            |> ValueOption.filter (fun graphics -> graphics.Format = GraphicsFormat.SixelDcs)

        let activeSixel = sixel activeGraphics
        let previousSixel = sixel previousGraphics
        let rawNext = cells.RawCells

        let rawPrev =
            match before with
            | ValueSome frame -> frame.Cells.RawCells
            | ValueNone -> Array.empty

        let hasBefore = before.IsSome
        let output = acquireBuilder ()
        let mutable raster = ValueNone

        let splitRaster format payload =
            raster <- ValueSome(struct (finishBuilder output, format, payload))
            output.Clear() |> ignore

        let mutable hasBody = false
        let mutable syncOpen = false

        let startBody () =
            if options.SynchronizedOutput && not syncOpen then
                output.Append(escape).Append("[?2026h") |> ignore
                syncOpen <- true

            if not hasBody then
                hasBody <- true
                output.Append(escape).Append("[?25l") |> ignore

        if not hasBefore then
            startBody ()
            output.Append(escape).Append("[0m").Append(escape).Append("[2J") |> ignore

        let graphicsNeedsUpdate =
            if hasBefore then
                previousGraphics <> activeGraphics
            else
                previousGraphics.IsSome || activeGraphics.IsSome

        let sixelNeedsUpdate =
            activeSixel
            |> ValueOption.exists (fun placement ->
                if graphicsNeedsUpdate then
                    true
                else
                    // Repaint the raster where an overlay cell has disappeared.
                    let right = min width (placement.Column + placement.Columns)
                    let bottom = min height (placement.Row + placement.Rows)
                    let mutable y = placement.Row
                    let mutable repaint = false

                    while not repaint && y < bottom do
                        let mutable x = placement.Column

                        while not repaint && x < right do
                            let i = y * width + x
                            repaint <- rawNext[i].SameOutput(Cell.blank) && not (rawPrev[i].SameOutput(Cell.blank))
                            x <- x + 1

                        y <- y + 1

                    repaint)

        if graphicsNeedsUpdate || sixelNeedsUpdate then
            let deleteKitty (old: GraphicsPlacement<GraphicsPayload>) =
                if old.Format = GraphicsFormat.KittyPng then
                    startBody ()

                    output
                        .Append(escape)
                        .Append("_Ga=d,d=i,i=")
                        .Append(invariant old.Id)
                        .Append(",q=2")
                        .Append(escape)
                        .Append('\\')
                    |> ignore

            // Large Sixel/Kitty streams are emitted outside DEC mode 2026 so terminal
            // synchronized-update buffers never overflow or time out mid-sequence.
            let placeGraphics (next: GraphicsPlacement<GraphicsPayload>) =
                if syncOpen then
                    output.Append(escape).Append("[?2026l") |> ignore
                    syncOpen <- false
                elif not hasBody then
                    hasBody <- true
                    output.Append(escape).Append("[?25l") |> ignore

                match next.Format with
                | GraphicsFormat.KittyPng ->
                    appendMove output next.Column next.Row

                    let length =
                        match next.Payload with
                        | Ascii bytes -> bytes.Length
                        | OtherText text -> text.Length

                    if length > 0 then
                        output
                            .Append(escape)
                            .Append("_Ga=T,f=100,i=")
                            .Append(invariant next.Id)
                            .Append(",p=1,c=")
                            .Append(invariant next.Columns)
                            .Append(",r=")
                            .Append(invariant next.Rows)
                            .Append(",z=-1,C=1,q=2,m=")
                            .Append(if length > KittyChunks.Size then "1;" else "0;")
                        |> ignore

                        match next.Payload with
                        | Ascii bytes -> splitRaster next.Format bytes
                        | OtherText text ->
                            // Preserve UTF-16 chunk boundaries of the public string placement API.
                            KittyChunks.iter text.Length (fun (header: string) offset count ->
                                output.Append(header).Append(text, offset, count) |> ignore)

                        output.Append(escape).Append('\\') |> ignore
                | GraphicsFormat.SixelDcs ->
                    let touchesBottom = next.Row + next.Rows >= height

                    if touchesBottom then
                        output.Append(escape).Append("[?8452h") |> ignore

                    appendMove output next.Column next.Row

                    match next.Payload with
                    | Ascii bytes -> splitRaster next.Format bytes
                    | OtherText text -> output.Append(text) |> ignore

                    if touchesBottom then
                        output.Append(escape).Append("[?8452l") |> ignore

            match previousGraphics, activeGraphics with
            | ValueSome old, ValueNone -> deleteKitty old
            | ValueSome old, ValueSome next when hasBefore && old = next && not sixelNeedsUpdate -> ()
            | prevOpt, ValueSome next ->
                match prevOpt with
                | ValueSome old when next.Format <> GraphicsFormat.KittyPng || old.Id <> next.Id -> deleteKitty old
                | _ -> ()

                placeGraphics next
            | ValueNone, ValueNone -> ()

        let mutable column, row = -1, -1
        let mutable style = Style.Default
        let mutable styled = false
        let mutable link = ""
        let mutable printed = ""

        for y = 0 to height - 1 do
            let rowBase = y * width

            for x = 0 to width - 1 do
                let idx = rowBase + x
                let cell = rawNext[idx]

                if cell.Width > 0 then
                    let overlaps placement =
                        coveredBy placement x y || (cell.Width = 2 && coveredBy placement (x + 1) y)

                    let overSixel = overlaps activeSixel

                    let isChanged =
                        if not hasBefore then
                            not (cell.SameOutput(Cell.blank))
                        else
                            not (cell.SameOutput(rawPrev[idx]))
                            || (sixelNeedsUpdate && overSixel)
                            || (graphicsNeedsUpdate && overlaps previousSixel)

                    if isChanged && (not (cell.SameOutput(Cell.blank)) || not overSixel) then
                        startBody ()

                        // A cursor move ends the previous cluster, so adjacent cells stay separate.
                        if column <> x || row <> y || joins printed cell.Text then
                            appendMove output x y

                        let target =
                            if options.Hyperlinks && safeLink cell.Style.Link then
                                cell.Style.Link
                            else
                                ""

                        let visible =
                            if String.IsNullOrEmpty cell.Style.Link then
                                cell.Style
                            else
                                { cell.Style with Link = "" }

                        if not styled || visible <> style then
                            if styled then
                                appendStyleChange options output style visible
                            else
                                appendStyle options output visible

                            style <- visible
                            styled <- true

                        if target <> link then
                            appendLink output target
                            link <- target

                        output.Append(cell.Text) |> ignore
                        printed <- cell.Text
                        // After the last column the terminal defers wrapping, and no cell
                        // matches that column, so the next cell always moves explicitly.
                        column <- x + cell.Width
                        row <- y

        let showCursor x y =
            let x, y = max 0 (min (width - 1) x), max 0 (min (height - 1) y)

            let foreground =
                if width > 0 && height > 0 then
                    rawNext[y * width + x].Style.Foreground
                else
                    Default

            appendStyle
                options
                output
                { Style.Default with
                    Foreground = foreground
                }

            appendMove output x y
            output.Append(escape).Append("[?25h") |> ignore

        if options.ColorDepth <> Palette16 && previousCursorColor <> next.CursorColor then
            match next.CursorColor, previousCursorColor with
            | Rgb(r, g, b), _ -> output.Append($"\u001b]12;#{r:X2}{g:X2}{b:X2}\u001b\\") |> ignore
            | Default, Rgb _ -> output.Append("\u001b]112\u001b\\") |> ignore
            | _ -> ()

        if not hasBody && (not hasBefore || previousCursor <> next.Cursor) then
            if options.SynchronizedOutput then
                output.Append(escape).Append("[?2026h") |> ignore

            match next.Cursor with
            | ValueSome(struct (x, y)) -> showCursor x y
            | ValueNone -> output.Append(escape).Append("[0m").Append(escape).Append("[?25l") |> ignore

            if options.SynchronizedOutput then
                output.Append(escape).Append("[?2026l") |> ignore

        elif hasBody then
            if link <> "" then
                appendLink output ""

            match next.Cursor with
            | ValueSome(struct (x, y)) -> showCursor x y
            | ValueNone when (styled && style <> Style.Default) || previousCursor.IsSome ->
                output.Append(escape).Append("[0m") |> ignore
            | ValueNone -> ()

            if syncOpen then
                output.Append(escape).Append("[?2026l") |> ignore

        let suffix = finishBuilder output

        match raster with
        | ValueSome(struct (prefix, format, payload)) -> TerminalOutput.Raster(prefix, format, payload, suffix)
        | ValueNone -> TerminalOutput.Text suffix

    let render (options: OutputOptions) (previous: Frame voption) (next: Frame) =
        let color =
            previous |> ValueOption.map _.CursorColor |> ValueOption.defaultValue Default

        (renderFrom options previous color ValueNone next).AsText()
