module Galatea.Terminal.CellTests

open Expecto
open Galatea.Terminal

let private row (buffer: CellBuffer) y =
    [ for x in 0 .. buffer.Width - 1 -> buffer[x, y].Text, buffer[x, y].Width ]

let tests =
    testList
        "cells"
        [ testList
              "unit"
              [ testCase "prepared glyphs preserve cell invariants and sanitize controls"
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
                        { Id = 42
                          Format = GraphicsFormat.KittyPng
                          Column = 0
                          Row = 0
                          Columns = 5
                          Rows = 2
                          Payload = "image" }

                    buffer.Graphics <- ValueSome placement
                    buffer.DimRect(-1, 1, 7, 1, Rgb(10uy, 30uy, 50uy), 0.5)
                    Expect.equal buffer.Graphics (ValueSome placement) "graphics remain attached"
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

                    Expect.equal buffer[0, 1].Style.Background (Indexed 1uy) "explicit UI accents override the scrim"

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
                        [ "a", 1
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
                          "\t", 1 ] do
                        Expect.equal (TextWidth.measure text) expected $"width of %A{text}"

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
                    Expect.equal (buffer.Write(0, 5, "outside", Style.Default)) 4 "rows outside the buffer draw nothing"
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
                    Expect.equal buffer[3, 1].Style Style.Default "the fill stops at its right edge" ] ]
