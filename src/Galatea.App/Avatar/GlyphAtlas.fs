namespace Galatea.Avatar

open System
open System.Buffers.Binary
open System.Globalization
open System.IO
open System.Text

[<RequireQualifiedAccess>]
type AvatarGlyphMode =
    | Full
    | Braille

/// Versioned, bounded coverage data. Sampling coordinates are normalized to one terminal cell.
module GlyphAtlas =
    [<Literal>]
    let Samples = 128

    [<Literal>]
    let Stride = 144

    [<Literal>]
    let MaximumBytes = 1024 * 1024

    [<Literal>]
    let Magic = 0x414C5447u // GTLA, little endian

    type Glyph =
        { Codepoint: int
          Imported: bool
          Coverage: byte array }

    let isIndependentScalar (cp: int) =
        Rune.IsValid cp
        && (cp = 32
            || (cp > 32
                && match Rune.GetUnicodeCategory(Rune cp) with
                   | UnicodeCategory.Control
                   | UnicodeCategory.Format
                   | UnicodeCategory.NonSpacingMark
                   | UnicodeCategory.SpacingCombiningMark
                   | UnicodeCategory.EnclosingMark
                   | UnicodeCategory.LineSeparator
                   | UnicodeCategory.ParagraphSeparator
                   | UnicodeCategory.SpaceSeparator
                   | UnicodeCategory.OtherNotAssigned -> false
                   | _ -> true))

    let private invalid () =
        raise (InvalidDataException "Invalid avatar glyph atlas.")

    let decode (bytes: byte array) =
        let word offset =
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4))

        if bytes.Length < 16 || bytes.Length > MaximumBytes then
            invalid ()

        let count = word 8

        if
            word 0 <> Magic
            || word 4 <> 2u
            || word 12 <> uint32 Stride
            || count = 0u
            || uint64 count * uint64 Stride + 16UL <> uint64 bytes.Length
        then
            invalid ()

        let mutable previous = -1

        Array.init (int count) (fun index ->
            let offset = 16 + index * Stride
            let cp = int (word offset)
            let origin = word (offset + 4)

            if
                cp <= previous
                || not (isIndependentScalar cp)
                || origin > 1u
                || word (offset + 8) <> 8u
                || word (offset + 12) <> 16u
            then
                invalid ()

            let coverage = bytes[offset + 16 .. offset + Stride - 1]

            if index = 0 && (cp <> 32 || coverage |> Array.exists ((<>) 0uy)) then
                invalid ()

            previous <- cp

            { Codepoint = cp
              Imported = origin = 1u
              Coverage = coverage })

    let encode (glyphs: Glyph array) =
        if glyphs.Length > (MaximumBytes - 16) / Stride then
            invalid ()

        use output = new MemoryStream()
        use writer = new BinaryWriter(output)

        for word in [ Magic; 2u; uint32 glyphs.Length; uint32 Stride ] do
            writer.Write word

        for glyph in glyphs do
            if glyph.Coverage.Length <> Samples then
                invalid ()

            for word in [ uint32 glyph.Codepoint; (if glyph.Imported then 1u else 0u); 8u; 16u ] do
                writer.Write word

            writer.Write glyph.Coverage

        writer.Flush()
        let bytes = output.ToArray()
        decode bytes |> ignore
        bytes

    let read path =
        use stream = File.OpenRead path

        if stream.Length > int64 MaximumBytes then
            invalid ()

        let bytes = Array.zeroCreate<byte> (int stream.Length)
        stream.ReadExactly bytes
        decode bytes
