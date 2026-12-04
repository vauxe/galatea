module Galatea.Terminal.FrameOutputTests

open System
open Expecto
open Galatea.Terminal
open Galatea.Terminal.TerminalScreen

let private full =
    {
        ColorDepth = TrueColor
        SynchronizedOutput = true
        Hyperlinks = true
        StyledUnderlines = true
    }

let private frame (cells: CellBuffer) cursor = Frame.Create(cells, cursor)

let private written width height (lines: (int * int * string * Style) list) =
    let buffer = CellBuffer(width, height)

    for x, y, text, style in lines do
        buffer.Write(x, y, text, style) |> ignore

    buffer

/// A frame is a list of text segments, so the next frame can keep most of them.
type private Segment =
    {
        x: int
        y: int
        text: string
        style: Style
    }

let randomFrames seed count =
    let random = Random(seed)
    let pick (values: 'a array) = values[random.Next values.Length]

    let pieces =
        [|
            "a"
            "b"
            " "
            "中"
            "文"
            "👍"
            "🏽"
            "e\u0301"
            "🇯🇵"
            "🇯"
            "\u001b"
            "\u2600\uFE0F"
            "\u200B"
            "👨‍👩‍👧"
            "ab"
        |]

    let colors =
        [|
            Default
            Indexed 1uy
            Indexed 12uy
            Indexed 200uy
            Rgb(10uy, 200uy, 30uy)
            Rgb(30uy, 37uy, 46uy)
        |]

    let links =
        [|
            ""
            "https://example.com/a"
            "https://example.com/b"
            "https://bad.example/\u001b]"
        |]

    let segment width height =
        let attributes =
            [
                TextAttributes.Bold
                TextAttributes.Italic
                TextAttributes.Underline
                TextAttributes.Reverse
            ]
            |> List.filter (fun _ -> random.Next 4 = 0)
            |> List.fold (|||) TextAttributes.None

        {
            x = random.Next(-2, width + 1)
            y = random.Next height
            text = String.Join("", Array.init (random.Next(1, 7)) (fun _ -> pick pieces))
            style =
                { Style.Default with
                    Foreground = pick colors
                    Background = pick colors
                    Attributes = attributes
                    Underline = pick [| UnderlineStyle.Single; UnderlineStyle.Curly |]
                    UnderlineColor = pick colors
                    Link = pick links
                }
        }

    let mutable size = 17, 5
    let mutable segments = []

    [
        for _ in 1..count do
            if random.Next 25 = 0 then
                size <- pick [| 17, 5; 9, 3; 24, 6 |]

            let width, height = size
            let kept = segments |> List.filter (fun _ -> random.Next 5 > 0)
            segments <- kept @ List.init (random.Next 4) (fun _ -> segment width height)
            let cells = CellBuffer(width, height)

            for part in segments do
                cells.Write(part.x, part.y, part.text, part.style) |> ignore

            let cursor =
                if random.Next 3 = 0 then
                    ValueNone
                else
                    ValueSome(struct (random.Next width, random.Next height))

            frame cells cursor
    ]

let private withoutLinks (source: CellBuffer) =
    let copy = CellBuffer(source.Width, source.Height)

    for y = 0 to source.Height - 1 do
        let mutable x = 0

        while x < source.Width do
            let cell = source[x, y]

            copy.Write(x, y, (if cell.Width = 0 then " " else cell.Text), { cell.Style with Link = "" })
            |> ignore

            x <- x + max 1 cell.Width

    copy

let tests =
    testList
        "frame output"
        [
            testList
                "unit"
                [
                    testCase "OSC cursor color changes independently of cells and survives resize"
                    <| fun () ->
                        let plain = frame (CellBuffer(4, 2)) ValueNone

                        let color =
                            { plain with
                                CursorColor = Rgb(1uy, 171uy, 255uy)
                            }

                        for depth in [ TrueColor; Palette256 ] do
                            let render = FrameOutput.render { full with ColorDepth = depth }
                            let set = "\u001b]12;#01ABFF\u001b\\"
                            let reset = "\u001b]112\u001b\\"
                            Expect.stringContains (render ValueNone color) set "initial color"
                            Expect.equal (render (ValueSome plain) color) set "cursor-only change"

                            Expect.equal
                                (render
                                    (ValueSome color)
                                    { color with
                                        CursorColor = Rgb(222uy, 173uy, 190uy)
                                    })
                                "\u001b]12;#DEADBE\u001b\\"
                                "changing presets replaces cursor color"

                            Expect.equal (render (ValueSome color) color) "" "no redundant OSC"
                            Expect.equal (render (ValueSome color) plain) reset "revert"

                            Expect.stringContains
                                (render (ValueSome color) { plain with Cells = CellBuffer(5, 2) })
                                reset
                                "resize preserves cursor history"

                        Expect.equal
                            (FrameOutput.render { full with ColorDepth = Palette16 } (ValueSome plain) color)
                            ""
                            "native cursor at 16 colors"

                        let modes = Collections.Generic.Dictionary<int, ModeSetting>()

                        let leave used =
                            TerminalCapabilities.leaveModes modes false false used

                        Expect.isFalse ((leave false).Contains("\u001b]112")) "plain cleanup"
                        Expect.equal (leave true) (leave false + "\u001b]112\u001b\\") "managed cleanup"

                    testCase "selection metadata stays off the wire while the highlight uses ordinary style diffs"
                    <| fun () ->
                        let plain = written 8 1 [ 0, 0, "中abcd", Style.Default ]
                        let marked = written 8 1 [ 0, 0, "中abcd", Style.Default ]
                        marked.MarkNoSelect(5, 0, 1, 1)
                        marked.MarkSoftWrap(4, 0, 0, 1)
                        let before = frame plain ValueNone
                        let metadata = frame marked ValueNone
                        Expect.equal (FrameOutput.render full (ValueSome before) metadata) "" "metadata emits no bytes"

                        let snapshot = CellSelection.Snapshot marked

                        snapshot.Highlight(
                            marked,
                            struct (1, 0),
                            struct (5, 0),
                            Style.withAttributes TextAttributes.Reverse
                        )

                        let screen = Screen(8, 1)
                        screen.Apply(FrameOutput.render full ValueNone before)
                        screen.Apply(FrameOutput.render full (ValueSome before) metadata)
                        Expect.equal screen[0, 0].Style.Attributes TextAttributes.Reverse "the wide glyph is styled"

                        Expect.equal
                            screen[4, 0].Style.Attributes
                            TextAttributes.Reverse
                            "selected foreground is styled"

                        Expect.equal
                            screen[5, 0].Style.Attributes
                            TextAttributes.None
                            "excluded foreground keeps its style"

                    testCase "only true grapheme continuations join an adjacent terminal cell"
                    <| fun () ->
                        for text in [ "⠿"; "═"; "界"; "a" ] do
                            Expect.isFalse (FrameOutput.joins "e" text) text

                        for previous, text in [ "e", "\u0301"; "👩", "\u200d"; "👩\u200d", "💻"; "🇯", "🇵"; "ᄀ", "ᅡ" ] do
                            Expect.isTrue (FrameOutput.joins previous text) (previous + text)

                    testCase "Kirat Rai vowels join according to the runtime's grapheme boundaries"
                    <| fun () ->
                        let vowel = "\U00016D63"

                        for next in [ vowel; "\U00016D67"; "\U00016D68"; "\U00016D69"; "\U00016D6A" ] do
                            Expect.equal
                                (System.Globalization.StringInfo.GetNextTextElementLength(vowel + next))
                                4
                                "Unicode 16 vowel sequence"

                            Expect.isTrue (FrameOutput.joins vowel next) next

                    testCase "a full frame reproduces every cell, style, link, and the cursor"
                    <| fun () ->
                        let link =
                            { Style.Default with
                                Link = "https://example.com/doc"
                            }

                        let cells =
                            written
                                20
                                3
                                [
                                    0,
                                    0,
                                    "Galatea",
                                    Style.foreground (Indexed 12uy) |> Style.withAttributes TextAttributes.Bold
                                    0, 1, "中文 👍 e\u0301", Style.Default |> Style.withBackground (Rgb(30uy, 37uy, 46uy))
                                    2, 2, "doc", link
                                ]

                        let screen = Screen(20, 3)
                        let next = frame cells (ValueSome(struct (4, 1)))
                        let output = FrameOutput.render full ValueNone next
                        screen.Apply output
                        screen.ShouldShow(next, "full frame")
                        Expect.stringStarts output "\u001b[?2026h" "the frame is one synchronized update"
                        Expect.stringEnds output "\u001b[?2026l" "the synchronized update is closed"

                    testCase "the visible cursor uses the cell foreground without dim on every output path"
                    <| fun () ->
                        let fg = Rgb(220uy, 212uy, 202uy)
                        let style = Style.foreground fg |> Style.withAttributes TextAttributes.Dim
                        let cells = written 6 1 [ 0, 0, "  ", style ]
                        let first = frame cells (ValueSome(struct (0, 0)))
                        let moved = frame cells (ValueSome(struct (1, 0)))
                        let hidden = frame cells ValueNone
                        let prefix = "\u001b[0;38;2;220;212;202m"

                        Expect.stringContains
                            (FrameOutput.render full ValueNone first)
                            (prefix + "\u001b[1;1H\u001b[?25h")
                            "full frame"

                        let cursorOnly = FrameOutput.render full (ValueSome first) moved
                        Expect.stringContains cursorOnly (prefix + "\u001b[1;2H\u001b[?25h") "cursor-only frame"

                        Expect.stringContains
                            (FrameOutput.render full (ValueSome moved) hidden)
                            "\u001b[0m\u001b[?25l"
                            "hiding resets the active color"

                    testCase "an unchanged frame writes nothing"
                    <| fun () ->
                        let cells = written 10 2 [ 0, 0, "same", Style.Default ]
                        let first = frame cells ValueNone
                        let again = frame (written 10 2 [ 0, 0, "same", Style.Default ]) ValueNone
                        Expect.equal (FrameOutput.render full (ValueSome first) again) "" "idle output is empty"

                    testCase "graphics writes match the original terminal bytes across Kitty chunks and Sixel repaints"
                    <| fun () ->
                        let options =
                            { OutputOptions.Conservative with
                                SynchronizedOutput = true
                            }

                        let reset = "\u001b[?2026h\u001b[?25l\u001b[0m\u001b[2J\u001b[?2026l"

                        let overlay =
                            "\u001b[?2026h\u001b[2;3H\u001b[0m界\u001b[0m\u001b[2;3H\u001b[?25h\u001b[?2026l"

                        let placement = "\u001b[2;2H\u001b_Ga=T,f=100,i=42,p=1,c=6,r=2,z=-1,C=1,q=2,m="
                        let st = "\u001b\\"

                        let make format row text (payload: string) =
                            let cells = written 8 3 [ 2, 1, text, Style.Default ]

                            let rect =
                                {
                                    X = 1
                                    Y = row
                                    Width = 6
                                    Height = 2
                                }

                            let painter = Painter(cells, rect, rect)

                            if System.Text.Ascii.IsValid(payload.AsSpan()) then
                                let bytes = System.Buffers.ArrayPool<byte>.Shared.Rent payload.Length

                                let image =
                                    use source = new Galatea.Avatar.CellFrame(6, 2, graphicsFormat = format)
                                    let length = System.Text.Encoding.ASCII.GetBytes(payload.AsSpan(), bytes.AsSpan())
                                    source.SetGraphicsUtf8(bytes, length)
                                    let snapshot = Galatea.Avatar.TerminalFrame.Image source
                                    bytes.AsSpan(0, length).Fill(0uy)
                                    snapshot

                                image.Draw(painter, enableGraphics = true)
                            else
                                painter.PlaceGraphics(42, 0, 0, 6, 2, payload, format)

                            frame cells (ValueSome(struct (2, 1)))

                        let check previous next (expected: string) =
                            let output = FrameOutput.renderFrom options previous Default ValueNone next
                            let bytes = output.WithUtf8(fun buffer size -> buffer.AsSpan(0, size).ToArray())
                            Expect.sequenceEqual bytes (System.Text.Encoding.UTF8.GetBytes expected) "every wire byte"
                            Expect.equal output.Length expected.Length "committed output character count"
                            Expect.equal (FrameOutput.render options previous next) expected "string output"

                        let chunk = String('A', 2048)
                        let middle = st + "\u001b_Gq=2,m=1;"
                        let last = st + "\u001b_Gq=2,m=0;"
                        let splitPair = String('a', 2047) + "🙂"
                        let kitty = make GraphicsFormat.KittyPng 1 "界"

                        for payload, commands in
                            [
                                "A", "0;A"
                                chunk, "0;" + chunk
                                chunk + "b", "1;" + chunk + last + "b"
                                chunk + chunk, "1;" + chunk + last + chunk
                                chunk + chunk + "c", "1;" + chunk + middle + chunk + last + "c"
                                splitPair, "1;" + splitPair.Substring(0, 2048) + last + splitPair.Substring(2048)
                            ] do
                            check ValueNone (kitty payload) (reset + placement + commands + st + overlay)
                            check (ValueSome(kitty payload)) (kitty payload) ""

                        let dcs = "\u001bP0;1;0q\"1;1;4;2#0!4B" + st

                        let sixel row text =
                            make GraphicsFormat.SixelDcs row text dcs

                        let bottom = "\u001b[?8452h\u001b[2;2H" + dcs + "\u001b[?8452l"
                        check ValueNone (sixel 0 "界") (reset + "\u001b[1;2H" + dcs + overlay)
                        check ValueNone (sixel 1 "界") (reset + bottom + overlay)

                        check
                            (ValueSome(kitty chunk))
                            (sixel 1 "界")
                            ("\u001b[?2026h\u001b[?25l\u001b_Ga=d,d=i,i=42,q=2"
                             + st
                             + "\u001b[?2026l"
                             + bottom
                             + overlay)

                        check
                            (ValueSome(sixel 1 "界"))
                            (sixel 1 "")
                            ("\u001b[?25l" + bottom + "\u001b[0m\u001b[2;3H\u001b[?25h")

                    testCase "Kitty output keeps text above the raster and clears removed overlay cells"
                    <| fun () ->
                        let kitty text =
                            let cells = written 8 2 [ 1, 0, text, Style.Default ]

                            cells.Graphics <-
                                ValueSome
                                    {
                                        Id = 42
                                        Format = GraphicsFormat.KittyPng
                                        Column = 0
                                        Row = 0
                                        Columns = 8
                                        Rows = 2
                                        Payload = "image"
                                    }

                            frame cells ValueNone

                        let initial = kitty "visible"
                        let output = FrameOutput.render full ValueNone initial
                        Expect.stringContains output ",z=-1," "Kitty is below text"
                        Expect.stringContains output "visible" "overlaid cells within the placement are written"
                        Expect.isFalse (output.Contains "        ") "transparent cells do not emit spaces"

                        let cleared = FrameOutput.render full (ValueSome initial) (kitty "")
                        Expect.stringContains cleared "       " "removed overlay cells are erased"
                        Expect.isFalse (cleared.Contains "\u001b_G") "a text-only update keeps the placement"

                    testCase "Sixel refresh redraws unchanged text and restores raster where overlay text disappears"
                    <| fun () ->
                        let sixel payload text =
                            let cells = written 8 2 [ 1, 0, text, Style.Default; 1, 1, "keep", Style.Default ]

                            cells.Graphics <-
                                ValueSome
                                    {
                                        Id = 42
                                        Format = GraphicsFormat.SixelDcs
                                        Column = 0
                                        Row = 0
                                        Columns = 8
                                        Rows = 2
                                        Payload = payload
                                    }

                            frame cells ValueNone

                        let first = "\u001bP0;1;0qFIRST\u001b\\"
                        let second = "\u001bP0;1;0qSECOND\u001b\\"

                        let expectOrder (payload: string) (caption: string) (output: string) =
                            let picture = output.IndexOf(payload, StringComparison.Ordinal)
                            let overlay = output.IndexOf(caption, StringComparison.Ordinal)
                            Expect.isTrue (picture >= 0 && overlay > picture) "raster is emitted before its caption"

                        let initial = sixel first "remove"
                        let updated = sixel second "remove"
                        let presented = FrameOutput.render full ValueNone initial
                        expectOrder first "remove" presented
                        let refreshed = FrameOutput.render full (ValueSome initial) updated
                        expectOrder second "remove" refreshed
                        expectOrder second "keep" refreshed

                        let cleared = FrameOutput.render full (ValueSome updated) (sixel second "")
                        expectOrder second "keep" cleared
                        Expect.isFalse (cleared.Contains "remove") "uncovered raster is restored"

                        Expect.isFalse
                            (cleared.Contains "      ")
                            "transparent cells do not paint over the refreshed raster"

                    testCase "a one-cell change writes only that cell"
                    <| fun () ->
                        let before =
                            frame (written 200 60 [ 0, 10, String('x', 200), Style.foreground (Indexed 2uy) ]) ValueNone

                        let changed =
                            written 200 60 [ 0, 10, String('x', 200), Style.foreground (Indexed 2uy) ]

                        changed.Write(12, 10, "y", Style.foreground (Indexed 2uy)) |> ignore
                        let next = frame changed ValueNone
                        let output = FrameOutput.render full (ValueSome before) next
                        let screen = Screen(200, 60)
                        screen.Apply(FrameOutput.render full ValueNone before)
                        screen.Apply output
                        screen.ShouldShow(next, "after one change")

                        Expect.equal
                            output
                            "\u001b[?2026h\u001b[?25l\u001b[11;13H\u001b[0;32my\u001b[0m\u001b[?2026l"
                            "minimal output"

                    testCase "cursor-only updates write cursor style and position without redrawing cells"
                    <| fun () ->
                        let cells = written 10 2 [ 0, 0, "text", Style.Default ]
                        let before = frame cells (ValueSome(struct (0, 0)))
                        let next = frame cells (ValueSome(struct (4, 0)))
                        let options = { full with SynchronizedOutput = false }

                        Expect.equal
                            (FrameOutput.render options (ValueSome before) next)
                            "\u001b[0m\u001b[1;5H\u001b[?25h"
                            "cursor move"

                        Expect.equal
                            (FrameOutput.render options (ValueSome next) (frame cells ValueNone))
                            "\u001b[0m\u001b[?25l"
                            "hiding the cursor"

                    testCase "adjacent cells that would join are separated by a cursor move"
                    <| fun () ->
                        let cells = CellBuffer(6, 1)
                        cells.Write(0, 0, "🇯", Style.Default) |> ignore
                        cells.Write(1, 0, "🇵", Style.Default) |> ignore
                        cells.Write(2, 0, "👍", Style.Default) |> ignore
                        cells.Write(4, 0, "🏽", Style.Default) |> ignore
                        let next = frame cells ValueNone
                        let screen = Screen(6, 1)
                        screen.Apply(FrameOutput.render full ValueNone next)
                        screen.ShouldShow(next, "separate cells stay separate")

                    testCase "color deltas retain attributes and independently restore default colors"
                    <| fun () ->
                        let baseStyle =
                            { Style.Default with
                                Foreground = Rgb(10uy, 20uy, 30uy)
                                Background = Rgb(40uy, 50uy, 60uy)
                                Attributes = TextAttributes.Bold ||| TextAttributes.Underline
                                Underline = UnderlineStyle.Curly
                                UnderlineColor = Indexed 3uy
                                Link = "https://example.test/"
                            }

                        let cells =
                            written
                                5
                                1
                                [
                                    0, 0, "a", baseStyle
                                    1, 0, "b", { baseStyle with Foreground = Default }
                                    2, 0, "c", { baseStyle with Background = Default }
                                    3,
                                    0,
                                    "d",
                                    { baseStyle with
                                        Foreground = Default
                                        Background = Default
                                    }
                                    4, 0, "e", Style.Default
                                ]

                        let next = frame cells ValueNone
                        let output = FrameOutput.render full ValueNone next
                        let screen = Screen(5, 1)
                        screen.Apply output
                        screen.ShouldShow(next, "colors change without losing attributes or links")
                        Expect.stringContains output "\u001b[39mb" "foreground alone returns to default"
                        Expect.stringContains output "\u001b[38;2;10;20;30;49mc" "background returns independently"

                    testCase "palette terminals receive the nearest indexed colors"
                    <| fun () ->
                        Expect.equal (ColorPalette.to256 (255uy, 0uy, 0uy)) 196uy "pure red is in the color cube"
                        Expect.equal (ColorPalette.to256 (128uy, 128uy, 128uy)) 244uy "gray uses the gray ramp"
                        Expect.equal (ColorPalette.to16 (250uy, 10uy, 10uy)) 9uy "bright red"
                        Expect.equal (ColorPalette.to16 (0uy, 0uy, 0uy)) 0uy "black"

                        let cells = written 4 1 [ 0, 0, "r", Style.foreground (Rgb(255uy, 0uy, 0uy)) ]
                        let next = frame cells ValueNone

                        Expect.stringContains
                            (FrameOutput.render { full with ColorDepth = Palette256 } ValueNone next)
                            "\u001b[0;38;5;196mr"
                            "256-color output"

                        Expect.stringContains
                            (FrameOutput.render { full with ColorDepth = Palette16 } ValueNone next)
                            "\u001b[0;91mr"
                            "16-color output"

                    testCase "unsafe or disabled links are not emitted"
                    <| fun () ->
                        let unsafe =
                            { Style.Default with
                                Link = "https://bad.example/\u001b]0;title\u0007"
                            }

                        let cells = written 4 1 [ 0, 0, "x", unsafe ]
                        let output = FrameOutput.render full ValueNone (frame cells ValueNone)
                        Expect.isFalse (output.Contains "]8;;") "a link with control characters is dropped"

                        let safe =
                            written
                                4
                                1
                                [
                                    0,
                                    0,
                                    "x",
                                    { Style.Default with
                                        Link = "https://example.com"
                                    }
                                ]

                        let disabled =
                            FrameOutput.render { full with Hyperlinks = false } ValueNone (frame safe ValueNone)

                        Expect.isFalse (disabled.Contains "]8;;") "links are off without terminal support"

                    testCase "every frame in a random sequence reaches exactly its cells"
                    <| fun () ->
                        let mutable previous = ValueNone
                        let mutable screen = Screen(1, 1)

                        for index, next in randomFrames 20260926 600 |> List.indexed do
                            let resized =
                                match previous with
                                | ValueSome(frame: Frame) ->
                                    frame.Cells.Width <> next.Cells.Width || frame.Cells.Height <> next.Cells.Height
                                | ValueNone -> true

                            if resized then
                                screen <- Screen(next.Cells.Width, next.Cells.Height)

                            screen.Apply(FrameOutput.render full previous next)

                            let expected =
                                { next with
                                    Cells = withoutLinks next.Cells
                                }

                            // Links are compared separately: unsafe ones are dropped by design.
                            let visible = Screen(next.Cells.Width, next.Cells.Height)
                            visible.Apply(FrameOutput.render { full with Hyperlinks = false } ValueNone next)
                            visible.ShouldShow(expected, $"frame {index} drawn from scratch")

                            for y = 0 to next.Cells.Height - 1 do
                                for x = 0 to next.Cells.Width - 1 do
                                    let cell = next.Cells[x, y]
                                    let shown = screen[x, y]

                                    let link =
                                        if cell.Style.Link.Contains '\u001b' then
                                            ""
                                        else
                                            cell.Style.Link

                                    let wanted =
                                        { cell with
                                            Style = { cell.Style with Link = link }
                                        }

                                    if canonical shown <> canonical wanted then
                                        failtestf "frame %d: cell (%d, %d) shows %O, expected %O" index x y shown wanted

                            match next.Cursor with
                            | ValueSome position ->
                                Expect.isTrue screen.CursorVisible $"frame {index}: cursor is visible"
                                Expect.equal screen.Cursor position $"frame {index}: cursor position"
                            | ValueNone -> Expect.isFalse screen.CursorVisible $"frame {index}: cursor is hidden"

                            previous <- ValueSome next
                ]
        ]
