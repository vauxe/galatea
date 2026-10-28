module Galatea.App.GlyphAtlasTests

open System
open System.Buffers.Binary
open System.IO
open Expecto
open Galatea.Avatar
open Galatea.Terminal

let private repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let private fixture: GlyphAtlas.Glyph array =
    [| { Codepoint = 32
         Imported = false
         Coverage = Array.zeroCreate 128 }
       { Codepoint = 0x2581
         Imported = true
         Coverage = Array.init 128 (fun i -> if i >= 120 then 255uy else 0uy) } |]

let private rejects bytes =
    Expect.throwsT<InvalidDataException> (fun () -> GlyphAtlas.decode bytes |> ignore) "invalid atlas rejected"

let tests =
    testList
        "unit.avatar glyph atlas"
        [ testCase "shipped atlas loads the selected 802-character repertoire and space"
          <| fun _ ->
              let path = Path.Combine(repo, "src/Galatea.App/Avatar/Assets/shaders/glyphs.bin")
              let glyphs = GlyphAtlas.read path
              Expect.sequenceEqual (GlyphAtlas.encode glyphs) (File.ReadAllBytes path) "lossless file round trip"
              Expect.equal glyphs.Length 803 "802 selected characters and a blank space"

              for glyph in glyphs do
                  Expect.equal glyph.Coverage.Length 128 "8x16 coverage"
                  Expect.equal (TextWidth.measure (Char.ConvertFromUtf32 glyph.Codepoint)) 1 "single terminal column"
                  Expect.equal glyph.Imported (glyph.Codepoint <> 32) "only the baseline is synthetic"

                  if glyph.Codepoint <> 32 then
                      Expect.isTrue (glyph.Coverage |> Array.exists ((<>) 0uy)) "visible selected character"
          testCase "format preserves lower rows and rejects incompatible or malformed records"
          <| fun _ ->
              let encoded = GlyphAtlas.encode fixture
              Expect.sequenceEqual (GlyphAtlas.decode encoded) fixture "bottom row survives"

              for bytes in
                  [ [||]
                    encoded[..14]
                    encoded[.. encoded.Length - 2]
                    Array.append encoded [| 0uy |]
                    Array.zeroCreate (GlyphAtlas.MaximumBytes + 1) ] do
                  rejects bytes

              for offset, value in
                  [ 0, 0u
                    4, 1u
                    4, 3u
                    8, 0u
                    8, UInt32.MaxValue
                    12, 80u
                    16, 0u
                    20, 2u
                    24, 16u
                    28, 8u
                    160, 32u
                    160, 0xd800u
                    160, 0x200du
                    160, 0x301u ] do
                  let changed = Array.copy encoded
                  BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(offset, 4), value)
                  rejects changed

              let changed = Array.copy encoded
              changed[32] <- 1uy
              rejects changed

              for glyphs in
                  [ [||]
                    [| fixture[1] |]
                    [| fixture[0]; fixture[0] |]
                    [| fixture[0]
                       { fixture[1] with
                           Coverage = Array.zeroCreate 64 } |]
                    fixture
                    |> Array.map (fun g ->
                        { g with
                            Coverage = Array.zeroCreate 64 }) ] do
                  Expect.throwsT<InvalidDataException>
                      (fun () -> GlyphAtlas.encode glyphs |> ignore)
                      "invalid or legacy input rejected"
          testCase "independent scalar contract excludes combining and format characters"
          <| fun _ ->
              for cp in [ 0; 9; 0x7f; 0x301; 0x200d; 0xfe0f; 0xd800; 0x110000 ] do
                  Expect.isFalse (GlyphAtlas.isIndependentScalar cp) "not an independent character"

              Expect.isTrue (GlyphAtlas.isIndependentScalar (int 'A')) "letters remain valid scalars"
          testCase "worker rejects unadmitted wide and combining codepoints"
          <| fun _ ->
              let bytes = Array.zeroCreate<byte> 20
              BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0x2580u)
              use valid = WorkerProtocol.decodeFrame 1 1 bytes
              Expect.equal valid.Words[0] 0x2580u "admitted character"

              for cp in [ 0x004fu; 0x2584u; 0x4e00u; 0x301u; 0x200du; 0x1f600u ] do
                  BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), cp)

                  Expect.throwsT<InvalidDataException>
                      (fun () -> use frame = WorkerProtocol.decodeFrame 1 1 bytes in ())
                      "unadmitted frame character" ]
