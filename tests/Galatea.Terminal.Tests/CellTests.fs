module Galatea.Terminal.CellTests

open Expecto
open Galatea.Terminal

let private softWrapped (cell: Cell) = ValueOption.isSome cell.SoftWrap

let private row (buffer: CellBuffer) y =
    [ for x in 0 .. buffer.Width - 1 -> buffer[x, y].Text, buffer[x, y].Width ]

let tests =
    testList
        "cells"
        [
            testList
                "unit"
                [
                    testCase "editor fills keep backdrop background and replace glyph, foreground and attributes"
                    <| fun () ->
                        let buffer = CellBuffer(5, 1)
                        let background = Rgb(31uy, 28uy, 36uy)

                        let backdrop =
                            { Style.Default with
                                Foreground = Indexed 8uy
                                Background = background
                                Attributes = TextAttributes.Dim
                            }

                        buffer.Write(0, 0, "中影", backdrop) |> ignore
                        buffer.CaptureBackdrop()
                        let text = Style.foreground (Indexed 15uy)
                        buffer.FillEditor(0, 0, 3, 1, text)

                        for x in 0..2 do
                            let cell = buffer[x, 0]
                            Expect.equal cell.Text " " "the editor clears avatar glyphs"

                            Expect.equal
                                cell.Style
                                (Style.withBackground background text)
                                "only the backdrop background is inherited"

                        buffer.Fill(0, 0, 2, 1, Style.Default)
                        Expect.equal buffer[0, 0].Text "中" "other transparent controls keep the backdrop glyph"
                        Expect.equal buffer[0, 0].Style backdrop "the ordinary fill keeps its original style"

                    testCase "frame selection is inclusive, directional, grapheme aware and trims physical padding"
                    <| fun () ->
                        let buffer = CellBuffer(14, 4)
                        buffer.Write(0, 0, "a中 é  ", Style.Default) |> ignore
                        buffer.Write(0, 1, "────", Style.Default, noSelect = true) |> ignore
                        buffer.Write(0, 3, "next item", Style.Default) |> ignore
                        let selection = CellSelection.Snapshot buffer
                        let anchor, endpoint = struct (2, 0), struct (8, 3)
                        let expected = Some "中 e\u0301\n\nnext item"

                        Expect.equal
                            (selection.Extract(anchor, endpoint))
                            expected
                            "forward includes the whole wide glyph"

                        Expect.equal
                            (selection.Extract(endpoint, anchor))
                            expected
                            "reverse gives the same source order"

                        Expect.equal
                            (selection.Extract(anchor, anchor))
                            (Some "中")
                            "a continuation selects one grapheme"

                        Expect.isNone
                            (selection.Extract(struct (0, 1), struct (13, 2)))
                            "decoration and blank rows have no text"

                        let highlight = Style.withAttributes TextAttributes.Reverse
                        selection.Highlight(buffer, anchor, endpoint, highlight)
                        Expect.equal buffer[0, 0].Style Style.Default "the cell before the anchor is untouched"
                        Expect.equal buffer[1, 0].Style (highlight Style.Default) "the wide glyph lead is highlighted"
                        Expect.equal buffer[2, 0].Style (highlight Style.Default) "the continuation is also highlighted"
                        Expect.equal buffer[0, 1].Style Style.Default "decoration is never highlighted"

                        Expect.isTrue
                            (selection.Matches(buffer, anchor, endpoint))
                            "highlight changes only presentation"

                        buffer.Write(1, 0, "文", Style.Default) |> ignore

                        Expect.isFalse
                            (selection.Matches(buffer, anchor, endpoint))
                            "mutation invalidates the selection"

                        Expect.equal
                            (selection.Extract(anchor, endpoint))
                            expected
                            "snapshot survives reuse of the composed buffer"

                    testCase
                        "selection starting in a wrapped margin skips padding and preserves a selectable side column"
                    <| fun () ->
                        let buffer = CellBuffer(12, 2)
                        buffer.Write(4, 0, "first", Style.Default) |> ignore
                        buffer.MarkSoftWrap(8, 0, 4, 0)
                        buffer.Write(11, 0, "│", Style.Default, noSelect = true) |> ignore
                        buffer.Write(4, 1, "second", Style.Default) |> ignore
                        let anchor, endpoint = struct (1, 1), struct (9, 1)
                        let snapshot = CellSelection.Snapshot buffer
                        Expect.equal (snapshot.Extract(anchor, endpoint)) (Some "second") "copy starts at the text"
                        snapshot.Highlight(buffer, anchor, endpoint, Style.withAttributes TextAttributes.Reverse)

                        let selected =
                            [
                                for x in 0..11 do
                                    if buffer[x, 1].Style <> Style.Default then
                                        yield x
                            ]

                        Expect.equal selected [ 4..9 ] "only text is highlighted"

                        buffer.Write(2, 1, "X", Style.Default) |> ignore
                        let withSide = CellSelection.Snapshot buffer

                        Expect.equal
                            (withSide.Extract(anchor, endpoint))
                            (Some " X second")
                            "selected margin contains text"

                    testCase "selection ending on a wide glyph highlights both screen cells"
                    <| fun () ->
                        let buffer = CellBuffer(5, 1)
                        buffer.Write(1, 0, "中", Style.Default) |> ignore
                        let snapshot = CellSelection.Snapshot buffer
                        let selected = Style.withAttributes TextAttributes.Reverse
                        snapshot.Highlight(buffer, struct (1, 0), struct (1, 0), selected)
                        Expect.equal buffer[1, 0].Style (selected Style.Default) "wide lead"
                        Expect.equal buffer[2, 0].Style (selected Style.Default) "wide continuation"
                        Expect.equal buffer[3, 0].Style Style.Default "following space"

                    testCase "wrapped links highlight only their text in padded landscape and portrait cards"
                    <| fun () ->
                        let url = "https://example.test/" + String.replicate 50 "x"
                        let link = { Style.Default with Link = url }

                        for columns, rows, cardWidth, left, top in [ 160, 45, 58, 11, 20; 90, 60, 66, 12, 42 ] do
                            let bounds =
                                {
                                    X = 0
                                    Y = 0
                                    Width = columns
                                    Height = rows
                                }

                            let buffer = CellBuffer(columns, rows)

                            let card =
                                Ui.spans Wrap [ [ Ui.span url link ] ]
                                |> Ui.pad 1 1 0 0
                                |> Ui.border
                                    {
                                        Title = ""
                                        Style = Style.Default
                                        FocusedStyle = None
                                    }
                                |> Ui.fixedWidth cardWidth
                                |> Ui.fixedHeight 4
                                |> Ui.placed left top

                            let tree = UiLayout.arrange UiViewState.Empty "" card bounds bounds

                            UiDraw.draw
                                Theme.Plain
                                UiViewState.Empty
                                ""
                                (System.Collections.Generic.HashSet())
                                ValueNone
                                Style.Default
                                buffer
                                tree
                            |> ignore

                            let snapshot = CellSelection.Snapshot buffer
                            let anchor = struct (left + 2, top + 1)
                            let endpoint = struct (columns - 1, top + 2)
                            Expect.equal (snapshot.Extract(endpoint, anchor)) (Some url) "wrapped link without margins"

                            Expect.isTrue
                                (softWrapped buffer[left + cardWidth - 3, top + 1])
                                "first row ends in a soft wrap"

                            snapshot.Highlight(buffer, endpoint, anchor, Style.withAttributes TextAttributes.Reverse)

                            for y = top + 1 to top + 2 do
                                for x = 0 to columns - 1 do
                                    let cell = buffer[x, y]

                                    Expect.equal
                                        ((cell.Style.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse))
                                        (cell.Style.Link = url)
                                        $"highlight at (%d{x}, %d{y})"

                    testCase "single-row highlighting preserves selected spaces through the last text cell"
                    <| fun () ->
                        let highlight start final =
                            let buffer = CellBuffer(12, 1)
                            buffer.Write(2, 0, "a b", Style.Default) |> ignore
                            let snapshot = CellSelection.Snapshot buffer
                            let a, b = struct (start, 0), struct (final, 0)
                            snapshot.Highlight(buffer, a, b, Style.withAttributes TextAttributes.Reverse)

                            let selected =
                                [
                                    for x in 0..11 do
                                        if
                                            (buffer[x, 0].Style.Attributes &&& TextAttributes.Reverse =
                                                TextAttributes.Reverse)
                                        then
                                            x
                                ]

                            snapshot.Extract(a, b), selected

                        Expect.equal
                            (highlight 1 11)
                            (Some " a b", [ 1..4 ])
                            "explicit leading and internal spaces survive"

                        Expect.equal (highlight 6 11) (None, []) "empty padding has no highlight"

                    testCase "wrapped labels recover word gaps, long paths and hard blank rows"
                    <| fun () ->
                        let bounds = { X = 0; Y = 0; Width = 13; Height = 7 }
                        let buffer = CellBuffer(bounds.Width, bounds.Height)
                        let source = "alpha   beta\n\n/tmp/long_identifier"
                        let element = Ui.wrapped source |> Ui.pad 2 3 0 0 |> Ui.fill
                        let tree = UiLayout.arrange UiViewState.Empty "" element bounds bounds

                        UiDraw.draw
                            Theme.Plain
                            UiViewState.Empty
                            ""
                            (System.Collections.Generic.HashSet())
                            ValueNone
                            Style.Default
                            buffer
                            tree
                        |> ignore

                        let selection = CellSelection.Snapshot buffer
                        Expect.isTrue (softWrapped buffer[9, 0]) "the last source cell carries the soft break"
                        Expect.isFalse (softWrapped buffer[5, 1]) "explicit newline remains a hard break"

                        Expect.equal
                            (selection.Extract(struct (2, 0), struct (7, 5)))
                            (Some "alpha   beta\n\n  /tmp/long_identifier")
                            "spaces and path survive wrapping"

                    testCase "editor snapshot copies soft wraps and real blank lines without the prompt"
                    <| fun () ->
                        let source = "中abcde\n\n123456\nxyz"
                        let bounds = { X = 0; Y = 0; Width = 8; Height = 8 }
                        let buffer = CellBuffer(bounds.Width, bounds.Height)

                        let editor =
                            Ui.editor
                                {
                                    Editor = TextEditor source
                                    OnChange = ignore
                                    Prompt = "> "
                                    PromptStyle = Style.Default
                                    ShowPlaceholderWhenFocused = false
                                    Placeholder = ""
                                    Wrap = true
                                    Multiline = true
                                    MinimumRows = 1
                                    MaximumRows = 8
                                }
                            |> Ui.key "editor"

                        let tree = UiLayout.arrange UiViewState.Empty "editor" editor bounds bounds

                        UiDraw.draw
                            Theme.Plain
                            UiViewState.Empty
                            "editor"
                            (System.Collections.Generic.HashSet())
                            ValueNone
                            Style.Default
                            buffer
                            tree
                        |> ignore

                        let copied = (CellSelection.Snapshot buffer).Extract(struct (0, 0), struct (7, 7))
                        Expect.equal copied (Some source) "wrap and empty editor padding add no extra newline"

                    testCase "masked editor draws one non-selectable cell per grapheme and omits copy metadata"
                    <| fun () ->
                        let source = "A中👨‍👩‍👧é\nZ"
                        let bounds = { X = 0; Y = 0; Width = 4; Height = 2 }
                        let buffer = CellBuffer(bounds.Width, bounds.Height)

                        let editor =
                            Ui.maskedEditor
                                {
                                    Editor = TextEditor(source).SetCursor(0, true)
                                    OnChange = ignore
                                    Prompt = ""
                                    PromptStyle = Style.Default
                                    ShowPlaceholderWhenFocused = false
                                    Placeholder = ""
                                    Wrap = true
                                    Multiline = true
                                    MinimumRows = 1
                                    MaximumRows = 2
                                }
                            |> Ui.key "masked"

                        let tree = UiLayout.arrange UiViewState.Empty "masked" editor bounds bounds

                        UiDraw.draw
                            Theme.Plain
                            UiViewState.Empty
                            "masked"
                            (System.Collections.Generic.HashSet())
                            ValueNone
                            Style.Default
                            buffer
                            tree
                        |> ignore

                        Expect.equal
                            (row buffer 0)
                            (List.replicate 4 ("•", 1))
                            "wide and combined graphemes each take one cell"

                        Expect.equal (row buffer 1) [ "•", 1; "•", 1; " ", 1; " ", 1 ] "line break is masked too"

                        for cell in buffer.RawCells do
                            Expect.isTrue cell.NoSelect "the masked area cannot be selected as frame text"

                        let copied = (CellSelection.Snapshot buffer).Extract(struct (0, 0), struct (3, 1))
                        Expect.isNone copied "frame copy is empty"

                        Expect.isEmpty
                            (UiLayout.controlMetadata UiViewState.Empty tree |> snd)
                            "editor copy is unavailable"

                    testCase "soft wraps preserve leading spaces and non-breaking spaces"
                    <| fun () ->
                        for width, source in [ 3, "  abc"; 2, "a\u00A0b" ] do
                            let bounds =
                                {
                                    X = 0
                                    Y = 0
                                    Width = width
                                    Height = 2
                                }

                            let buffer = CellBuffer(width, bounds.Height)
                            let tree = UiLayout.arrange UiViewState.Empty "" (Ui.wrapped source) bounds bounds

                            UiDraw.draw
                                Theme.Plain
                                UiViewState.Empty
                                ""
                                (System.Collections.Generic.HashSet())
                                ValueNone
                                Style.Default
                                buffer
                                tree
                            |> ignore

                            Expect.equal
                                ((CellSelection.Snapshot buffer).Extract(struct (0, 0), struct (width - 1, 1)))
                                (Some source)
                                "source whitespace survives and physical padding is omitted"

                    testCase "a no-select backdrop and borders leave overlaid foreground text selectable"
                    <| fun () ->
                        for graphics in [ None; Some GraphicsFormat.KittyPng; Some GraphicsFormat.SixelDcs ] do
                            let bounds = { X = 0; Y = 0; Width = 14; Height = 4 }
                            let buffer = CellBuffer(bounds.Width, bounds.Height)

                            let backdrop =
                                Ui.canvas
                                    {
                                        Measure = fun _ -> bounds.Height
                                        Focusable = false
                                        Draw =
                                            fun painter ->
                                                match graphics with
                                                | Some format ->
                                                    painter.PlaceGraphics(
                                                        1,
                                                        0,
                                                        0,
                                                        bounds.Width,
                                                        bounds.Height,
                                                        Ascii "image"B,
                                                        format
                                                    )
                                                | None ->
                                                    for y = 0 to bounds.Height - 1 do
                                                        painter.Write(0, y, "░░░░░░░░░░░░░░", Style.Default) |> ignore
                                    }
                                |> Ui.noSelect
                                |> Ui.fill

                            let foreground =
                                Ui.border
                                    {
                                        Style = Style.Default
                                        FocusedStyle = None
                                        Title = ""
                                    }
                                    (Ui.text "中 UI")
                                |> Ui.fixedWidth 9
                                |> Ui.fixedHeight 3
                                |> Ui.frostedScrim (Rgb(0uy, 0uy, 0uy)) 0.5
                                |> Ui.placed 2 0

                            let root = Ui.layers [ Ui.backdrop backdrop; Ui.layer foreground ]
                            let tree = UiLayout.arrange UiViewState.Empty "" root bounds bounds

                            UiDraw.draw
                                Theme.Plain
                                UiViewState.Empty
                                ""
                                (System.Collections.Generic.HashSet())
                                ValueNone
                                Style.Default
                                buffer
                                tree
                            |> ignore

                            Expect.isTrue buffer[0, 1].NoSelect "stage is decorative"
                            Expect.isTrue buffer[2, 1].NoSelect "border is decorative"
                            Expect.isFalse buffer[3, 1].NoSelect "text clears the stage flag"
                            Expect.isFalse buffer[4, 1].NoSelect "the wide continuation clears it too"

                            let snapshot = CellSelection.Snapshot buffer

                            Expect.equal
                                (snapshot.Extract(struct (0, 0), struct (13, 3)))
                                (Some "中 UI")
                                "only foreground is copied"

                    testCase "excluded avatar animation preserves selections and explicit foreground blank lines"
                    <| fun () ->
                        let bounds = { X = 0; Y = 0; Width = 8; Height = 3 }

                        let backdrop glyph =
                            Ui.canvas
                                {
                                    Measure = fun _ -> bounds.Height
                                    Focusable = false
                                    Draw =
                                        fun painter ->
                                            for y = 0 to bounds.Height - 1 do
                                                painter.Write(0, y, String.replicate bounds.Width glyph, Style.Default)
                                                |> ignore
                                }
                            |> Ui.noSelect
                            |> Ui.fill
                            |> Ui.backdrop

                        let compose glyph =
                            let buffer = CellBuffer(bounds.Width, bounds.Height)
                            let view = Ui.layers [ backdrop glyph; Ui.layer (Ui.wrapped "A\n\nB") ]
                            let tree = UiLayout.arrange UiViewState.Empty "" view bounds bounds

                            UiDraw.draw
                                Theme.Plain
                                UiViewState.Empty
                                ""
                                (System.Collections.Generic.HashSet())
                                ValueNone
                                Style.Default
                                buffer
                                tree
                            |> ignore

                            buffer

                        let before, after = compose "░", compose "中"
                        let anchor, endpoint = struct (0, 0), struct (7, 2)
                        let snapshot = CellSelection.Snapshot before

                        Expect.equal
                            (snapshot.Extract(anchor, endpoint))
                            (Some "A\n\nB")
                            "the blank line survives the backdrop"

                        Expect.isTrue
                            (snapshot.Matches(after, anchor, endpoint))
                            "excluded animation leaves the selection valid"

                        after.Write(2, 2, "new", Style.Default) |> ignore

                        Expect.isFalse
                            (snapshot.Matches(after, anchor, endpoint))
                            "a newly selectable overlay invalidates it"

                    testCase "double-click follows only unbroken soft wraps in both directions"
                    <| fun () ->
                        let url = "https://example.test/path?q=a%20b"
                        let buffer = CellBuffer(18, 6)
                        let chunks = url |> Seq.chunkBySize 10 |> Seq.map System.String |> Seq.toArray

                        for row, chunk in Array.indexed chunks do
                            buffer.Write(3, row + 1, chunk, Style.Default) |> ignore
                            buffer.Write(15, row + 1, "│", Style.Default, noSelect = true) |> ignore

                            if row < chunks.Length - 1 then
                                buffer.MarkSoftWrap(2 + chunk.Length, row + 1, 3, 0)

                        buffer.Write(3, 0, "prefix", Style.Default) |> ignore
                        buffer.MarkSoftWrap(8, 0, 3, 1)
                        buffer.Write(3, 5, "suffix", Style.Default) |> ignore
                        let snapshot = CellSelection.Snapshot buffer
                        let endpoint = struct (2 + (Array.last chunks).Length, chunks.Length)

                        for row in 1 .. chunks.Length do
                            let range = snapshot.WordAt(struct (4, row))
                            Expect.equal range (Some(struct (3, 1), endpoint)) "same full range from every row"
                            Expect.equal (range |> Option.bind snapshot.Extract) (Some url) "exact URL"

                    testCase "a selectable side column interrupts a word across soft wraps"
                    <| fun () ->
                        let buffer = CellBuffer(12, 2)
                        buffer.Write(0, 0, "abcde", Style.Default) |> ignore
                        buffer.MarkSoftWrap(4, 0, 0, 0)
                        buffer.Write(0, 1, "fghij", Style.Default) |> ignore

                        for excluded in [ false; true ] do
                            buffer.Write(6, 0, "SIDE", Style.Default, noSelect = excluded) |> ignore
                            let snapshot = CellSelection.Snapshot buffer

                            for y, separate in [ 0, "abcde"; 1, "fghij" ] do
                                let word = snapshot.WordAt(struct (2, y)) |> Option.bind snapshot.Extract

                                Expect.equal
                                    word
                                    (Some(if excluded then "abcdefghij" else separate))
                                    "word from either row"

                    testCase "frame words preserve path characters and select one CJK grapheme"
                    <| fun () ->
                        let buffer = CellBuffer(30, 1)
                        buffer.Write(0, 0, "/tmp/a_b.fs 中文 hello", Style.Default) |> ignore
                        let snapshot = CellSelection.Snapshot buffer

                        let word x =
                            snapshot.WordAt(struct (x, 0)) |> Option.bind snapshot.Extract

                        Expect.equal (word 7) (Some "/tmp/a_b.fs") "paths and identifiers are one word"
                        Expect.equal (word 13) (Some "中") "a wide continuation selects its CJK grapheme"
                        Expect.isNone (word 11) "blank padding has no word"

                    testCase "prepared glyphs preserve cell invariants and sanitize controls"
                    <| fun () ->
                        for invalid in [ ""; "ab"; "\u200B" ] do
                            Expect.throwsT<System.ArgumentException>
                                (fun () -> PreparedGlyph.Create invalid |> ignore)
                                "one visible grapheme is required"

                        for text in [ "a"; "中"; "e\u0301"; "👩‍💻"; "\u001b" ] do
                            let glyph = PreparedGlyph.Create text

                            for x in -2 .. 5 do
                                let expected, actual = CellBuffer(5, 1), CellBuffer(5, 1)
                                expected.Write(1, 0, "中中", Style.Default) |> ignore
                                actual.Write(1, 0, "中中", Style.Default) |> ignore
                                expected.Write(x, 0, text, Style.Default) |> ignore
                                actual.WriteGlyph(x, 0, glyph, Style.Default)
                                Expect.equal (row actual 0) (row expected 0) "wide overlap and right clipping agree"

                    testCase "DimRect clips, retains graphics and blends the backgrounds of later text and glyphs"
                    <| fun () ->
                        let buffer = CellBuffer(5, 2)
                        let backing = Style.withBackground (Rgb(210uy, 130uy, 90uy)) Style.Default
                        buffer.Fill(0, 0, 4, 2, backing)

                        let placement =
                            {
                                Id = 42
                                Format = GraphicsFormat.KittyPng
                                Column = 0
                                Row = 0
                                Columns = 5
                                Rows = 2
                                Payload = Ascii "image"B
                            }

                        buffer.Raster <- ValueSome placement
                        buffer.DimRect(-1, 1, 7, 1, Rgb(10uy, 30uy, 50uy), 0.5)
                        Expect.equal buffer.Raster (ValueSome placement) "graphics remain attached"
                        Expect.equal buffer[0, 0].Style backing "the rectangle only dims its target row"

                        buffer.Write(0, 1, "ui", Style.Default) |> ignore
                        buffer.WriteGlyph(2, 1, PreparedGlyph.Create "中", Style.Default)
                        let blended = Rgb(110uy, 80uy, 70uy)

                        for x in 0..3 do
                            Expect.equal buffer[x, 1].Style.Background blended "default background inherits the scrim"

                        buffer.Write(4, 1, "x", Style.Default) |> ignore

                        Expect.equal
                            buffer[4, 1].Style.Background
                            (Rgb(10uy, 30uy, 50uy))
                            "Kitty text gains a dark backing tint"

                        buffer.Write(0, 1, "X", Style.withBackground (Indexed 1uy) Style.Default)
                        |> ignore

                        Expect.equal
                            buffer[0, 1].Style.Background
                            (Indexed 1uy)
                            "explicit UI accents override the scrim"

                    testCase "overlapping scrims use the strongest amount while preserving newly written ink"
                    <| fun () ->
                        let buffer = CellBuffer(5, 1)
                        let gray value = Rgb(value, value, value)
                        let style = Style.foreground (gray 200uy) |> Style.withBackground (gray 100uy)
                        buffer.Write(0, 0, "abcde", style) |> ignore
                        buffer.CaptureBackdrop()

                        buffer.DimRect(0, 0, 4, 1, gray 0uy, 0.6)
                        buffer.Write(2, 0, "X", Style.foreground (gray 150uy)) |> ignore
                        buffer.DimRect(1, 0, 3, 1, gray 0uy, 0.6)

                        Expect.equal buffer[1, 0].Style.Foreground (gray 80uy) "equal overlap dims once"
                        Expect.equal buffer[2, 0].Style.Foreground (gray 60uy) "new foreground is dimmed once"
                        Expect.equal buffer[2, 0].Style.Background (gray 40uy) "inherited background is dimmed once"

                        buffer.DimRect(2, 0, 3, 1, gray 0uy, 0.8)
                        buffer.DimRect(3, 0, 2, 1, gray 0uy, 0.2)
                        Expect.equal buffer[2, 0].Style.Foreground (gray 30uy) "stronger scrim starts from new ink"
                        Expect.equal buffer[3, 0].Style.Foreground (gray 40uy) "weaker scrim cannot compound"

                        buffer.Fill(2, 0, 1, 1, Style.Default)
                        Expect.equal buffer[2, 0].Text "c" "transparent fill restores the original backdrop glyph"

                        Expect.equal
                            buffer[2, 0].Style.Background
                            (gray 20uy)
                            "restored backdrop uses the strongest scrim"

                    testCase "restoring a clipped backdrop fill keeps complete graphemes"
                    <| fun () ->
                        let buffer = CellBuffer(6, 1)
                        buffer.Write(0, 0, "中文国", Style.Default) |> ignore
                        buffer.CaptureBackdrop()
                        buffer.Write(0, 0, "123456", Style.Default) |> ignore

                        buffer.Fill(1, 0, 4, 1, Style.Default)

                        Expect.equal
                            (row buffer 0)
                            [ "1", 1; " ", 1; "文", 2; "", 0; " ", 1; "6", 1 ]
                            "clipping leaves spaces at both boundaries and restores the complete center glyph"

                    testCase "prepared glyph painting clips both wide halves"
                    <| fun () ->
                        let buffer = CellBuffer(6, 1)

                        let painter =
                            Painter(
                                buffer,
                                { X = 0; Y = 0; Width = 6; Height = 1 },
                                { X = 1; Y = 0; Width = 3; Height = 1 }
                            )

                        buffer.Write(0, 0, "abcdef", Style.Default) |> ignore
                        let glyph = PreparedGlyph.Create "中"
                        painter.WriteGlyph(0, 0, glyph, Style.Default)
                        painter.WriteGlyph(3, 0, glyph, Style.Default)
                        Expect.equal (buffer.RowText 0) "a c ef" "only the visible halves become spaces"
                        painter.WriteGlyph(1, 0, glyph, Style.Default)

                        Expect.equal
                            (row buffer 0)
                            [ "a", 1; "中", 2; "", 0; " ", 1; "e", 1; "f", 1 ]
                            "a complete glyph is preserved"

                    testCase "width follows grapheme clusters as grapheme-aware terminals draw them"
                    <| fun () ->
                        for text, expected in
                            [
                                "a", 1
                                "中", 2
                                "한", 2
                                "👍", 2
                                "👍🏽", 2
                                "👨‍👩‍👧", 2
                                "🇯🇵", 2
                                "🇯", 1
                                "☀", 1
                                "\u2600\uFE0F", 2
                                "1\uFE0F\u20E3", 2
                                "e\u0301", 1
                                "\u200B", 0
                                "\u202E", 0
                                "\u001b", 1
                                "\t", 1
                            ] do
                            Expect.equal (TextWidth.measure text) expected $"width of {text}"

                        Expect.equal (TextWidth.measure "a中👍e\u0301🇯🇵") 8 "a string sums its clusters"

                        Expect.equal
                            (TextWidth.clusters "e\u0301👨‍👩‍👧x"
                             |> Seq.map (fun struct (_, length) -> length)
                             |> List.ofSeq)
                            [ 2; 8; 1 ]
                            "clusters keep combining marks and joined emoji together"

                    testCase "control characters are drawn as visible pictures"
                    <| fun () ->
                        let buffer = CellBuffer(8, 1)
                        let ending = buffer.Write(0, 0, "a\u001b[2Jb\u007f\u0085", Style.Default)
                        Expect.equal (buffer.RowText 0) "a␛[2Jb␡�" "no control character reaches a cell"
                        Expect.equal ending 8 "each picture takes one column"

                    testCase "wide characters never split at the right edge or when overwritten"
                    <| fun () ->
                        let buffer = CellBuffer(5, 1)
                        let ending = buffer.Write(0, 0, "ab中文", Style.Default)

                        Expect.equal
                            (row buffer 0)
                            [ "a", 1; "b", 1; "中", 2; "", 0; " ", 1 ]
                            "the second wide character does not fit"

                        Expect.equal ending 5 "a clipped write stops at the edge"

                        buffer.Write(3, 0, "x", Style.Default) |> ignore

                        Expect.equal
                            (row buffer 0)
                            [ "a", 1; "b", 1; " ", 1; "x", 1; " ", 1 ]
                            "overwriting the right half clears the left"

                        buffer.Write(1, 0, "文", Style.Default) |> ignore
                        buffer.Write(1, 0, "y", Style.Default) |> ignore

                        Expect.equal
                            (row buffer 0)
                            [ "a", 1; "y", 1; " ", 1; "x", 1; " ", 1 ]
                            "overwriting the left half clears the right"

                        buffer.Write(0, 0, "中", Style.Default) |> ignore

                        Expect.equal
                            (row buffer 0)
                            [ "中", 2; "", 0; " ", 1; "x", 1; " ", 1 ]
                            "a wide write releases the cell it covers"

                    testCase "writes clip on the left for horizontal scrolling and ignore zero-width clusters"
                    <| fun () ->
                        let buffer = CellBuffer(4, 1)
                        let ending = buffer.Write(-1, 0, "中ab\u200Bc", Style.Default)

                        Expect.equal
                            (row buffer 0)
                            [ " ", 1; "a", 1; "b", 1; "c", 1 ]
                            "the visible half of a wide character is a space"

                        Expect.equal ending 4 "clipped columns still count"

                        Expect.equal
                            (buffer.Write(0, 5, "outside", Style.Default))
                            4
                            "rows outside the buffer draw nothing"

                        Expect.equal (buffer.RowText 0) " abc" "an outside write leaves the buffer unchanged"

                    testCase "fill paints a surface without leaving half of a wide character"
                    <| fun () ->
                        let surface = Style.Default |> Style.withBackground (Rgb(30uy, 37uy, 46uy))
                        let buffer = CellBuffer(4, 2)
                        buffer.Write(0, 0, "中中", Style.Default) |> ignore
                        buffer.Fill(1, 0, 2, 5, surface)
                        Expect.equal (buffer.RowText 0) "    " "both wide characters are released"
                        Expect.equal buffer[0, 0].Style Style.Default "the left half outside the fill keeps its style"
                        Expect.equal buffer[1, 1].Style surface "the fill covers the next row"
                        Expect.equal buffer[3, 1].Style Style.Default "the fill stops at its right edge"
                ]
        ]
