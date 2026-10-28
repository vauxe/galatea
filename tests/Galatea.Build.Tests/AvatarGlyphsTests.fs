module Galatea.Build.AvatarGlyphsTests

open System
open System.IO
open System.Text.Json
open Expecto
open Galatea.Avatar

let private repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let private fixture: GlyphAtlas.Glyph array =
    [| { Codepoint = 32
         Imported = false
         Coverage = Array.zeroCreate 128 }
       { Codepoint = 0x2581
         Imported = true
         Coverage = Array.init 128 (fun i -> if i >= 120 then 255uy else 0uy) } |]

let private withSource action =
    let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")

    try
        action path
    finally
        if File.Exists path then
            File.Delete path

let private writeSource path version width height attribution (glyphs: GlyphAtlas.Glyph array) =
    let value =
        {| version = version
           width = width
           height = height
           source = attribution
           glyphs =
            glyphs
            |> Array.map (fun g ->
                {| codepoint = sprintf "%04X" g.Codepoint
                   coverage = g.Coverage |> Array.map int |}) |}

    File.WriteAllText(path, JsonSerializer.Serialize value)

let tests =
    testList
        "unit.avatar glyph generation"
        [ testCase "source reproduces the shipped atlas byte for byte"
          <| fun _ ->
              let encoded =
                  AvatarGlyphs.compile (Path.Combine(repo, "tools/Avatar/curated-font-samples.json"))

              let shipped =
                  File.ReadAllBytes(Path.Combine(repo, "src/Galatea.App/Avatar/Assets/shaders/glyphs.bin"))

              Expect.sequenceEqual encoded shipped "deterministic atlas"
          testCase "source admission preserves the selected repertoire and fractional coverage"
          <| fun _ ->
              withSource (fun path ->
                  let glyphs =
                      [| fixture[0]
                         { fixture[1] with
                             Codepoint = 0x1fb81
                             Coverage = Array.init 128 (fun i -> byte (i * 2)) } |]

                  writeSource path 2 8 16 "test-owned raster" glyphs
                  let loaded = AvatarGlyphs.compile path |> GlyphAtlas.decode
                  Expect.sequenceEqual loaded glyphs "no filtering or resampling")
          testCase "source admission rejects old grids missing attribution and unsafe characters"
          <| fun _ ->
              withSource (fun path ->
                  for version, width, height, source in
                      [ 1, 8, 8, "source"; 2, 16, 8, "source"; 2, 8, 8, "source"; 2, 8, 16, "" ] do
                      writeSource path version width height source fixture

                      Expect.throws (fun () -> AvatarGlyphs.compile path |> ignore) "invalid source header"

                  for cp in [ 0; 0x7f; 0x301; 0x200d; 0xfe0f; 0xd800; 0x110000; 0x4e00; 0xe000; 0x1fb93 ] do
                      writeSource path 2 8 16 "source" [| fixture[0]; { fixture[1] with Codepoint = cp } |]

                      Expect.throws (fun () -> AvatarGlyphs.compile path |> ignore) "invalid scalar or width")
          testCase "source admission rejects duplicate empty malformed and oversized coverage"
          <| fun _ ->
              withSource (fun path ->
                  for glyphs in
                      [ [||]
                        [| fixture[1] |]
                        [| fixture[0]; fixture[1]; fixture[1] |]
                        Array.rev fixture
                        [| fixture[0]
                           { fixture[1] with
                               Coverage = Array.zeroCreate 64 } |]
                        [| fixture[0]
                           { fixture[1] with
                               Coverage = Array.zeroCreate 128 } |]
                        [| { fixture[0] with
                               Coverage = Array.create 128 1uy }
                           fixture[1] |] ] do
                      writeSource path 2 8 16 "source" glyphs

                      Expect.throws (fun () -> AvatarGlyphs.compile path |> ignore) "invalid source records"

                  writeSource path 2 8 16 "source" fixture
                  File.WriteAllText(path, (File.ReadAllText path).Replace("255", "256", StringComparison.Ordinal))
                  Expect.throws (fun () -> AvatarGlyphs.compile path |> ignore) "coverage is byte-valued"

                  do
                      use stream = File.Open(path, FileMode.Create)
                      stream.SetLength(int64 GlyphAtlas.MaximumBytes * 8L + 1L)

                  Expect.throws (fun () -> AvatarGlyphs.compile path |> ignore) "source file budget") ]
