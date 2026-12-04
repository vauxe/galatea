module AvatarGlyphs

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open Galatea.Avatar
open Galatea.Terminal

let private invalid message = raise (InvalidDataException message)

let private fields (allowed: string list) (element: JsonElement) =
    let remaining = HashSet<string>(allowed, StringComparer.Ordinal)

    for field in element.EnumerateObject() do
        if not (remaining.Remove field.Name) then
            invalid ("Unknown or duplicate glyph source field: " + field.Name)

    if remaining.Count <> 0 then
        invalid "Missing glyph source field."

/// Compile selected 8x16 templates without changing their coverage or repertoire.
let compile (path: string) =
    if FileInfo(path).Length > int64 (GlyphAtlas.MaximumBytes * 8) then
        invalid "Glyph source exceeds 8 MiB."

    use document = JsonDocument.Parse(File.ReadAllText path)
    let root = document.RootElement
    fields [ "width"; "height"; "source"; "glyphs" ] root

    if
        root.GetProperty("width").GetInt32() <> 8
        || root.GetProperty("height").GetInt32() <> 16
    then
        invalid "Glyph source requires an 8x16 grid."

    let source = root.GetProperty("source").GetString() |> nonNull

    if String.IsNullOrWhiteSpace source then
        invalid "Glyph source requires attribution."

    let entries = root.GetProperty("glyphs")

    if entries.GetArrayLength() > GlyphAtlas.MaximumGlyphs then
        invalid "Glyph source exceeds the atlas resource budget."

    let glyphs =
        entries.EnumerateArray()
        |> Seq.map (fun entry ->
            fields [ "codepoint"; "coverage" ] entry
            let cp = Convert.ToInt32(entry.GetProperty("codepoint").GetString() |> nonNull, 16)

            if
                not (GlyphAtlas.isIndependentScalar cp)
                || Rune.GetUnicodeCategory(Rune cp) = Globalization.UnicodeCategory.PrivateUse
                || TextWidth.measure (Char.ConvertFromUtf32 cp) <> 1
            then
                invalid (sprintf "Glyph U+%04X is not admitted." cp)

            let values = entry.GetProperty("coverage")

            if values.GetArrayLength() <> GlyphAtlas.Samples then
                invalid "Glyph coverage requires 128 samples."

            let coverage =
                values.EnumerateArray() |> Seq.map (fun value -> value.GetByte()) |> Seq.toArray

            if cp <> 32 && Array.forall ((=) 0uy) coverage then
                invalid "Only the space baseline may have empty coverage."

            {
                GlyphAtlas.Codepoint = cp
                GlyphAtlas.Imported = cp <> 32
                GlyphAtlas.Coverage = coverage
            })
        |> Seq.toArray

    // Encoding validates ordering, uniqueness, the empty-space baseline, and file size.
    GlyphAtlas.encode glyphs

/// Reproduce the runtime atlas from the manually selected source.
let export repo =
    let bytes = compile (Path.Combine(repo, "tools/Avatar/curated-font-samples.json"))
    let directory = Path.Combine(repo, "src/Galatea.App/Avatar/Assets/shaders")
    Directory.CreateDirectory directory |> ignore
    File.WriteAllBytes(Path.Combine(directory, "glyphs.bin"), bytes)
    printfn "Coverage atlas exported (%d bytes)" bytes.Length
