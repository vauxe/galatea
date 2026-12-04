namespace Galatea.Terminal

open System
open System.Collections.Generic
open System.Globalization
open System.Text

/// A terminal emulator for tests and snapshots. It applies output as a
/// grapheme-aware terminal would and exposes the resulting cells, cursor, and
/// modes. Unknown sequences are ignored, as terminals ignore them.
type VirtualTerminal(initialWidth: int, initialHeight: int) =
    let mutable width = max 1 initialWidth
    let mutable height = max 1 initialHeight
    let mutable main = Array.create (width * height) Cell.blank
    let mutable alternate = Array.create (width * height) Cell.blank
    let mutable usingAlternate = false
    let mutable column, row = 0, 0
    let mutable savedCursor = struct (0, 0)
    let mutable wrapPending = false
    let mutable style = Style.Default
    let mutable link = ""
    let mutable cursorVisible = true
    let mutable scrollTop, scrollBottom = 0, height - 1
    let mutable joinable = false
    let modes = HashSet<int>([ 25 ])
    let savedModes = Dictionary<int, bool>()
    let keyboardFlags = Stack<int>()
    let clipboard = List<string>()
    let queries = List<string>()
    let pendingText = StringBuilder()
    let decoder = UTF8Encoding(false).GetDecoder()

    let cells () =
        if usingAlternate then alternate else main

    let index x y = y * width + x

    let cellAt x y =
        let buffer = cells ()
        buffer.[index x y]

    let blank () =
        { Cell.blank with
            Style =
                { Style.Default with
                    Background = style.Background
                }
        }

    let parseInt (text: string) fallback =
        match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, value -> value
        | _ -> fallback

    let clearRange (start: int) (finish: int) =
        let buffer = cells ()

        for position = max 0 start to min (buffer.Length - 1) finish do
            buffer[position] <- blank ()

    let scrollUp count =
        let buffer = cells ()

        for _ in 1..count do
            for y = scrollTop to scrollBottom - 1 do
                Array.blit buffer (index 0 (y + 1)) buffer (index 0 y) width

            for x = 0 to width - 1 do
                buffer[index x scrollBottom] <- blank ()

    let lineFeed () =
        if row = scrollBottom then
            scrollUp 1
        elif row < height - 1 then
            row <- row + 1

    let breakWide x y =
        let buffer = cells ()
        let current = buffer[index x y]

        if current.Width = 0 && x > 0 then
            buffer[index (x - 1) y] <- blank ()
        elif current.Width = 2 && x + 1 < width then
            buffer[index (x + 1) y] <- blank ()

    let print (text: string) =
        let buffer = cells ()
        let columns = TextWidth.measure text
        let shown = { style with Link = link }

        // A grapheme-aware terminal extends the previous cluster when this text
        // continues it and the cursor has not moved in between.
        let previousColumn = if wrapPending then column else column - 1

        let previous =
            if joinable && previousColumn >= 0 then
                let lead =
                    if previousColumn > 0 && buffer[index previousColumn row].Width = 0 then
                        previousColumn - 1
                    else
                        previousColumn

                Some lead
            else
                None

        match previous with
        | Some lead when
            (let earlier = buffer[index lead row].Text

             earlier <> ""
             && StringInfo.GetNextTextElementLength(earlier + text, 0) > earlier.Length)
            ->
            let merged = buffer[index lead row].Text + text
            let oldWidth = buffer[index lead row].Width
            let newWidth = max 1 (TextWidth.measure merged)

            buffer[index lead row] <-
                { buffer[index lead row] with
                    Text = merged
                    Width = newWidth
                }

            if newWidth = 2 && oldWidth = 1 && lead + 1 < width then
                buffer[index (lead + 1) row] <-
                    { Cell.space buffer[index lead row].Style with
                        Text = ""
                        Width = 0
                    }

                if not wrapPending then
                    column <- lead + 2

                    if column >= width then
                        column <- width - 1
                        wrapPending <- true
        | _ when columns = 0 -> ()
        | _ ->
            if wrapPending || column + columns > width then
                if modes.Contains -7 then
                    // Autowrap disabled: overwrite the last column.
                    column <- max 0 (width - columns)
                else
                    column <- 0
                    lineFeed ()

                wrapPending <- false

            breakWide column row

            if columns = 2 then
                breakWide (column + 1) row

            buffer[index column row] <-
                { Cell.space shown with
                    Text = text
                    Width = columns
                }

            if columns = 2 then
                buffer[index (column + 1) row] <-
                    { Cell.space shown with
                        Text = ""
                        Width = 0
                    }

            if column + columns >= width then
                column <- width - 1
                wrapPending <- true
            else
                column <- column + columns

            joinable <- true

    let moveTo x y =
        column <- max 0 (min (width - 1) x)
        row <- max 0 (min (height - 1) y)
        wrapPending <- false
        joinable <- false

    let colorAt (parts: string[]) (position: byref<int>) =
        // Accept both 38;2;r;g;b and 38:2::r:g:b forms.
        if position + 1 < parts.Length then
            match parts[position + 1] with
            | "5" when position + 2 < parts.Length ->
                position <- position + 2
                Indexed(byte (parseInt parts[position] 0))
            | "2" when position + 4 < parts.Length ->
                let r, g, b = parts[position + 2], parts[position + 3], parts[position + 4]
                position <- position + 4
                Rgb(byte (parseInt r 0), byte (parseInt g 0), byte (parseInt b 0))
            | _ -> Default
        else
            Default

    let graphicRendition (parameters: string) =
        let groups = if parameters = "" then [| "0" |] else parameters.Split(';')
        let mutable position = 0

        let set flag enabled =
            style <-
                { style with
                    Attributes =
                        if enabled then
                            style.Attributes ||| flag
                        else
                            style.Attributes &&& ~~~flag
                }

        while position < groups.Length do
            let group = groups[position]

            if group.Contains ':' then
                let parts = group.Split(':') |> Array.filter ((<>) "")
                let mutable inner = 0

                match parts[0] with
                | "4" ->
                    let kind = if parts.Length > 1 then parseInt parts[1] 1 else 1

                    if kind = 0 then
                        set TextAttributes.Underline false
                    else
                        set TextAttributes.Underline true

                        style <-
                            { style with
                                Underline = enum<UnderlineStyle>(min 5 kind)
                            }
                | "38" ->
                    style <-
                        { style with
                            Foreground = colorAt parts &inner
                        }
                | "48" ->
                    style <-
                        { style with
                            Background = colorAt parts &inner
                        }
                | "58" ->
                    style <-
                        { style with
                            UnderlineColor = colorAt parts &inner
                        }
                | _ -> ()
            else
                match parseInt group -1 with
                | 0 -> style <- Style.Default
                | 1 -> set TextAttributes.Bold true
                | 2 -> set TextAttributes.Dim true
                | 3 -> set TextAttributes.Italic true
                | 4 ->
                    set TextAttributes.Underline true

                    style <-
                        { style with
                            Underline = UnderlineStyle.Single
                        }
                | 7 -> set TextAttributes.Reverse true
                | 9 -> set TextAttributes.Strikethrough true
                | 21 ->
                    set TextAttributes.Underline true

                    style <-
                        { style with
                            Underline = UnderlineStyle.Double
                        }
                | 22 ->
                    set TextAttributes.Bold false
                    set TextAttributes.Dim false
                | 23 -> set TextAttributes.Italic false
                | 24 -> set TextAttributes.Underline false
                | 27 -> set TextAttributes.Reverse false
                | 29 -> set TextAttributes.Strikethrough false
                | code when code >= 30 && code <= 37 ->
                    style <-
                        { style with
                            Foreground = Indexed(byte (code - 30))
                        }
                | 38 ->
                    style <-
                        { style with
                            Foreground = colorAt groups &position
                        }
                | 39 -> style <- { style with Foreground = Default }
                | code when code >= 40 && code <= 47 ->
                    style <-
                        { style with
                            Background = Indexed(byte (code - 40))
                        }
                | 48 ->
                    style <-
                        { style with
                            Background = colorAt groups &position
                        }
                | 49 -> style <- { style with Background = Default }
                | 58 ->
                    style <-
                        { style with
                            UnderlineColor = colorAt groups &position
                        }
                | 59 -> style <- { style with UnderlineColor = Default }
                | code when code >= 90 && code <= 97 ->
                    style <-
                        { style with
                            Foreground = Indexed(byte (code - 90 + 8))
                        }
                | code when code >= 100 && code <= 107 ->
                    style <-
                        { style with
                            Background = Indexed(byte (code - 100 + 8))
                        }
                | _ -> ()

            position <- position + 1

    let setMode (parameters: string) enabled =
        for part in parameters.Split(';') do
            let mode = parseInt part 0

            if mode = 1049 || mode = 1047 || mode = 47 then
                if enabled && not usingAlternate then
                    if mode = 1049 then
                        savedCursor <- struct (column, row)

                    usingAlternate <- true
                    Array.Fill(alternate, Cell.blank)
                elif not enabled && usingAlternate then
                    usingAlternate <- false

                    if mode = 1049 then
                        let struct (x, y) = savedCursor
                        moveTo x y

            if mode = 25 then
                cursorVisible <- enabled

            if enabled then
                modes.Add mode |> ignore
            else
                modes.Remove mode |> ignore

    let csi (marker: char) (parameters: string) (intermediates: string) (final: char) =
        let numbers () =
            parameters.Split(';') |> Array.map (fun part -> parseInt part 0)

        let first fallback =
            let values = numbers ()

            if values.Length > 0 && values[0] > 0 then
                values[0]
            else
                fallback

        match marker, intermediates, final with
        | '?', "", 'h' -> setMode parameters true
        | '?', "", 'l' -> setMode parameters false
        | '?', "", 's' ->
            for mode in numbers () do
                savedModes[mode] <- modes.Contains mode
        | '?', "", 'r' ->
            for mode in numbers () do
                match savedModes.TryGetValue mode with
                | true, enabled -> setMode (string mode) enabled
                | _ -> ()
        | '?', "$", 'p' -> queries.Add("DECRQM " + parameters)
        | '?', "", 'u' -> queries.Add "keyboard flags"
        | '>', "", 'u' -> keyboardFlags.Push(parseInt parameters 0)
        | '<', "", 'u' ->
            for _ in 1 .. max 1 (parseInt parameters 1) do
                if keyboardFlags.Count > 0 then
                    keyboardFlags.Pop() |> ignore
        | '=', "", 'u' ->
            if keyboardFlags.Count > 0 then
                keyboardFlags.Pop() |> ignore

            keyboardFlags.Push(parseInt (parameters.Split(';')[0]) 0)
        | '>', "", 'q' -> queries.Add "XTVERSION"
        | '\000', "", 't' when parameters = "16" -> queries.Add "cell pixel size"
        | '\000', "", 'c'
        | '>', "", 'c' -> queries.Add "device attributes"
        | '\000', "", 'H'
        | '\000', "", 'f' ->
            let values = numbers ()
            let y = if values.Length > 0 && values[0] > 0 then values[0] else 1
            let x = if values.Length > 1 && values[1] > 0 then values[1] else 1
            moveTo (x - 1) (y - 1)
        | '\000', "", 'A' -> moveTo column (row - first 1)
        | '\000', "", 'B' -> moveTo column (row + first 1)
        | '\000', "", 'C' -> moveTo (column + first 1) row
        | '\000', "", 'D' -> moveTo (column - first 1) row
        | '\000', "", 'G' -> moveTo (first 1 - 1) row
        | '\000', "", 'd' -> moveTo column (first 1 - 1)
        | '\000', "", 'J' ->
            match first 0 with
            | 0 -> clearRange (index column row) (width * height - 1)
            | 1 -> clearRange 0 (index column row)
            | 2 -> clearRange 0 (width * height - 1)
            | _ -> ()
        | '\000', "", 'K' ->
            match first 0 with
            | 0 -> clearRange (index column row) (index (width - 1) row)
            | 1 -> clearRange (index 0 row) (index column row)
            | _ -> clearRange (index 0 row) (index (width - 1) row)
        | '\000', "", 'm' -> graphicRendition parameters
        | '\000', "", 'r' ->
            let values = numbers ()
            scrollTop <- (if values.Length > 0 && values[0] > 0 then values[0] else 1) - 1

            scrollBottom <-
                (if values.Length > 1 && values[1] > 0 then
                     values[1]
                 else
                     height)
                - 1

            scrollTop <- max 0 (min (height - 1) scrollTop)
            scrollBottom <- max scrollTop (min (height - 1) scrollBottom)
            moveTo 0 0
        | '\000', "", 'S' -> scrollUp (first 1)
        | '\000', "", 'h' when parameters = "7" -> modes.Remove -7 |> ignore
        | '\000', "", 'l' when parameters = "7" -> modes.Add -7 |> ignore
        | _ -> ()

    let osc (body: string) =
        let separator = body.IndexOf ';'
        let command = if separator < 0 then body else body.Substring(0, separator)
        let rest = if separator < 0 then "" else body.Substring(separator + 1)

        match command with
        | "8" ->
            let target = rest.IndexOf ';'
            link <- if target < 0 then "" else rest.Substring(target + 1)
        | "52" ->
            let payload = rest.Substring(rest.IndexOf ';' + 1)

            if payload = "?" then
                queries.Add "clipboard"
            else
                try
                    clipboard.Add(Encoding.UTF8.GetString(Convert.FromBase64String payload))
                with :? FormatException ->
                    ()
        | "10"
        | "11" when rest = "?" -> queries.Add("OSC " + command)
        | _ -> ()

    /// Apply as much of the pending text as forms complete sequences.
    let flush () =
        let text = pendingText.ToString()
        let mutable i = 0
        let mutable incomplete = false

        while not incomplete && i < text.Length do
            let c = text[i]

            if c = '\u001b' then
                if i + 1 >= text.Length then
                    incomplete <- true
                else
                    match text[i + 1] with
                    | '[' ->
                        let mutable j = i + 2
                        let mutable marker = '\000'

                        if j < text.Length && text[j] >= '<' && text[j] <= '?' then
                            marker <- text[j]
                            j <- j + 1

                        let parameterStart = j

                        while j < text.Length && text[j] >= '0' && text[j] <= '?' do
                            j <- j + 1

                        let intermediateStart = j

                        while j < text.Length && text[j] >= ' ' && text[j] <= '/' do
                            j <- j + 1

                        if j >= text.Length then
                            incomplete <- true
                        else
                            csi
                                marker
                                (text.Substring(parameterStart, intermediateStart - parameterStart))
                                (text.Substring(intermediateStart, j - intermediateStart))
                                text[j]

                            i <- j + 1
                    | ']'
                    | 'P'
                    | '_'
                    | '^' as introducer ->
                        let mutable j = i + 2
                        let mutable ending = -1
                        let mutable length = 0

                        while ending < 0 && j < text.Length do
                            if text[j] = '\u0007' && introducer = ']' then
                                ending <- j
                                length <- 1
                            elif text[j] = '\u001b' && j + 1 < text.Length && text[j + 1] = '\\' then
                                ending <- j
                                length <- 2
                            else
                                j <- j + 1

                        if ending < 0 then
                            incomplete <- true
                        else
                            if introducer = ']' then
                                osc (text.Substring(i + 2, ending - i - 2))
                            elif introducer = '_' then
                                let apc = text.Substring(i + 2, ending - i - 2)

                                if
                                    apc.StartsWith("Gi=31,", StringComparison.Ordinal)
                                    && apc.Contains("a=q", StringComparison.Ordinal)
                                then
                                    queries.Add "kitty graphics"

                            i <- ending + length
                    | '7' ->
                        savedCursor <- struct (column, row)
                        i <- i + 2
                    | '8' ->
                        let struct (x, y) = savedCursor
                        moveTo x y
                        i <- i + 2
                    | 'c' ->
                        Array.Fill(cells (), Cell.blank)
                        style <- Style.Default
                        moveTo 0 0
                        i <- i + 2
                    | '('
                    | ')'
                    | '#' ->
                        if i + 2 >= text.Length then
                            incomplete <- true
                        else
                            i <- i + 3
                    | _ -> i <- i + 2
            elif c = '\r' then
                column <- 0
                wrapPending <- false
                joinable <- false
                i <- i + 1
            elif c = '\n' || c = '\u000b' || c = '\u000c' then
                lineFeed ()
                wrapPending <- false
                joinable <- false
                i <- i + 1
            elif c = '\b' then
                moveTo (column - 1) row
                i <- i + 1
            elif c = '\t' then
                moveTo (min (width - 1) ((column / 8 + 1) * 8)) row
                i <- i + 1
            elif Char.IsControl c then
                i <- i + 1
            else
                let length = StringInfo.GetNextTextElementLength(text, i)

                // A cluster at the end may continue in the next write.
                if i + length = text.Length && Char.IsHighSurrogate text[text.Length - 1] then
                    incomplete <- true
                else
                    print (text.Substring(i, length))
                    i <- i + length

        pendingText.Remove(0, i) |> ignore

    member _.Width = width
    member _.Height = height

    /// Apply terminal output text.
    member _.Apply(output: string) =
        pendingText.Append output |> ignore
        flush ()

    /// Apply terminal output bytes, which may split UTF-8 characters.
    member this.Write(bytes: ReadOnlySpan<byte>) =
        let characters = Array.zeroCreate<char>(decoder.GetCharCount(bytes, false))
        let count = decoder.GetChars(bytes, characters.AsSpan(), false)
        this.Apply(String(characters, 0, count))

    /// Resize, keeping the top-left content, as a terminal window resize does.
    member _.Resize(columns: int, rows: int) =
        let columns, rows = max 1 columns, max 1 rows

        let resize (source: Cell array) =
            let target = Array.create (columns * rows) Cell.blank

            for y = 0 to min height rows - 1 do
                for x = 0 to min width columns - 1 do
                    target[y * columns + x] <- source[y * width + x]

            // Do not leave half of a wide character at the new edge.
            for y = 0 to rows - 1 do
                if target[y * columns + columns - 1].Width = 2 then
                    target[y * columns + columns - 1] <- Cell.blank

            target

        main <- resize main
        alternate <- resize alternate
        width <- columns
        height <- rows
        scrollTop <- 0
        scrollBottom <- rows - 1
        moveTo column row

    member _.Item
        with get (x: int, y: int) = cellAt x y

    member _.RowText(y: int) =
        String.Join("", Array.init width (fun x -> (cellAt x y).Text))

    /// Every row, joined by newlines.
    member this.Text = String.Join("\n", Array.init height this.RowText)

    member this.Contains(text: string) =
        Array.init height this.RowText
        |> Array.exists (fun line -> line.Contains(text, StringComparison.Ordinal))

    member _.Cursor = struct (column, row)
    member _.CursorVisible = cursorVisible
    member _.AlternateScreen = usingAlternate
    member _.ModeEnabled(mode: int) = modes.Contains mode

    /// The active enhanced keyboard flags, or 0 when none were pushed.
    member _.KeyboardFlags = if keyboardFlags.Count = 0 then 0 else keyboardFlags.Peek()

    /// Text written to the clipboard through OSC 52.
    member _.Clipboard = List.ofSeq clipboard

    /// Capability queries the output asked, such as "OSC 11".
    member _.Queries = List.ofSeq queries
