namespace Galatea.Avatar

open System
open System.IO
open SkiaSharp

/// Rasterizes the admitted single-column glyph repertoire from a local font into an 8x16 coverage atlas.
module FontAtlas =
    let private maximumFontBytes = 64L * 1024L * 1024L

    let buildFromFont (baseline: GlyphAtlas.Glyph array) (fontPath: string) =
        if String.IsNullOrWhiteSpace fontPath || not (Path.IsPathFullyQualified fontPath) then
            invalidArg "fontPath" "Avatar font path must be absolute."

        let info = FileInfo fontPath

        if not info.Exists then
            raise (FileNotFoundException("Avatar font file does not exist.", fontPath))

        if info.Length < 1L || info.Length > maximumFontBytes then
            invalidOp "Avatar font file must be between 1 byte and 64 MiB."

        use typeface = SKTypeface.FromFile fontPath

        if isNull typeface then
            invalidOp ("Unsupported or unreadable font file: " + fontPath)

        // Render on a 64x128 supersampled cell (8x8 subpixels per 8x16 sample).
        let cellWidth, cellHeight = 64, 128
        use font = new SKFont(typeface, 112.f)
        font.Edging <- SKFontEdging.Antialias
        font.Hinting <- SKFontHinting.None
        font.Subpixel <- true

        let metrics = font.Metrics
        let span = max 1.f (metrics.Descent - metrics.Ascent)

        if span > float32 cellHeight * 0.96f then
            font.Size <- font.Size * (float32 cellHeight * 0.92f / span)

        let adjusted = font.Metrics

        let baselineY =
            -adjusted.Ascent
            + (float32 cellHeight - (adjusted.Descent - adjusted.Ascent)) * 0.5f

        use bitmap =
            new SKBitmap(cellWidth, cellHeight, SKColorType.Gray8, SKAlphaType.Opaque)

        use canvas = new SKCanvas(bitmap)
        use paint = new SKPaint(Color = SKColors.White, IsAntialias = true)

        let rasterize (template: GlyphAtlas.Glyph) =
            if template.Codepoint = 32 then
                Some template
            elif not (font.ContainsGlyph template.Codepoint) then
                None
            else
                let text = Char.ConvertFromUtf32 template.Codepoint
                canvas.Clear SKColors.Black
                let advance = font.MeasureText text
                let x = (float32 cellWidth - advance) * 0.5f
                canvas.DrawText(text, x, baselineY, SKTextAlign.Left, font, paint)
                canvas.Flush()
                let pixels = bitmap.GetPixelSpan()
                let coverage = Array.zeroCreate<byte> GlyphAtlas.Samples
                let mutable nonZero = false

                for sy in 0..15 do
                    for sx in 0..7 do
                        let mutable sum = 0

                        for py in 0..7 do
                            let row = (sy * 8 + py) * cellWidth + sx * 8

                            for px in 0..7 do
                                sum <- sum + int pixels[row + px]

                        let averaged = byte ((sum + 32) / 64)

                        if averaged <> 0uy then
                            nonZero <- true

                        coverage[sy * 8 + sx] <- averaged

                if nonZero then
                    Some
                        { Codepoint = template.Codepoint
                          Imported = true
                          Coverage = coverage }
                else
                    None

        let calibrated = baseline |> Array.choose rasterize

        if calibrated.Length < 2 then
            invalidOp ("Font contains no printable glyphs from the avatar repertoire: " + fontPath)

        GlyphAtlas.encode calibrated

    let loadBytes (defaultAtlasPath: string) (fontPath: string option) =
        match fontPath with
        | None -> File.ReadAllBytes defaultAtlasPath
        | Some custom ->
            let baseline = GlyphAtlas.read defaultAtlasPath
            buildFromFont baseline custom
