module AvatarGlyphs

open System
open System.Collections.Generic
open System.IO
open System.Numerics
open System.Text.Json
open System.Text.RegularExpressions

// Build-time geometric templates; no installed fonts or runtime font discovery.
// Chafa-derived templates retain the notices shipped with the avatar assets.
let generate repo =
    let source = Path.Combine(repo, "tools", "Avatar")
    let hex (value: string) = Convert.ToInt32(value, 16)

    let extensions =
        File.ReadLines(Path.Combine(source, "glyph-extensions.txt"))
        |> Seq.filter (fun line -> line <> "" && not (line.StartsWith('#')))
        |> Seq.map hex
        |> Set.ofSeq

    let selected cp =
        extensions.Contains cp
        || cp = 32
        || (cp >= 0x2580 && cp <= 0x2590)
        || (cp >= 0x2594 && cp <= 0x259f)
        || (cp >= 0x1cd00 && cp <= 0x1cde5)
        || (cp >= 0x1fb3c && cp <= 0x1fb6f)
        || List.contains cp [ 0x2500; 0x2502; 0x256d; 0x256e; 0x256f; 0x2570; 0x2571; 0x2572 ]

    let glyphs = SortedDictionary<int, uint64>()
    glyphs[32] <- 0UL

    let mask pixel =
        seq { 0..63 }
        |> Seq.fold (fun bits i -> if pixel (i % 8) (i / 8) then bits ||| (1UL <<< i) else bits) 0UL

    let blocks = File.ReadAllText(Path.Combine(source, "chafa-symbols-block.h"))

    for entry in
        Regex.Matches(blocks, @"\b(0x[0-9a-fA-F]+),\s*CHAFA_SYMBOL_OUTLINE_8X8\s*\((.*?)\)", RegexOptions.Singleline) do
        let cp = hex entry.Groups[1].Value

        if selected cp then
            let outline =
                Regex.Matches(entry.Groups[2].Value, "\"([^\"]*)\"")
                |> Seq.map (fun row -> row.Groups[1].Value)
                |> String.concat ""

            if outline.Length <> 64 then
                invalidOp $"Invalid Chafa template: U+{cp:X4}"

            glyphs[cp] <- mask (fun x y -> outline[y * 8 + x] <> ' ')

    for line in File.ReadLines(Path.Combine(source, "octant-mapping.txt")) do
        let fields = line.Split(';')

        let octants =
            fields[1].Split('-')[1] |> Seq.map (fun c -> int c - int '1') |> Set.ofSeq

        glyphs[hex fields[0]] <- mask (fun x y -> octants.Contains((y / 2) * 2 + x / 4))

    let corner =
        [| "        "
           "        "
           "        "
           "     XXX"
           "    X   "
           "   X    "
           "   X    "
           "   X    " |]

    for cp, flipX, flipY in
        [ 0x256d, false, false
          0x256e, true, false
          0x256f, true, true
          0x2570, false, true ] do
        glyphs[cp] <- mask (fun x y -> corner[if flipY then 7 - y else y][if flipX then 7 - x else x] = 'X')

    for name in [ "double-line-templates.json"; "supplemental-geometric-templates.json" ] do
        use document = JsonDocument.Parse(File.ReadAllText(Path.Combine(source, name)))

        for entry in document.RootElement.EnumerateObject() do
            let cp = hex entry.Name

            let rows =
                entry.Value.EnumerateArray()
                |> Seq.map (fun row -> row.GetString() |> nonNull)
                |> Seq.toArray

            if
                rows.Length <> 8
                || rows
                   |> Array.exists (fun row -> row.Length <> 8 || row |> Seq.exists (fun c -> c <> ' ' && c <> '#'))
            then
                invalidOp $"Invalid geometric template: U+{cp:X4}"

            if glyphs.ContainsKey cp then
                invalidOp $"Duplicate geometric template: U+{cp:X4}"

            if selected cp then
                glyphs[cp] <- mask (fun x y -> rows[y][x] = '#')

    let expected = seq { 0..0x1fbff } |> Seq.filter selected |> Set.ofSeq

    if Set.ofSeq glyphs.Keys <> expected || glyphs.Count > 512 then
        invalidOp "Glyph coverage differs from the selected set or exceeds the 512-template GPU limit."

    use output = new MemoryStream()
    use writer = new BinaryWriter(output)

    // Little-endian vec4<u32>: codepoint, low mask, high mask, foreground count.
    for KeyValue(cp, bits) in glyphs do
        writer.Write(uint32 cp)
        writer.Write(uint32 bits)
        writer.Write(uint32 (bits >>> 32))
        writer.Write(uint32 (BitOperations.PopCount bits))

    writer.Flush()
    output.ToArray()

let export repo =
    let bytes = generate repo
    File.WriteAllBytes(Path.Combine(repo, "src/Galatea.App/Avatar/Assets/shaders/glyphs.bin"), bytes)
    printfn "%d geometric glyphs exported" (bytes.Length / 16)
