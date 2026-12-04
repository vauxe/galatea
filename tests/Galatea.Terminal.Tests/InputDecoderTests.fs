module Galatea.Terminal.InputDecoderTests

open System
open System.Text
open Expecto
open Galatea.Terminal

let private decode (text: string) =
    let decoder = InputDecoder()
    decoder.Feed(Encoding.UTF8.GetBytes(text).AsSpan()) @ decoder.Flush()

/// Feeding one byte at a time must give the same events as one chunk, apart
/// from printable runs, which may arrive in pieces.
let private decodeBytewise (text: string) =
    let decoder = InputDecoder()

    [
        for value in Encoding.UTF8.GetBytes text do
            yield! decoder.Feed(ReadOnlySpan [| value |])
        yield! decoder.Flush()
    ]

let private joinText events =
    events
    |> List.fold
        (fun state event ->
            match state, event with
            | TextInput previous :: rest, TextInput next -> TextInput(previous + next) :: rest
            | _ -> event :: state)
        []
    |> List.rev

let private press key modifiers =
    KeyInput { Key = key; Modifiers = modifiers }

let tests =
    testList
        "input decoder"
        [
            testList
                "unit"
                [
                    testCase "overlong fragmented CSI is discarded through its terminator"
                    <| fun () ->
                        let decoder = InputDecoder()

                        let feed (text: string) =
                            decoder.Feed(Encoding.UTF8.GetBytes(text).AsSpan())

                        Expect.isEmpty (feed ("\u001b[" + String('1', 300))) "no parameters become text"
                        Expect.isEmpty (feed "23;4") "the remaining parameters are discarded"

                        Expect.equal
                            (feed "Aok")
                            [ TextInput "ok" ]
                            "the terminator is discarded and ordinary input resumes"

                        Expect.isEmpty (decoder.Flush()) "no replay remains"

                        Expect.equal
                            (decode "\u001b[")
                            [ press (Key.Character "[") Modifiers.Alt ]
                            "short Alt+[ is preserved"

                    testCase "invalid UTF-8 leads do not hold subsequent input"
                    <| fun () ->
                        for lead in [ 0xC0uy; 0xC1uy; 0xF5uy; 0xF6uy; 0xFFuy ] do
                            let decoder = InputDecoder()

                            Expect.equal
                                (decoder.Feed(ReadOnlySpan [| lead |]))
                                [ TextInput "�" ]
                                "invalid lead is complete"

                            Expect.equal
                                (decoder.Feed(ReadOnlySpan [| byte 'x' |]))
                                [ TextInput "x" ]
                                "next key is immediate"

                    testCase "text, controls, and legacy key sequences decode to keys"
                    <| fun () ->
                        let events =
                            decode
                                "ab中👍\r\t\u007f\u0003\u001f\u001b[A\u001b[1;5C\u001bOH\u001b[3~\u001b[5;2~\u001b[Z\u001b[15~"

                        Expect.equal
                            events
                            [
                                TextInput "ab中👍"
                                press Key.Enter Modifiers.None
                                press Key.Tab Modifiers.None
                                press Key.Backspace Modifiers.None
                                press (Key.Character "C") Modifiers.Ctrl
                                press (Key.Character "_") Modifiers.Ctrl
                                press Key.Up Modifiers.None
                                press Key.Right Modifiers.Ctrl
                                press Key.Home Modifiers.None
                                press Key.Delete Modifiers.None
                                press Key.PageUp Modifiers.Shift
                                press Key.Tab Modifiers.Shift
                                press (Key.Function 5) Modifiers.None
                            ]
                            "decoded events"

                    testCase "a lone Escape waits for more input, then becomes the Escape key"
                    <| fun () ->
                        let decoder = InputDecoder()
                        Expect.equal (decoder.Feed(ReadOnlySpan [| 0x1buy |])) [] "an Escape alone is ambiguous"
                        Expect.isTrue decoder.HasAmbiguousEscape "a lone Escape needs a quiet-period timer"

                        Expect.equal
                            (decoder.Flush())
                            [ press Key.Escape Modifiers.None ]
                            "the quiet period resolves it"

                        Expect.equal
                            (decoder.Feed(Encoding.UTF8.GetBytes("\u001b").AsSpan())
                             @ decoder.Feed(Encoding.UTF8.GetBytes("[B").AsSpan()))
                            [ press Key.Down Modifiers.None ]
                            "a sequence split across reads is one key"

                        Expect.equal
                            (decode "\u001bx\u001b\r")
                            [ press (Key.Character "X") Modifiers.Alt; press Key.Enter Modifiers.Alt ]
                            "Alt keys"

                    testCase "Alt+[ and Alt+O resolve after a quiet period instead of absorbing the next key"
                    <| fun () ->
                        for introducer, expected in [ '[', "["; 'O', "O" ] do
                            let decoder = InputDecoder()

                            Expect.equal
                                (decoder.Feed(ReadOnlySpan [| 0x1buy; byte introducer |]))
                                []
                                "the prefix is ambiguous with a sequence"

                            Expect.isTrue decoder.HasAmbiguousEscape "the prefix needs a quiet-period timer"

                            Expect.equal
                                (decoder.Flush())
                                [ press (Key.Character expected) Modifiers.Alt ]
                                "the quiet period resolves the Alt key"

                            Expect.equal
                                (decoder.Feed(Encoding.UTF8.GetBytes("A").AsSpan()))
                                [ TextInput "A" ]
                                "the next key stays a separate key"

                        let partial = InputDecoder()
                        partial.Feed(Encoding.UTF8.GetBytes("\u001b[1;").AsSpan()) |> ignore

                        Expect.isFalse
                            partial.HasAmbiguousEscape
                            "a partial sequence with parameters waits for its bytes"

                        let utf8 = InputDecoder()
                        utf8.Feed(ReadOnlySpan [| 0xe4uy |]) |> ignore
                        Expect.isFalse utf8.HasAmbiguousEscape "a split UTF-8 character waits for its bytes"

                    testCase "enhanced keyboard reports distinguish modified Enter and keep typed text as text"
                    <| fun () ->
                        Expect.equal
                            (decode
                                "\u001b[13;2u\u001b[97;5u\u001b[27u\u001b[97u\u001b[49:33;2u\u001b[27;2;13~\u001b[97;1:3u")
                            [
                                press Key.Enter Modifiers.Shift
                                press (Key.Character "A") Modifiers.Ctrl
                                press Key.Escape Modifiers.None
                                TextInput "a"
                                TextInput "!"
                                press Key.Enter Modifiers.Shift
                            ]
                            "kitty and modifyOtherKeys forms; key release is ignored"

                        Expect.equal (decode "\u001b[128512u") [ TextInput "😀" ] "non-BMP typed text"

                    testCase "shifted alternate codepoints preserve shortcut modifiers"
                    <| fun () ->
                        Expect.equal
                            (decode "\u001b[99:67;6u\u001b[115:83;6u")
                            [
                                press (Key.Character "C") (Modifiers.Ctrl ||| Modifiers.Shift)
                                press (Key.Character "S") (Modifiers.Ctrl ||| Modifiers.Shift)
                            ]
                            "neither interrupt nor save"

                    testCase "Option shortcuts use explicit modifiers and the reported base layout"
                    <| fun () ->
                        for sequence, expected in
                            [
                                "\u001b[8730::118;3u", [ press (Key.Character "V") Modifiers.Alt ]
                                "\u001b[8730;3u", [ press (Key.Character "V") Modifiers.Alt ]
                                "\u001b√", [ press (Key.Character "V") Modifiers.Alt ]
                                "\u001b[960::112;3u", [ press (Key.Character "P") Modifiers.Alt ]
                                "\u001bπ", [ press (Key.Character "P") Modifiers.Alt ]
                                "\u001b[1092:1060:97;6u",
                                [ press (Key.Character "A") (Modifiers.Ctrl ||| Modifiers.Shift) ]
                                "\u001b[1092::97;1u", [ TextInput "ф" ]
                                "\u001b[118;3:3u", []
                                "\u001b[200~√\u001b[201~", [ Paste "√" ]
                                "π", [ TextInput "π" ]
                            ] do
                            Expect.equal (decode sequence) expected sequence

                    testCase "mouse reports decode button, action, position, and modifiers"
                    <| fun () ->
                        Expect.equal
                            (decode
                                "\u001b[<0;5;10M\u001b[<32;6;10M\u001b[<0;6;10m\u001b[<64;1;1M\u001b[<65;1;1M\u001b[<18;3;4M\u001b[<35;7;8M")
                            [
                                MouseInput
                                    {
                                        Button = Left
                                        Action = Press
                                        Column = 4
                                        Row = 9
                                        Modifiers = Modifiers.None
                                    }
                                MouseInput
                                    {
                                        Button = Left
                                        Action = Drag
                                        Column = 5
                                        Row = 9
                                        Modifiers = Modifiers.None
                                    }
                                MouseInput
                                    {
                                        Button = Left
                                        Action = Release
                                        Column = 5
                                        Row = 9
                                        Modifiers = Modifiers.None
                                    }
                                MouseInput
                                    {
                                        Button = WheelUp
                                        Action = Press
                                        Column = 0
                                        Row = 0
                                        Modifiers = Modifiers.None
                                    }
                                MouseInput
                                    {
                                        Button = WheelDown
                                        Action = Press
                                        Column = 0
                                        Row = 0
                                        Modifiers = Modifiers.None
                                    }
                                MouseInput
                                    {
                                        Button = Right
                                        Action = Press
                                        Column = 2
                                        Row = 3
                                        Modifiers = Modifiers.Ctrl
                                    }
                                MouseInput
                                    {
                                        Button = NoButton
                                        Action = Move
                                        Column = 6
                                        Row = 7
                                        Modifiers = Modifiers.None
                                    }
                            ]
                            "SGR mouse"

                    testCase "SGR no-button reports release while motion and horizontal wheel keep their actions"
                    <| fun () ->
                        for code, button, action, modifiers in
                            [
                                3, NoButton, Release, Modifiers.None
                                96, WheelUp, Press, Modifiers.None
                                97, WheelDown, Press, Modifiers.None
                                100, WheelUp, Press, Modifiers.Shift
                                31, NoButton, Release, (Modifiers.Shift ||| Modifiers.Alt ||| Modifiers.Ctrl)
                                35, NoButton, Move, Modifiers.None
                                67, WheelRight, Press, Modifiers.None
                            ] do
                            Expect.equal
                                (decode (sprintf "\u001b[<%d;5;10M" code))
                                [
                                    MouseInput
                                        {
                                            Button = button
                                            Action = action
                                            Column = 4
                                            Row = 9
                                            Modifiers = modifiers
                                        }
                                ]
                                "uppercase SGR action"

                    testCase "bracketed paste is literal text, including escape bytes and split markers"
                    <| fun () ->
                        let content = "line 1\r\n\u001b[A 中文🙂 \u001b[201 not end"
                        let input = "x\u001b[200~" + content + "\u001b[201~y"
                        Expect.equal (decode input) [ TextInput "x"; Paste content; TextInput "y" ] "one chunk"

                        Expect.equal
                            (decodeBytewise input |> joinText)
                            [ TextInput "x"; Paste content; TextInput "y" ]
                            "byte by byte"

                    testCase "terminal replies decode colors, keyboard flags, modes, and attributes"
                    <| fun () ->
                        Expect.equal
                            (decode
                                "\u001b]11;rgb:1e1e/2525/2e2e\u001b\\\u001b]10;rgb:ff/ee/dd\u0007\u001b[?1u\u001b[?2026;2$y\u001b_Gi=31;OK\u001b\\\u001b_Gi=42;OK\u001b\\\u001b[6;20;10t\u001b[?62;4;22c\u001bP>|Ghostty 1.2\u001b\\\u001b[I\u001b[O")
                            [
                                Reply(ColorReport(TerminalColor.Background, 30uy, 37uy, 46uy))
                                Reply(ColorReport(TerminalColor.Foreground, 255uy, 238uy, 221uy))
                                Reply(KeyboardFlags 1)
                                Reply(ModeReport(2026, ModeSetting.Disabled))
                                Reply KittyGraphicsSupported
                                Reply(CellPixelSize(10, 20))
                                Reply(DeviceAttributes "62;4;22")
                                Reply(TerminalName "Ghostty 1.2")
                                FocusChange true
                                FocusChange false
                            ]
                            "replies swallow non-probe Kitty APC acks without leaking text"

                        Expect.equal
                            (decode "\u001b[6;0;10t\u001b[6;999;10t")
                            []
                            "out-of-range cell pixel reports are ignored"

                        Expect.equal
                            (decode "\u001b[?997;1nA\u001b[?997;2n")
                            [ Reply(ColorSchemeChanged 1); TextInput "A"; Reply(ColorSchemeChanged 2) ]
                            "color scheme reports are replies, while adjacent text stays text"

                        Expect.equal
                            (decode "\u001b_x")
                            [ KeyInput(KeyPress.Of(Key.Character "_", Modifiers.Alt)); TextInput "x" ]
                            "legacy Alt+_ followed by text decodes immediately without stalling on APC ST"

                        let loneAltUnderscore = InputDecoder()

                        Expect.equal
                            (loneAltUnderscore.Feed(ReadOnlySpan(Text.Encoding.UTF8.GetBytes "\u001b_")))
                            []
                            "waits briefly for G"

                        Expect.isTrue loneAltUnderscore.HasAmbiguousEscape "marks ESC _ for 30ms quiet-period flush"

                        Expect.equal
                            (loneAltUnderscore.Flush())
                            [ KeyInput(KeyPress.Of(Key.Character "_", Modifiers.Alt)) ]
                            "lone ESC _ flushes cleanly to Alt+_"

                    testCase "every event decodes the same when input arrives one byte at a time"
                    <| fun () ->
                        let input =
                            "a中\u001b[1;5A\u001b[<0;5;10M\u001b]11;rgb:00/00/00\u001b\\\u001b[13;2u\u001b[200~p\u001bq\u001b[201~\u0017é"

                        Expect.equal
                            (decodeBytewise input |> joinText)
                            (decode input |> joinText)
                            "chunking does not change meaning"

                    testCase "malformed and unterminated sequences never become typed text"
                    <| fun () ->
                        let events = decode "\u001b]52;c;unterminated"
                        Expect.equal events [] "an unterminated OSC string is dropped"
                        let decoder = InputDecoder()
                        let invalid = decoder.Feed(ReadOnlySpan [| 0xffuy; byte 'a' |]) @ decoder.Flush()
                        Expect.equal invalid [ TextInput "�a" ] "invalid UTF-8 is a replacement character"

                    testCase "chord text round-trips through the canonical form"
                    <| fun () ->
                        for text in
                            [
                                "Ctrl+C"
                                "Alt+Enter"
                                "Shift+Tab"
                                "Ctrl+_"
                                "Ctrl+Alt+Shift+F12"
                                "Esc"
                                "Space"
                                "PageDown"
                                "Delete"
                                "+"
                            ] do
                            let parsed = KeyChord.tryParse text
                            Expect.isSome parsed text
                            Expect.equal (KeyChord.format parsed.Value) text "canonical text"

                        Expect.equal
                            (KeyChord.tryParse "Ctrl+a")
                            (KeyChord.tryParse "Ctrl+A")
                            "letters are case-insensitive"

                        Expect.isNone (KeyChord.tryParse "Hyper+A") "unknown modifier"
                        Expect.isNone (KeyChord.tryParse "Ctrl+Ctrl+A") "repeated modifier"
                        Expect.isNone (KeyChord.tryParse "Ctrl+Nope") "unknown key"
                ]
        ]
