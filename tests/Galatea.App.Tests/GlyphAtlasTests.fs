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
        [ testCase "shipped atlas contains the 86 modern-terminal templates"
          <| fun _ ->
              let path = Path.Combine(repo, "src/Galatea.App/Avatar/Assets/shaders/glyphs.bin")
              let glyphs = GlyphAtlas.read path
              Expect.sequenceEqual (GlyphAtlas.encode glyphs) (File.ReadAllBytes path) "lossless file round trip"

              let blocks = "▀▁▂▃▅▆▇▉▊▋▌▍▎▏▖▗▘▙▚" |> Seq.map int |> Set.ofSeq

              let expected =
                  [| 0x20
                     yield! [ 0x2500..0x2503 ]
                     yield! [ 0x256d..0x2570 ]
                     yield! blocks
                     yield! [ 0x25e2..0x25e3 ]
                     yield! [ 0x1fb00..0x1fb1d ]
                     yield! [ 0x1fb3c..0x1fb51 ]
                     yield! [ 0x1fb68..0x1fb6b ] |]

              Expect.equal glyphs.Length 86 "the default repertoire fits in one 128-lane workgroup"
              Expect.sequenceEqual (glyphs |> Array.map _.Codepoint) expected "selected codepoints in atlas order"

              let masks = glyphs |> Array.map _.Coverage |> Set.ofArray
              Expect.equal masks.Count glyphs.Length "masks are unique"

              for glyph in glyphs do
                  Expect.equal glyph.Coverage.Length 128 "8x16 coverage"
                  Expect.equal (TextWidth.measure (Char.ConvertFromUtf32 glyph.Codepoint)) 1 "single terminal column"
                  Expect.equal glyph.Imported (glyph.Codepoint <> 32) "only the baseline is synthetic"

                  Expect.equal
                      (glyph.Coverage |> Array.forall (fun a -> a = 0uy || a = 255uy))
                      (glyph.Codepoint = 32 || blocks.Contains glyph.Codepoint)
                      "space and blocks use binary coverage, and the remaining templates retain graded coverage"

                  let complement = glyph.Coverage |> Array.map (fun a -> 255uy - a)
                  Expect.isFalse (masks.Contains complement) "a foreground/background swap covers the complement"

                  if glyph.Codepoint <> 32 then
                      Expect.isTrue (glyph.Coverage |> Array.exists ((<>) 0uy)) "visible selected character"
          testCase "format preserves lower rows and rejects incompatible or malformed records"
          <| fun _ ->
              let headerSize = 12
              let stride = 144
              let secondRecord = headerSize + stride
              let encoded = GlyphAtlas.encode fixture

              let headerWord offset =
                  BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(offset, 4))

              Expect.equal (headerWord 0) 0x414C5447u "atlas magic"
              Expect.equal (headerWord 4) (uint32 fixture.Length) "record count"
              Expect.equal (headerWord 8) (uint32 stride) "record stride"
              Expect.equal encoded.Length (headerSize + fixture.Length * stride) "12-byte header followed by records"
              Expect.sequenceEqual (GlyphAtlas.decode encoded) fixture "bottom row survives"

              for bytes in
                  [ [||]
                    encoded[.. headerSize - 2]
                    encoded[.. encoded.Length - 2]
                    Array.append encoded [| 0uy |]
                    Array.concat [ encoded[..3]; [| 2uy; 0uy; 0uy; 0uy |]; encoded[4..] ]
                    Array.zeroCreate (GlyphAtlas.MaximumBytes + 1) ] do
                  rejects bytes

              for offset, value in
                  [ 0, 0u
                    4, 0u
                    4, 1u
                    4, 3u
                    4, UInt32.MaxValue
                    8, 80u
                    headerSize, 0u
                    headerSize + 4, 2u
                    headerSize + 8, 16u
                    headerSize + 12, 8u
                    secondRecord, 32u
                    secondRecord, 0xd800u
                    secondRecord, 0x200du
                    secondRecord, 0x301u ] do
                  let changed = Array.copy encoded
                  BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(offset, 4), value)
                  rejects changed

              let changed = Array.copy encoded
              changed[headerSize + 16] <- 1uy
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
          testCase "worker frame decoding requires the requested cell count"
          <| fun _ ->
              let bytes = Array.zeroCreate<byte> 20
              BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0x2580u)
              use valid = WorkerProtocol.decodeFrame 1 1 bytes
              Expect.equal valid.Words[0] 0x2580u "packed glyph is preserved"

              Expect.throwsT<InvalidDataException>
                  (fun () -> use frame = WorkerProtocol.decodeFrame 1 2 bytes in ())
                  "truncated cell data" ]
