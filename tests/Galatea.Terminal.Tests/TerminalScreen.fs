module Galatea.Terminal.TerminalScreen

open System
open System.Globalization
open Expecto
open Galatea.Terminal

/// A cell as the terminal shows it: underline style and color only matter
/// while the underline attribute is set.
let canonical (cell: Cell) =
    if (cell.Style.Attributes &&& TextAttributes.Underline = TextAttributes.Underline) then
        cell
    else
        { cell with
            Style =
                { cell.Style with
                    Underline = UnderlineStyle.Single
                    UnderlineColor = Default
                }
        }

/// A strict terminal model for renderer output. It accepts only the sequences
/// the renderer is meant to emit and fails on anything else, including raw
/// control characters and printing past the last column.
type Screen(width: int, height: int) =
    let stale =
        { Cell.space Style.Default with
            Text = "?"
            Width = 1
        }

    let cells = Array.create (width * height) Cell.blank
    let mutable column, row = 0, 0
    let mutable style = Style.Default
    let mutable link = ""
    let mutable cursorVisible = true
    let mutable synchronized = 0
    // The last printed cluster, while the next print could still join it.
    let mutable joinable = ""

    let index x y = y * width + x

    let parseInt (value: string) =
        Int32.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture)

    let color (parameters: string[]) (position: byref<int>) =
        match parameters[position + 1] with
        | "5" ->
            position <- position + 2
            Indexed(byte (parseInt parameters[position]))
        | "2" ->
            let r, g, b =
                parameters[position + 2], parameters[position + 3], parameters[position + 4]

            position <- position + 4
            Rgb(byte (parseInt r), byte (parseInt g), byte (parseInt b))
        | other -> failtestf "unsupported extended color %s" other

    let graphicRendition (text: string) =
        let parameters = if text = "" then [| "0" |] else text.Split(';')
        let mutable position = 0

        while position < parameters.Length do
            let value = parameters[position]

            let add flag =
                style <-
                    { style with
                        Attributes = style.Attributes ||| flag
                    }

            match value with
            | "0" -> style <- { Style.Default with Link = style.Link }
            | "1" -> add TextAttributes.Bold
            | "2" -> add TextAttributes.Dim
            | "3" -> add TextAttributes.Italic
            | "4" ->
                add TextAttributes.Underline

                style <-
                    { style with
                        Underline = UnderlineStyle.Single
                    }
            | _ when value.StartsWith("4:", StringComparison.Ordinal) ->
                add TextAttributes.Underline

                style <-
                    { style with
                        Underline = enum<UnderlineStyle>(parseInt (value.Substring 2))
                    }
            | "7" -> add TextAttributes.Reverse
            | "9" -> add TextAttributes.Strikethrough
            | "39" -> style <- { style with Foreground = Default }
            | "49" -> style <- { style with Background = Default }
            | "38" ->
                style <-
                    { style with
                        Foreground = color parameters &position
                    }
            | "48" ->
                style <-
                    { style with
                        Background = color parameters &position
                    }
            | "58" ->
                style <-
                    { style with
                        UnderlineColor = color parameters &position
                    }
            | _ ->
                let code = parseInt value

                if code >= 30 && code <= 37 then
                    style <-
                        { style with
                            Foreground = Indexed(byte (code - 30))
                        }
                elif code >= 90 && code <= 97 then
                    style <-
                        { style with
                            Foreground = Indexed(byte (code - 90 + 8))
                        }
                elif code >= 40 && code <= 47 then
                    style <-
                        { style with
                            Background = Indexed(byte (code - 40))
                        }
                elif code >= 100 && code <= 107 then
                    style <-
                        { style with
                            Background = Indexed(byte (code - 100 + 8))
                        }
                else
                    failtestf "unexpected SGR parameter %s" value

            position <- position + 1

    /// Overwriting either half of a wide character leaves a visible marker on
    /// the other half, so a renderer that forgets to redraw it fails.
    let breakWide x y =
        let current = cells[index x y]

        if current.Width = 0 && x > 0 then
            cells[index (x - 1) y] <- stale
        elif current.Width = 2 && x + 1 < width then
            cells[index (x + 1) y] <- stale

    let print (text: string) start length =
        let columns = TextWidth.cluster text start length

        if columns = 0 then
            failtestf "renderer emitted a zero-width cluster %O" (text.Substring(start, length))

        if row < 0 || row >= height || column < 0 || column + columns > width then
            failtestf
                "printing %O at (%d, %d) would wrap or leave the screen"
                (text.Substring(start, length))
                column
                row

        let printed = text.Substring(start, length)

        // Grapheme-aware terminals join a print with the cluster just before it,
        // across style changes but not across cursor movement.
        if
            joinable <> ""
            && StringInfo.GetNextTextElementLength(joinable + printed, 0) > joinable.Length
        then
            failtestf "printing %O right after %O would join them into one character" printed joinable

        breakWide column row

        if columns = 2 then
            breakWide (column + 1) row

        let drawn = { style with Link = link }

        cells[index column row] <-
            { Cell.space drawn with
                Text = text.Substring(start, length)
                Width = columns
            }

        if columns = 2 then
            cells[index (column + 1) row] <-
                { Cell.space drawn with
                    Text = ""
                    Width = 0
                }

        column <- column + columns
        joinable <- printed

    member _.CursorVisible = cursorVisible
    member _.Cursor = struct (column, row)
    member _.Item(x, y) = cells[index x y]

    member _.Apply(output: string) =
        let mutable i = 0

        while i < output.Length do
            let c = output[i]

            if c = '\u001b' then
                if i + 1 >= output.Length then
                    failtest "output ends inside an escape sequence"

                match output[i + 1] with
                | '[' ->
                    let mutable j = i + 2

                    while j < output.Length && (output[j] < '@' || output[j] > '~') do
                        j <- j + 1

                    if j >= output.Length then
                        failtest "unterminated CSI sequence"

                    let parameters = output.Substring(i + 2, j - i - 2)

                    match output[j], parameters with
                    | 'H', _ ->
                        let parts = parameters.Split(';')
                        row <- parseInt parts[0] - 1
                        column <- parseInt parts[1] - 1
                        joinable <- ""
                    | 'J', "2" ->
                        Array.Fill(cells, Cell.blank)
                        joinable <- ""
                    | 'm', _ -> graphicRendition parameters
                    | 'l', "?25" -> cursorVisible <- false
                    | 'h', "?25" -> cursorVisible <- true
                    | 'h', "?2026" -> synchronized <- synchronized + 1
                    | 'l', "?2026" ->
                        if synchronized = 0 then
                            failtest "synchronized update ended before it began"

                        synchronized <- synchronized - 1
                    | final, _ -> failtestf "unexpected CSI %s%c" parameters final

                    i <- j + 1
                | ']' ->
                    let ending = output.IndexOf("\u001b\\", i + 2, StringComparison.Ordinal)

                    if ending < 0 then
                        failtest "unterminated OSC sequence"

                    let body = output.Substring(i + 2, ending - i - 2)

                    if not (body.StartsWith("8;;", StringComparison.Ordinal)) then
                        failtestf "unexpected OSC %s" body

                    link <- body.Substring 3
                    i <- ending + 2
                | other -> failtestf "unexpected escape %c" other
            elif Char.IsControl c then
                failtestf "renderer emitted control character U+%04X" (int c)
            else
                let length = StringInfo.GetNextTextElementLength(output, i)
                print output i length
                i <- i + length

        if synchronized <> 0 then
            failtest "synchronized update was left open"

    /// Assert that the screen shows exactly the frame.
    member this.ShouldShow(frame: Frame, message: string) =
        let cells = frame.Cells

        for y = 0 to height - 1 do
            for x = 0 to width - 1 do
                let expected = canonical cells[x, y]
                let actual = canonical this[x, y]

                if actual <> expected then
                    failtestf
                        "%s: cell (%d, %d) shows %O, expected %O\nscreen: %O\nframe:  %O"
                        message
                        x
                        y
                        actual
                        expected
                        (String.Join("", Array.init width (fun column -> this[column, y].Text)))
                        (cells.RowText y)

        match frame.Cursor with
        | ValueSome position ->
            Expect.isTrue cursorVisible $"{message}: cursor is visible"
            Expect.equal this.Cursor position $"{message}: cursor position"
        | ValueNone -> Expect.isFalse cursorVisible $"{message}: cursor is hidden"
