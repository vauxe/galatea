namespace Galatea.Avatar

open System
open System.Buffers.Binary
open System.Globalization
open System.IO
open System.Text

/// Bounded coverage data. Sampling coordinates are normalized to one terminal cell.
module GlyphAtlas =
    [<Literal>]
    let Samples = 128

    [<Literal>]
    let Stride = 144

    [<Literal>]
    let MaximumBytes = 1024 * 1024

    [<Literal>]
    let private HeaderSize = 12

    let MaximumGlyphs = (MaximumBytes - HeaderSize) / Stride

    [<Literal>]
    let Magic = 0x414C5447u // GTLA, little endian

    type Glyph =
        {
            Codepoint: int
            Imported: bool
            Coverage: byte array
        }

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

    let private validateGlyph previous cp (coverage: byte array) =
        if
            cp <= previous
            || not (isIndependentScalar cp)
            || (previous = -1 && (cp <> 32 || Array.exists ((<>) 0uy) coverage))
        then
            invalid ()

    let readBytes (bytes: byte array) =
        let word offset =
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4))

        if bytes.Length < HeaderSize || bytes.Length > MaximumBytes then
            invalid ()

        let count = word 4

        if
            word 0 <> Magic
            || word 8 <> uint32 Stride
            || count = 0u
            || uint64 count * uint64 Stride + uint64 HeaderSize <> uint64 bytes.Length
        then
            invalid ()

        let mutable previous = -1

        Array.init (int count) (fun index ->
            let offset = HeaderSize + index * Stride
            let cp = int (word offset)
            let origin = word (offset + 4)

            if origin > 1u || word (offset + 8) <> 8u || word (offset + 12) <> 16u then
                invalid ()

            let coverage = bytes[offset + 16 .. offset + Stride - 1]

            validateGlyph previous cp coverage
            previous <- cp

            {
                Codepoint = cp
                Imported = origin = 1u
                Coverage = coverage
            })

    let decode bytes = readBytes bytes

    let encode (glyphs: Glyph array) =
        if glyphs.Length = 0 || glyphs.Length > MaximumGlyphs then
            invalid ()

        use output = new MemoryStream()
        use writer = new BinaryWriter(output)

        for word in [ Magic; uint32 glyphs.Length; uint32 Stride ] do
            writer.Write word

        let mutable previous = -1

        for glyph in glyphs do
            if glyph.Coverage.Length <> Samples then
                invalid ()

            validateGlyph previous glyph.Codepoint glyph.Coverage
            previous <- glyph.Codepoint

            for word in [ uint32 glyph.Codepoint; (if glyph.Imported then 1u else 0u); 8u; 16u ] do
                writer.Write word

            writer.Write glyph.Coverage

        writer.Flush()
        output.ToArray()

    let read path =
        use stream = File.OpenRead path

        if stream.Length > int64 MaximumBytes then
            invalid ()

        let bytes = Array.zeroCreate<byte>(int stream.Length)
        stream.ReadExactly bytes
        readBytes bytes
