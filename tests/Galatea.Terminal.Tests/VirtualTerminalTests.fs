module Galatea.Terminal.VirtualTerminalTests

open System
open System.Text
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

let tests =
    testList
        "virtual terminal"
        [
            testList
                "unit"
                [
                    testCase "virtual IME text inherits the frame cursor foreground"
                    <| fun () ->
                        let terminal = VirtualTerminal(8, 2)
                        let cells = CellBuffer(8, 2)
                        let foreground = Rgb(230uy, 220uy, 200uy)
                        let style = Style.foreground foreground |> Style.withAttributes TextAttributes.Dim
                        cells.Fill(0, 0, 8, 2, style)

                        let first =
                            {
                                Cells = cells
                                CursorColor = Default
                                Cursor = ValueSome(struct (0, 0))
                            }

                        let moved =
                            { first with
                                Cursor = ValueSome(struct (2, 1))
                            }

                        terminal.Apply(FrameOutput.render full ValueNone first)
                        terminal.Apply(FrameOutput.render full (ValueSome first) moved)
                        terminal.Apply "拼音"
                        Expect.equal terminal[2, 1].Text "拼" "preedit appears at the updated hardware cursor"
                        Expect.equal terminal[2, 1].Style.Foreground foreground "preedit inherits the editor foreground"
                        Expect.equal terminal[2, 1].Style.Attributes TextAttributes.None "preedit remains undimmed"

                    testCase "printing wraps after the last column and scrolls at the bottom"
                    <| fun () ->
                        let terminal = VirtualTerminal(4, 2)
                        terminal.Apply "abcdefghij"
                        Expect.equal (terminal.RowText 0) "efgh" "the first row scrolled away"
                        Expect.equal (terminal.RowText 1) "ij  " "text continues on the next row"
                        Expect.equal terminal.Cursor (struct (2, 1)) "cursor after the text"

                    testCase "wide characters, cursor moves, and erasing follow terminal rules"
                    <| fun () ->
                        let terminal = VirtualTerminal(6, 2)
                        terminal.Apply "中文ab\u001b[1;2Hx\u001b[2;1H\u001b[31mred\u001b[0m\u001b[K"

                        Expect.equal
                            (terminal.RowText 0)
                            " x文ab"
                            "overwriting half of a wide character clears the other half"

                        Expect.equal (terminal.RowText 1) "red   " "erase to end of line"
                        Expect.equal terminal[0, 1].Style.Foreground (Indexed 1uy) "SGR color"

                    testCase "the alternate screen, modes, keyboard flags, and clipboard are tracked"
                    <| fun () ->
                        let terminal = VirtualTerminal(10, 2)
                        terminal.Apply "main"
                        terminal.Apply "\u001b[?1049h\u001b[?2004h\u001b[?1006h\u001b[>5u\u001b[?25l\u001b[Halt"
                        Expect.isTrue terminal.AlternateScreen "alternate screen"
                        Expect.equal (terminal.RowText 0) "alt       " "alternate content"
                        Expect.isTrue (terminal.ModeEnabled 2004) "bracketed paste mode"
                        Expect.equal terminal.KeyboardFlags 5 "pushed keyboard flags"
                        Expect.isFalse terminal.CursorVisible "hidden cursor"
                        let payload = Convert.ToBase64String(Encoding.UTF8.GetBytes "复制")
                        terminal.Apply("\u001b]52;c;" + payload + "\u001b\\\u001b]11;?\u001b\\")
                        Expect.equal terminal.Clipboard [ "复制" ] "OSC 52 clipboard"
                        Expect.contains terminal.Queries "OSC 11" "background query"
                        terminal.Apply "\u001b[<u\u001b[?2004l\u001b[?1049l\u001b[?25h"
                        Expect.isFalse terminal.AlternateScreen "back on the main screen"
                        Expect.equal (terminal.RowText 0) "main      " "main content is restored"
                        Expect.equal terminal.KeyboardFlags 0 "keyboard flags popped"

                    testCase "output split inside sequences and characters applies once complete"
                    <| fun () ->
                        let terminal = VirtualTerminal(8, 1)
                        let bytes = Encoding.UTF8.GetBytes "\u001b[1;3H中\u001b[0;1mX"

                        for value in bytes do
                            terminal.Write(ReadOnlySpan [| value |])

                        Expect.equal (terminal.RowText 0) "  中X   " "applied as one"

                        Expect.isTrue
                            ((terminal[4, 0].Style.Attributes &&& TextAttributes.Bold = TextAttributes.Bold))
                            "bold X"

                    testCase "clusters continued by a later print join the previous cell"
                    <| fun () ->
                        let terminal = VirtualTerminal(6, 1)
                        terminal.Apply "👍"
                        terminal.Apply "🏽x"
                        Expect.equal terminal[0, 0].Text "👍🏽" "the modifier joins the emoji"
                        Expect.equal (terminal.RowText 0) "👍🏽x   " "the next character follows the joined cell"

                    testCase "renderer output reproduces every random frame"
                    <| fun () ->
                        let mutable previous = ValueNone
                        let mutable terminal = VirtualTerminal(1, 1)

                        for index, next in FrameOutputTests.randomFrames 7 400 |> List.indexed do
                            match previous with
                            | ValueSome(frame: Frame) when
                                frame.Cells.Width = next.Cells.Width && frame.Cells.Height = next.Cells.Height
                                ->
                                ()
                            | _ -> terminal <- VirtualTerminal(next.Cells.Width, next.Cells.Height)

                            terminal.Apply(FrameOutput.render full previous next)

                            for y = 0 to next.Cells.Height - 1 do
                                for x = 0 to next.Cells.Width - 1 do
                                    let cell = next.Cells[x, y]

                                    let link =
                                        if cell.Style.Link.Contains '\u001b' then
                                            ""
                                        else
                                            cell.Style.Link

                                    let expected =
                                        canonical
                                            { cell with
                                                Style = { cell.Style with Link = link }
                                            }

                                    let actual = canonical terminal[x, y]

                                    if actual <> expected then
                                        failtestf "frame %d: (%d, %d) shows %O, expected %O" index x y actual expected

                            previous <- ValueSome next
                ]
        ]
