module Galatea.Build.AvatarGlyphsTests

open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Avatar

let private repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let private fixture: GlyphAtlas.Glyph array =
    [|
        {
            Codepoint = 32
            Imported = false
            Coverage = Array.zeroCreate 128
        }
        {
            Codepoint = 0x2581
            Imported = true
            Coverage = Array.init 128 (fun i -> if i >= 120 then 255uy else 0uy)
        }
    |]

let private withSource action =
    let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")

    try
        action path
    finally
        if File.Exists path then
            File.Delete path

let private writeSource path (width: int) (height: int) (attribution: string) (glyphs: GlyphAtlas.Glyph array) =
    use stream = File.Create path
    use writer = new Utf8JsonWriter(stream)
    writer.WriteStartObject()
    writer.WriteNumber("width", width)
    writer.WriteNumber("height", height)
    writer.WriteString("source", attribution)
    writer.WriteStartArray "glyphs"

    for glyph in glyphs do
        writer.WriteStartObject()
        writer.WriteString("codepoint", glyph.Codepoint.ToString("X4"))
        writer.WriteStartArray "coverage"

        for pixel in glyph.Coverage do
            writer.WriteNumberValue(int pixel)

        writer.WriteEndArray()
        writer.WriteEndObject()

    writer.WriteEndArray()
    writer.WriteEndObject()

let private expectRejected path message =
    Expect.throws (fun () -> AvatarGlyphs.compile path |> ignore) message

let tests =
    testList
        "unit.avatar glyph generation"
        [
            testCase "source reproduces the shipped atlas byte for byte" (fun () ->
                let encoded =
                    AvatarGlyphs.compile (Path.Combine(repo, "tools/Avatar/curated-font-samples.json"))

                let shipped =
                    File.ReadAllBytes(Path.Combine(repo, "src/Galatea.App/Avatar/Assets/shaders/glyphs.bin"))

                Expect.sequenceEqual encoded shipped "deterministic atlas")
            testCase "source admission preserves the selected repertoire and fractional coverage" (fun () ->
                withSource (fun path ->
                    let glyphs =
                        [|
                            fixture[0]
                            { fixture[1] with
                                Codepoint = 0x1fb81
                                Coverage = Array.init 128 (fun i -> byte (i * 2))
                            }
                        |]

                    writeSource path 8 16 "test-owned raster" glyphs

                    Expect.sequenceEqual
                        (AvatarGlyphs.compile path |> GlyphAtlas.decode)
                        glyphs
                        "no filtering or resampling"))
            testCase "source admission rejects invalid grids missing attribution and unsafe characters" (fun () ->
                withSource (fun path ->
                    for width, height, source in [ 16, 8, "source"; 8, 8, "source"; 8, 16, "" ] do
                        writeSource path width height source fixture
                        expectRejected path "invalid source header"

                    for cp in [ 0; 0x7f; 0x301; 0x200d; 0xfe0f; 0xd800; 0x110000; 0x4e00; 0xe000; 0x1fb93 ] do
                        writeSource path 8 16 "source" [| fixture[0]; { fixture[1] with Codepoint = cp } |]
                        expectRejected path "invalid scalar or width"))
            testCase "source admission enforces exact root and glyph fields" (fun () ->
                withSource (fun path ->
                    writeSource path 8 16 "source" fixture
                    let json = File.ReadAllText path

                    for invalid in
                        [
                            "{\"version\":2," + json.Substring(1)
                            json.Replace("\"width\":8", "\"width\":8,\"width\":8")
                            json.Replace("\"height\":16,", "")
                            json.Replace("\"codepoint\":", "\"extra\":0,\"codepoint\":")
                            json.Replace("\"codepoint\":", "\"codepoint\":\"0020\",\"codepoint\":")
                        ] do
                        File.WriteAllText(path, invalid)
                        expectRejected path "invalid source fields"))
            testCase "source admission rejects duplicate empty malformed and oversized coverage" (fun () ->
                withSource (fun path ->
                    for glyphs in
                        [
                            [||]
                            [| fixture[1] |]
                            [| fixture[0]; fixture[1]; fixture[1] |]
                            Array.rev fixture
                            [|
                                fixture[0]
                                { fixture[1] with
                                    Coverage = Array.zeroCreate 64
                                }
                            |]
                            [|
                                fixture[0]
                                { fixture[1] with
                                    Coverage = Array.zeroCreate 128
                                }
                            |]
                            [|
                                { fixture[0] with
                                    Coverage = Array.create 128 1uy
                                }
                                fixture[1]
                            |]
                        ] do
                        writeSource path 8 16 "source" glyphs
                        expectRejected path "invalid source records"

                    writeSource path 8 16 "source" fixture
                    File.WriteAllText(path, (File.ReadAllText path).Replace("255", "256", StringComparison.Ordinal))
                    expectRejected path "coverage is byte-valued"

                    do
                        use stream = File.Open(path, FileMode.Create)
                        stream.SetLength(int64 GlyphAtlas.MaximumBytes * 8L + 1L)

                    expectRejected path "source file budget"))
        ]
