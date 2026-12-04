namespace Galatea.Avatar

open System
open System.IO
open Galatea.Terminal

/// The worker admits glyphs from the shipped atlas using the terminal width rule.
module GlyphCatalog =
    let private validateWidths (glyphs: GlyphAtlas.Glyph array) =
        for glyph in glyphs do
            if TextWidth.measure (Char.ConvertFromUtf32 glyph.Codepoint) <> 1 then
                raise (InvalidDataException $"Avatar glyph U+{glyph.Codepoint:X4} must occupy one terminal column.")

        glyphs

    let internal read path = GlyphAtlas.read path |> validateWidths

    let private loaded =
        lazy
            (AvatarAssets.read "avatar/shaders/glyphs.bin"
             |> GlyphAtlas.readBytes
             |> validateWidths)

    let internal glyphs () = loaded.Value
    let validate () = glyphs () |> ignore
