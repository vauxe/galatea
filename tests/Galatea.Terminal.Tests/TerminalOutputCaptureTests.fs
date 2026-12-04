module Galatea.Terminal.TerminalOutputCaptureTests

open System
open System.Text
open Expecto
open Galatea.Tui
open Galatea.Terminal

let private bytes (text: string) = Encoding.UTF8.GetBytes text

let tests =
    testList
        "terminal output capture/unit"
        [
            testCase "split UTF-8, SGR, OSC, and terminal queries retain ordinary text"
            <| fun () ->
                let capture = TerminalOutputCapture()

                let input =
                    bytes "before 中🙂\u001b[31m red\u001b[0m\u001b]0;private title\u001b\\ end\u001b[6n\n"

                for value in input do
                    capture.Feed([| value |])

                Expect.equal (capture.Complete()) "before 中🙂 red end\n" "only visible ordinary output remains"
                Expect.isFalse capture.ScreenOmitted "no alternate screen was used"
                Expect.isFalse capture.Partial "recognized styling and queries are complete"

            testCase "carriage return, backspace, and erase-line keep the final progress line"
            <| fun () ->
                let capture = TerminalOutputCapture()
                capture.Feed(bytes "long progress\rshort\u001b[K\nab\bC\n")
                Expect.equal (capture.Complete()) "short\naC\n" "progress rewrites are resolved"
                Expect.isFalse capture.Partial "linear progress is safe to capture"

            testCase "tabs follow the current column across progress rewrites and capture limits"
            <| fun () ->
                for input, expected in
                    [
                        "a\tb", "a       b"
                        "12345678\tx", "12345678        x"
                        "a\tb\r12345678", "12345678b"
                        "a\tb\bX", "a       X"
                        "abcdef\r\tZ", "abcdef  Z"
                        "abcdefghij\r\tX", "abcdefghXj"
                        "abcdefghij\b\b\b\tX", "abcdefghXj"
                    ] do
                    let capture = TerminalOutputCapture()

                    for value in bytes input do
                        capture.Feed([| value |])

                    Expect.equal (capture.Complete()) expected "tab expansion retains the correct terminal columns"
                    Expect.isFalse capture.Partial "plain tabbed progress has known columns"

                let bounded = TerminalOutputCapture(maximumBytes = 5)
                bounded.Feed(bytes "a\tb")
                Expect.equal (bounded.Complete()) "a    " "tab expansion obeys the UTF-8 capture cap"
                Expect.isTrue bounded.Truncated "discarded padding is explicit"
                let unknown = TerminalOutputCapture()
                unknown.Feed(bytes "中\tb")
                Expect.equal (unknown.Complete()) "" "Unicode tab columns are not guessed"
                Expect.isTrue unknown.Partial "unknown tab geometry is explicit"

            testCase "Unicode progress rewrites are explicitly partial instead of guessing terminal columns"
            <| fun () ->
                for input in [ "中AB\rxy"; "éAB\rxy"; "中AB\bx"; "éAB\u001b[K"; "abc\r中" ] do
                    let capture = TerminalOutputCapture()

                    for value in bytes input do
                        capture.Feed([| value |])

                    Expect.equal (capture.Complete()) "" "ambiguous screen content is not fabricated"
                    Expect.isTrue capture.Partial "sharing and display must disclose the incomplete capture"

            testCase "Unicode CRLF output does not become an ambiguous rewrite"
            <| fun () ->
                let capture = TerminalOutputCapture()

                for value in bytes "中文\r\né🙂\r\n" do
                    capture.Feed([| value |])

                Expect.equal (capture.Complete()) "中文\né🙂\n" "carriage return alone does not change visible text"
                Expect.isFalse capture.Partial "ordinary CRLF output remains complete"

            testCase "erase-line preserves the column and remains within the capture limit"
            <| fun () ->
                let capture = TerminalOutputCapture()
                capture.Feed(bytes "abc\u001b[2Kd")
                Expect.equal (capture.Complete()) "   d" "erasing cells does not move the cursor"
                Expect.isFalse capture.Partial "plain progress text has known columns"
                let bounded = TerminalOutputCapture(maximumBytes = 5)
                bounded.Feed(bytes "a\nbcdef\u001b[2Kx")
                Expect.isLessThanOrEqual (Encoding.UTF8.GetByteCount(bounded.Complete())) 5 "erasure padding is bounded"
                Expect.isTrue bounded.Truncated "the output limit remains explicit"

            testCase "alternate-screen content is omitted across chunk boundaries"
            <| fun () ->
                let capture = TerminalOutputCapture()
                capture.Feed(bytes "before\n\u001b[?10")
                capture.Feed(bytes "49hSECRET\u001b[31m\nprivate\u001b[?1049")
                capture.Feed(bytes "lafter\n")
                Expect.equal (capture.Complete()) "before\nafter\n" "screen content never enters the record"
                Expect.isTrue capture.ScreenOmitted "the caller can label the omitted screen"

            testCase "all common alternate-screen modes suppress private screen text"
            <| fun () ->
                for mode in [ "47"; "1047"; "1049" ] do
                    let capture = TerminalOutputCapture()
                    capture.Feed(bytes ("kept\n\u001b[?" + mode + "hprivate\u001b[?" + mode + "lmore\n"))
                    Expect.equal (capture.Complete()) "kept\nmore\n" (mode + " content is omitted")
                    Expect.isTrue capture.ScreenOmitted (mode + " was reported")

            testCase "non-linear main-screen movement discards an ambiguous transcript"
            <| fun () ->
                let capture = TerminalOutputCapture()
                capture.Feed(bytes "prior\n\u001b[1Arewritten\n")
                Expect.equal (capture.Complete()) "" "old screen rows are not presented as history"
                Expect.isTrue capture.Partial "the caller can label partial capture"

            testCase "capture limit counts decoded UTF-8 output and remains explicit"
            <| fun () ->
                let capture = TerminalOutputCapture(maximumBytes = 5)
                capture.Feed(bytes "中abc")
                Expect.equal (capture.Complete()) "中ab" "the limit never cuts a UTF-8 scalar"
                Expect.isTrue capture.Truncated "the caller can label truncation"
                Expect.equal (capture.Complete()) "中ab" "completion is idempotent"

            testCase "malformed and unfinished controls never leak raw control bytes"
            <| fun () ->
                let capture = TerminalOutputCapture()
                capture.Feed(bytes "ok\u001b]0;private")
                Expect.equal (capture.Complete()) "ok" "an unfinished OSC is hidden"
                Expect.isTrue capture.Partial "unfinished control is disclosed"

                let malformed = TerminalOutputCapture()
                malformed.Feed([| 0xffuy; 0x00uy; byte 'A' |])
                Expect.equal (malformed.Complete()) "�A" "invalid UTF-8 is replaced, C0 is omitted"
                Expect.isTrue malformed.Partial "invalid bytes are disclosed"

            testCase "raw and UTF-8 encoded C1 controls suppress ambiguous screen output"
            <| fun () ->
                let raw = TerminalOutputCapture()
                raw.Feed(bytes "prior\n")
                raw.Feed([| 0x9buy |])
                raw.Feed(bytes "?1049hSECRET\n")
                Expect.equal (raw.Complete()) "" "a raw C1 CSI cannot leak its following payload"
                Expect.isTrue raw.Partial "raw C1 capture is marked partial"

                let encoded = TerminalOutputCapture()
                let payload = bytes "prior\n\u009b?1049hSECRET\n"

                for value in payload do
                    encoded.Feed([| value |])

                Expect.equal (encoded.Complete()) "" "encoded C1 split across reads is also suppressed"
                Expect.isTrue encoded.Partial "encoded C1 capture is marked partial"
        ]
