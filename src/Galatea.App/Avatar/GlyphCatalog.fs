namespace Galatea.Avatar

open System
open System.Collections.Frozen
open System.IO
open Galatea.Terminal

/// Both worker admission and client frame validation use the shipped atlas and the terminal width rule.
module GlyphCatalog =
    let private loaded =
        lazy
            (let glyphs =
                GlyphAtlas.read (Path.Combine(NativeLibraries.AssetDirectory, "shaders", "glyphs.bin"))

             for glyph in glyphs do
                 if TextWidth.measure (Char.ConvertFromUtf32 glyph.Codepoint) <> 1 then
                     raise (
                         InvalidDataException $"Avatar glyph U+%04X{glyph.Codepoint} must occupy one terminal column."
                     )

             (glyphs |> Array.map (fun glyph -> uint32 glyph.Codepoint)).ToFrozenSet())

    let validate () = loaded.Value |> ignore
    let contains cp = loaded.Value.Contains cp
