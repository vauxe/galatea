module Galatea.Tests.TerminalTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Avatar
open Galatea.Terminal
open Galatea.Tui
open Galatea.Tests.EngineFixture

let tests =
    testList
        "unit.terminal"
        [
            test "cell widths agree with layout and overwriting a wide glyph clears both cells" {
                let buffer = CellBuffer(12, 2)
                let text = "a界e\u0301"
                Expect.equal (UiLayout.naturalWidth (Ui.text text)) 4 "grapheme width"
                Expect.equal (buffer.Write(0, 0, text, Style.Default)) 4 "write advance"
                Expect.equal buffer[1, 0].Width 2 "CJK lead"
                buffer.Write(2, 0, "x", Style.Default) |> ignore
                Expect.equal buffer[1, 0].Text " " "stale wide cell cleared"
                Expect.equal buffer[2, 0].Text "x" "replacement"
            }
            test "decoder buffers split keys, UTF8 and bracketed paste without executing pasted controls" {
                let decoder = InputDecoder()
                let feed (x: byte[]) = decoder.Feed(ReadOnlySpan x)
                Expect.isEmpty (feed "\u001b["B) "partial CSI"
                Expect.equal (feed "A"B) [ KeyInput(KeyPress.Of Key.Up) ] "arrow"
                let cjk = bytes "界"
                Expect.isEmpty (feed cjk[..0]) "partial scalar"
                Expect.equal (feed cjk[1..]) [ TextInput "界" ] "scalar"
                Expect.isEmpty (feed "\u001b[200~/exit\n\u001b[20"B) "split paste"
                Expect.equal (feed "1~"B) [ Paste "/exit\n" ] "literal"
            }
            test "embedded atlas round trips and malformed input fails" {
                let binary = AvatarAssets.read "avatar/shaders/glyphs.bin"
                let glyphs = GlyphAtlas.decode binary
                Expect.equal glyphs[0].Codepoint 32 "space"
                Expect.sequenceEqual (GlyphAtlas.encode glyphs) binary "packaged glyph bytes"
                Expect.throws (fun () -> GlyphAtlas.decode binary[..14] |> ignore) "truncated"
            }
            testCase "native bridge rejects malformed asset tables before adapter selection"
            <| fun () ->
                let extension = if OperatingSystem.IsMacOS() then ".dylib" else ".so"

                if not (File.Exists(Path.Combine(AppContext.BaseDirectory, "libgalatea-avatar-gpu" + extension))) then
                    skiptest "Build avatar-native to exercise the native validation boundary."

                let bytes = [| 1uy; 2uy; 3uy |]

                let reject entries message =
                    try
                        use _renderer = GpuRaster.createWithAssets entries 0 1 "cpu"
                        failtest "Invalid assets created a renderer."
                    with :? InvalidOperationException as error ->
                        Expect.equal error.Message ("GPU renderer: " + message) "native refusal"

                    Expect.sequenceEqual bytes [| 1uy; 2uy; 3uy |] "caller data remained intact"

                let names = AvatarAssets.gpuNames ()

                for missing in names do
                    let entries =
                        [|
                            for name in names do
                                if name <> missing then
                                    name, bytes
                        |]

                    reject entries ("Missing GPU asset: " + missing)

                reject [| "scene.wgsl", bytes; "scene.wgsl", bytes |] "Duplicate GPU asset: scene.wgsl"

                reject [||] "Missing GPU asset: scene.wgsl"
                reject (Array.create 9 ("", bytes)) "Invalid GPU asset table."
                reject [| "other.wgsl", bytes |] "Unknown GPU asset name."
                reject [| "stage-visuals.wgsl" + String('x', 4078), bytes |] "Unknown GPU asset name."

                for entry in [ "", bytes; "scene.wgsl", [||]; "studio.bin", Array.zeroCreate 1048577 ] do
                    reject [| entry |] "Invalid GPU asset name, data, or size."

            test "avatar and companion options parse, validate and round trip" {
                let avatar =
                    AvatarOptions.tryParse (JsonElement.Parse """{"model":"/tmp/test.pmx","display":"braille"}""")
                    |> ok

                Expect.equal (avatar |> AvatarOptions.toJson |> AvatarOptions.tryParse) (Ok avatar) "pmx"

                for json in
                    [
                        """{"model":"relative.pmx"}"""
                        """{"model":"/a.pmx","model":"/b.pmx"}"""
                        """{"model":"/a.pmx","bad":true}"""
                    ] do
                    Expect.isError (AvatarOptions.tryParse (JsonElement.Parse json)) json

                let settings =
                    { CompanionOptions.defaults with
                        Mode = CompanionMode.Character "golden"
                        Emotes = false
                    }

                Expect.equal
                    (settings |> CompanionOptions.toJson |> CompanionOptions.tryParse)
                    (Ok settings)
                    "companion"

                Expect.isError (CompanionOptions.tryParse (JsonElement.Parse """{"mode":"../path"}""")) "unsafe id"
            }
            test "load a real companion pack and reject duplicate manifest keys" {
                let source = Path.Combine(AppContext.BaseDirectory, "Golden", "companion")
                let pack = CompanionPack.load CancellationToken.None source |> ok
                Expect.equal pack.Id "golden" "decoded pack"
                use tmp = new TempDir()
                let json = File.ReadAllText(Path.Combine(source, "pack.json"))

                for file in Directory.GetFiles source do
                    File.Copy(file, tmp.Path(Path.GetFileName file))

                CompanionPack.load CancellationToken.None tmp.Root |> ok |> ignore
                tmp.Write "pack.json" (json.Insert(1, "\"id\":\"golden\",")) |> ignore

                Expect.isError (CompanionPack.load CancellationToken.None tmp.Root) "invalid manifest"
            }
            test "theme inheritance and built-in palettes" {
                Expect.isFalse BuiltInThemes.dark.isLight "dark"
                Expect.isTrue BuiltInThemes.light.isLight "light"
                use tmp = new TempDir()
                tmp.Write "base.json" """{"colors":{"editor.background":"#ffffff"}}""" |> ignore

                let file =
                    tmp.Write
                        "custom.json"
                        """{"name":"test","include":"base.json","colors":{"editor.foreground":"#000000"}}"""

                let theme = VsCodeTheme.loadFile tmp.Root file |> ok
                Expect.isTrue theme.isLight "inherited white"
                Expect.isError (VsCodeTheme.parse """{"colors":{},"colors":{}}""") "duplicate"
            }
            test "transcript retains source across Markdown reflow" {
                let entry =
                    {
                        id = "turn"
                        kind = AssistantMessage
                        summary = TranscriptSummary.plain "reply"
                        text = "**Hello** 界\n\n```fs\nlet one = 1\n```"
                        readFailed = false
                        state = ItemState.Complete
                        complete = true
                        expanded = true
                    }

                let state = TranscriptState().SetEntries([ entry ]).Layout(40, 10)
                Expect.isNonEmpty state.Rows "rendered rows"
                let narrow = state.Layout(8, 12)
                Expect.equal narrow.Entries [ entry ] "source"
                Expect.isGreaterThanOrEqual narrow.Rows.Length state.Rows.Length "wrap"

                Expect.isTrue
                    (TranscriptPresentation.isSpinning
                        { entry with
                            state = ItemState.Running
                            kind = Tool
                        })
                    "active tool"
            }
        ]
