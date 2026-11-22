namespace Galatea.Avatar

open System
open System.IO
open Galatea.Terminal

/// The worker admits glyphs from the shipped atlas using the terminal width rule.
module GlyphCatalog =
    let private loaded =
        lazy
            (let glyphs =
                GlyphAtlas.read (Path.Combine(NativeLibraries.AssetDirectory, "shaders", "glyphs.bin"))

             for glyph in glyphs do
                 if TextWidth.measure (Char.ConvertFromUtf32 glyph.Codepoint) <> 1 then
                     raise (
                         InvalidDataException $"Avatar glyph U+%04X{glyph.Codepoint} must occupy one terminal column."
                     ))

    let validate () = loaded.Value
