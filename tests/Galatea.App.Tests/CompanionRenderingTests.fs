module Galatea.App.CompanionRenderingTests

open System
open System.Buffers.Binary
open System.IO
open System.IO.Compression
open System.Numerics
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open SkiaSharp
open Galatea.Avatar
open Galatea.Terminal

open Galatea.App.CompanionPackFixture

let private wingedPortrait (fixture: PackFixture) =
    fixture.Manifest(
        manifest
            .Replace("\"x\":8,\"y\":4", "\"x\":8,\"y\":8")
            .Replace("\"natural\":\"pose.png\"", "\"natural\":\"pose.png\",\"proud\":\"proud.png\"")
    )

    for file in [ "pose.png"; "proud.png" ] do
        use bitmap = new SKBitmap(32, 48)
        use canvas = new SKCanvas(bitmap)
        canvas.Clear SKColors.Transparent
        use paint = new SKPaint(Color = SKColors.Coral)
        canvas.DrawRect(SKRect(5.f, 6.f, 27.f, 46.f), paint)

        if file = "proud.png" then
            paint.Color <- SKColors.Red
            canvas.DrawRect(SKRect(0.f, 0.f, 6.f, 4.f), paint)
            canvas.DrawRect(SKRect(26.f, 0.f, 32.f, 4.f), paint)
            canvas.DrawRect(SKRect(12.f, 8.f, 20.f, 12.f), paint)
            paint.Color <- SKColors.White.WithAlpha 25uy
            canvas.DrawRect(SKRect(14.f, 2.f, 18.f, 4.f), paint)

        use image = SKImage.FromBitmap bitmap
        use png = image.Encode(SKEncodedImageFormat.Png, 100)
        File.WriteAllBytes(Path.Combine(fixture.Root, file), png.ToArray())

    fixture.Load()

let private renderRequest pack =
    {
        Pack = pack
        Pose = PoseSlot.Natural
        FaceKey = "calm_open"
        PreviousFaceKey = None
        DissolveProgress = 1.f
        Emote = EmoteOverlay.NoEmote
        FitCanvas = false
        Silhouette = false
        EmotesEnabled = true
        Columns = 12
        Rows = 6
        CellPixelWidth = 4
        CellPixelHeight = 8
        Mode = CellDisplay.Chars
        Color = StageColor.Color
        BackdropColor = struct (18uy, 22uy, 31uy)
        ForegroundColor = struct (232uy, 246uy, 245uy)
    }

let private cellBuffer (image: TerminalFrame.Image) =
    let buffer = CellBuffer(image.Width, image.Height)

    let bounds =
        {
            X = 0
            Y = 0
            Width = image.Width
            Height = image.Height
        }

    image.Draw(Painter(buffer, bounds, bounds))
    buffer

let private cellStyles image =
    let cells = cellBuffer image

    [
        for y in 0 .. cells.Height - 1 do
            for x in 0 .. cells.Width - 1 -> cells[x, y].Style
    ]

let private encodeWithColor bitmap placement cellWidth cellHeight mode color backdrop foreground columns rows =
    use cells = new CellFrame(columns, rows)

    CompanionEncoder.encode
        CompanionEncoder.packagedAtlas
        bitmap
        placement
        cellWidth
        cellHeight
        mode
        color
        backdrop
        foreground
        cells

    cells.Words.ToArray()

let private encodeBitmap bitmap placement cellWidth cellHeight mode backdrop foreground columns rows =
    encodeWithColor bitmap placement cellWidth cellHeight mode StageColor.Color backdrop foreground columns rows

let private encoderAlgorithmTests =
    let dark = struct (18uy, 22uy, 31uy)
    let light = struct (245uy, 241uy, 233uy)
    let ink = struct (95uy, 240uy, 205uy)

    let pixel backdrop bitmap =
        encodeBitmap bitmap (SKRect.Create(0.f, 0.f, 12.f, 24.f)) 4 8 CellDisplay.Pixel backdrop ink 3 3

    let lab = GlyphFitter.unpackLab

    testList
        "encoder algorithms"
        [
            testCase "Chars reconstructs a binary atlas mask and preserves faint coverage"
            <| fun () ->
                use bitmap = new SKBitmap(24, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                canvas.Clear SKColors.Transparent
                use paint = new SKPaint(Color = SKColors.Red)
                canvas.DrawRect(SKRect(0.f, 0.f, 8.f, 8.f), paint)
                paint.Color <- SKColors.Blue
                canvas.DrawRect(SKRect(0.f, 8.f, 8.f, 16.f), paint)
                paint.Color <- SKColors.White.WithAlpha 1uy
                canvas.DrawRect(SKRect(8.f, 0.f, 16.f, 16.f), paint)

                let words =
                    encodeBitmap bitmap (SKRect.Create(24.f, 16.f)) 8 16 CellDisplay.Chars dark ink 3 1

                Expect.sequenceEqual
                    words[..3]
                    [| 0x2580u; 0xff0000u; 0x0000ffu; 1u |]
                    "the atlas reconstructs both colors"

                Expect.equal words[5] 0x20u "faint flat art uses Space"
                Expect.equal words[8] 1u "any sampled coverage remains pickable"
                Expect.sequenceEqual words[10..13] [| 0x20u; 0x12161fu; 0x12161fu; 0u |] "fully empty cell"
            testCase "Chars filters in linear premultiplied light when shrinking or enlarging"
            <| fun () ->
                use bitmap = new SKBitmap(16, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                canvas.Clear SKColors.Transparent
                use paint = new SKPaint(Color = SKColors.Red)

                for x in 0..2..14 do
                    canvas.DrawRect(SKRect(float32 x, 0.f, float32 (x + 1), 16.f), paint)

                let words =
                    encodeBitmap
                        bitmap
                        (SKRect.Create(8.f, 16.f))
                        8
                        16
                        CellDisplay.Chars
                        (struct (0uy, 0uy, 255uy))
                        ink
                        1
                        1

                Expect.sequenceEqual
                    words[..3]
                    [| 0x20u; 0xbc00bcu; 0xbc00bcu; 1u |]
                    "half-covered red blends with blue in linear light"

                use small = new SKBitmap(2, 2, SKColorType.Rgba8888, SKAlphaType.Premul)
                use screen = new SKCanvas(small)
                screen.Clear(SKColor(128uy, 64uy, 32uy, 128uy))

                let words =
                    encodeBitmap
                        small
                        (SKRect.Create(-8.f, -16.f, 32.f, 64.f))
                        8
                        16
                        CellDisplay.Chars
                        (struct (0uy, 0uy, 0uy))
                        ink
                        1
                        1

                Expect.sequenceEqual
                    words[..3]
                    [| 0x20u; 0x5c2c14u; 0x5c2c14u; 1u |]
                    "premultiplied bytes are unassociated before linearization"
            testCase "Pixel region clamps writes and matches full-frame guards across strips"
            <| fun () ->
                use bitmap = new SKBitmap(270, 40, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                use paint = new SKPaint(Color = SKColors.OrangeRed)
                canvas.Clear SKColors.Transparent
                canvas.DrawRect(SKRect(248.f, 2.f, 270.f, 36.f), paint)
                paint.Color <- SKColors.Blue
                canvas.DrawRect(SKRect(254.f, 9.f, 260.f, 24.f), paint)
                canvas.Flush()

                let placement = SKRect.Create(-1.625f, -3.375f, 265.5f, 36.75f)
                let full = encodeBitmap bitmap placement 4 8 CellDisplay.Pixel dark ink 65 4
                use cells = new CellFrame(65, 4)
                cells.Buffer.AsSpan().Fill UInt32.MaxValue

                CompanionEncoder.encodeRegion
                    CompanionEncoder.packagedAtlas
                    bitmap
                    placement
                    4
                    8
                    CellDisplay.Pixel
                    StageColor.Color
                    false
                    dark
                    ink
                    cells
                    (SKRectI(63, -1, 68, 2))

                let actual = cells.Words.ToArray()

                for row = 0 to 3 do
                    for col = 0 to 64 do
                        let start = (row * 65 + col) * 5

                        for i = start to start + 4 do
                            let expected = if row < 2 && col >= 63 then full[i] else UInt32.MaxValue
                            Expect.equal actual[i] expected "only the clamped rectangle's five words change"
            testCase "Pixel packs RGB555 upper and lower halves and uses an inclusive half-alpha cutoff"
            <| fun () ->
                use bitmap = new SKBitmap(12, 24, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                use paint = new SKPaint(Color = SKColors.Blue)
                canvas.Clear SKColors.Red
                canvas.DrawRect(SKRect(0.f, 12.f, 12.f, 24.f), paint)
                let words = pixel dark bitmap

                Expect.sequenceEqual
                    words[20..23]
                    [| 0x2580u; 0xff0000u; 0x0000ffu; 1u |]
                    "upper red and lower blue use the RGB word order"

                canvas.Clear SKColors.Transparent
                paint.Color <- SKColors.White
                canvas.DrawRect(SKRect(4.f, 8.f, 6.f, 12.f), paint)
                paint.Color <- SKColors.White.WithAlpha 127uy
                canvas.DrawRect(SKRect(4.f, 12.f, 8.f, 16.f), paint)
                let words = pixel dark bitmap
                Expect.equal words[20] 0x2580u "exactly half the upper footprint survives"
                Expect.notEqual words[21] 0x12161fu "covered upper pixel gets art color"
                Expect.equal words[22] 0x12161fu "subthreshold lower pixel clears to exact backdrop"
                Expect.equal words[23] 1u "one surviving half permits picking"
                canvas.Clear(SKColors.White.WithAlpha 127uy)
                let words = pixel dark bitmap
                Expect.sequenceEqual words[20..23] [| 0x20u; 0x12161fu; 0x12161fu; 0u |] "both halves cut out"
            for color in StageColor.Ordered do
                testCase $"Pixel %A{color} includes exact half coverage after box reduction"
                <| fun () ->
                    use bitmap = new SKBitmap(48, 8, SKColorType.Rgba8888, SKAlphaType.Premul)
                    use canvas = new SKCanvas(bitmap)
                    use paint = new SKPaint(Color = SKColors.Red)
                    canvas.Clear SKColors.Transparent
                    canvas.DrawRect(SKRect(0.f, 0.f, 24.f, 4.f), paint)

                    let encode () =
                        encodeWithColor bitmap (SKRect.Create(4.f, 8.f)) 4 8 CellDisplay.Pixel color dark ink 1 1

                    let half = encode ()
                    Expect.equal half[0] 0x2580u "12-source-pixel taps retain the exact cutoff"
                    Expect.notEqual half[1] 0x12161fu "upper half has visible red ink"
                    Expect.equal half[2] 0x12161fu "lower half stays backdrop"

                    paint.BlendMode <- SKBlendMode.Clear
                    canvas.DrawRect(SKRect(0.f, 0.f, 1.f, 1.f), paint)
                    let less = encode ()
                    Expect.equal less[3] 0u "a one-texel reduction falls strictly below half coverage"

                testCase $"Pixel %A{color} retains the half-alpha box average of byte texels"
                <| fun () ->
                    use bitmap = new SKBitmap(16, 8, SKColorType.Rgba8888, SKAlphaType.Premul)
                    let pixels = bitmap.GetPixelSpan()
                    pixels.Clear()
                    let alphas = [| 0uy; 10uy; 250uy; 250uy |]

                    for y in 0..3 do
                        for x in 0..15 do
                            let i = y * bitmap.RowBytes + x * 4
                            let alpha = alphas[x % 4]
                            pixels[i] <- alpha
                            pixels[i + 3] <- alpha

                    let placement = SKRect.Create(4.f, 8.f)

                    let half = encodeWithColor bitmap placement 4 8 CellDisplay.Pixel color dark ink 1 1

                    Expect.equal half[0] 0x2580u "the upper half's 510/1020 coverage reaches the cutoff"
                    Expect.equal half[3] 1u "half coverage remains visible"
                    Expect.equal half[2] (GlyphFitter.rgbWord dark) "the transparent lower half stays backdrop"

            testCase "Pixel sel-out darkens the silhouette, preserves ink, and samples beyond the viewport"
            <| fun () ->
                use bitmap = new SKBitmap(20, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                use paint = new SKPaint(Color = SKColors.Coral)
                canvas.Clear SKColors.Transparent
                canvas.DrawRect(SKRect(4.f, 4.f, 16.f, 28.f), paint)

                let encode placement columns rows =
                    encodeBitmap bitmap placement 4 8 CellDisplay.Pixel dark ink columns rows

                let whole = encode (SKRect.Create(20.f, 32.f)) 5 4
                let clipped = encode (SKRect.Create(-8.f, -8.f, 20.f, 32.f)) 1 2
                let outline = whole[(5 + 1) * 5 + 1]
                let interior = whole[(5 + 2) * 5 + 1]
                Expect.isGreaterThan ((lab interior).X - (lab outline).X) 0.055f "selective outline visibly darkens"
                Expect.equal clipped[1] interior "offscreen neighbors prevent a false outline at the viewport edge"

                paint.Color <- SKColors.Black
                canvas.DrawRect(SKRect(4.f, 8.f, 8.f, 12.f), paint)
                let withInk = encode (SKRect.Create(20.f, 32.f)) 5 4
                Expect.equal withInk[(5 + 1) * 5 + 1] 0u "an edge already darker than the outline keeps its ink"
            testCase "Pixel retains connected dark ink and an isolated catchlight on a surviving footprint"
            <| fun () ->
                use bitmap = new SKBitmap(12, 24, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                use paint = new SKPaint(Color = SKColors.Black)
                let render () = (pixel dark bitmap)[21] |> lab |> _.X

                canvas.Clear(SKColor(170uy, 170uy, 170uy))
                paint.Color <- SKColors.Black
                canvas.DrawRect(SKRect(4.f, 8.f, 5.f, 9.f), paint)
                canvas.DrawRect(SKRect(5.f, 9.f, 6.f, 10.f), paint)
                let diagonal = render ()
                canvas.Clear(SKColor(170uy, 170uy, 170uy))
                canvas.DrawRect(SKRect(4.f, 8.f, 6.f, 9.f), paint)
                Expect.isGreaterThan (diagonal - render ()) 0.1f "only four-connected ink is reinforced"

                canvas.Clear(SKColor(65uy, 65uy, 65uy))
                let plain = render ()
                paint.Color <- SKColors.White
                canvas.DrawRect(SKRect(4.f, 8.f, 5.f, 9.f), paint)
                Expect.isGreaterThan (render () - plain) 0.35f "an isolated bright catchlight survives reduction"
            testCase "Pixel keeps a retained catchlight on a silhouette edge"
            <| fun () ->
                use bitmap = new SKBitmap(20, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                canvas.Clear SKColors.Transparent
                use paint = new SKPaint(Color = SKColor(65uy, 65uy, 65uy))
                canvas.DrawRect(SKRect(4.f, 4.f, 16.f, 28.f), paint)

                let edge, center = (5 + 1) * 5 + 1, (5 + 2) * 5 + 1

                let render () =
                    encodeBitmap bitmap (SKRect.Create(20.f, 32.f)) 4 8 CellDisplay.Pixel dark ink 5 4

                let plain = render ()
                Expect.isLessThan (lab plain[edge]).X (lab plain[center]).X "the untreated silhouette is outlined"
                paint.Color <- SKColors.White
                canvas.DrawRect(SKRect(4.f, 8.f, 5.f, 9.f), paint)
                canvas.DrawRect(SKRect(8.f, 8.f, 9.f, 9.f), paint)
                let highlighted = render ()

                Expect.equal
                    highlighted[edge]
                    highlighted[center]
                    "the edge retains the same catchlight as the interior"

                Expect.isGreaterThan
                    ((lab highlighted[edge]).X - (lab plain[edge]).X)
                    0.35f
                    "the catchlight stays bright"
            for backdrop, neutral in [ dark, 0.88f; light, 0.12f ] do
                testCase $"Mono cell modes use the neutral, naturally ordered fallback on %A{backdrop}"
                <| fun () ->
                    use bitmap = new SKBitmap(24, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
                    use canvas = new SKCanvas(bitmap)
                    use paint = new SKPaint(Color = SKColors.Black)
                    canvas.Clear SKColors.Transparent
                    canvas.DrawRect(SKRect(0.f, 0.f, 8.f, 16.f), paint)
                    paint.Color <- SKColors.White
                    canvas.DrawRect(SKRect(8.f, 0.f, 16.f, 16.f), paint)

                    let paper = GlyphFitter.rgbWord backdrop
                    let paperL = (lab paper).X
                    let low, high = min paperL neutral, max paperL neutral

                    let ramp t =
                        let lightness = low + (high - low) * (0.06f + 0.88f * t)
                        GlyphFitter.packLab (System.Numerics.Vector3(lightness, 0.f, 0.f))

                    // Use paper as ink to force the fallback; the 8-pixel pitch gives each cell solid source color.
                    for mode in [ CellDisplay.Chars; CellDisplay.Pixel ] do
                        let words =
                            encodeWithColor
                                bitmap
                                (SKRect.Create(24.f, 16.f))
                                8
                                16
                                mode
                                StageColor.Mono
                                backdrop
                                backdrop
                                3
                                1

                        Expect.equal words[1] (ramp 0.f) "black maps to the inset dark endpoint"

                        if mode = CellDisplay.Chars then
                            Expect.equal words[6] (ramp 1.f) "white maps to the inset light endpoint"

                        Expect.isGreaterThan
                            ((lab words[6]).X - (lab words[1]).X)
                            0.45f
                            "bright art stays bright on both palettes"

                        Expect.sequenceEqual
                            words[10..13]
                            [| 0x20u; paper; paper; 0u |]
                            "transparent matte and picking stay exact"

                    canvas.Clear(SKColors.White.WithAlpha 128uy)

                    let half =
                        encodeWithColor
                            bitmap
                            (SKRect.Create(24.f, 16.f))
                            8
                            16
                            CellDisplay.Chars
                            StageColor.Mono
                            backdrop
                            backdrop
                            3
                            1

                    let mapped = low + (high - low) * 0.94f
                    let inkLinear = System.Numerics.Vector3(mapped * mapped * mapped)
                    let paperLinear = GlyphFitter.unpackLinear paper
                    let mix = 128.f / 255.f
                    let expected = GlyphFitter.packLinear (inkLinear * mix + paperLinear * (1.f - mix))

                    Expect.sequenceEqual
                        half[..3]
                        [| 0x20u; expected; expected; 1u |]
                        "Chars maps straight sprite lightness before compositing alpha"

                    canvas.Clear SKColors.Transparent
                    paint.Color <- SKColors.White
                    canvas.DrawRect(SKRect(0.f, 0.f, 8.f, 8.f), paint)
                    paint.Color <- SKColors.Black
                    canvas.DrawRect(SKRect(0.f, 8.f, 8.f, 16.f), paint)

                    let fit =
                        encodeWithColor
                            bitmap
                            (SKRect.Create(24.f, 16.f))
                            8
                            16
                            CellDisplay.Chars
                            StageColor.Mono
                            backdrop
                            backdrop
                            3
                            1

                    Expect.sequenceEqual
                        fit[..3]
                        [| 0x2580u; ramp 1.f; ramp 0.f; 1u |]
                        "continuous Mono samples use the half block atlas fit"

            for backdrop, themeInk in [ dark, ink; light, struct (40uy, 83uy, 76uy) ] do
                testCase $"Pixel Mono retains ink and edge catchlights with an exact matte on %A{backdrop}"
                <| fun () ->
                    use bitmap = new SKBitmap(20, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
                    use canvas = new SKCanvas(bitmap)
                    use paint = new SKPaint(Color = SKColor(65uy, 65uy, 65uy))
                    canvas.Clear SKColors.Transparent
                    canvas.DrawRect(SKRect(4.f, 4.f, 16.f, 28.f), paint)

                    let edge, center = (5 + 1) * 5 + 1, (5 + 2) * 5 + 1

                    let encode () =
                        encodeWithColor
                            bitmap
                            (SKRect.Create(20.f, 32.f))
                            4
                            8
                            CellDisplay.Pixel
                            StageColor.Mono
                            backdrop
                            themeInk
                            5
                            4

                    let plain = encode ()
                    Expect.isLessThan (lab plain[edge]).X (lab plain[center]).X "sel-out floors the edge"
                    Expect.equal plain[6] (GlyphFitter.rgbWord backdrop) "uncovered half keeps exact paper"

                    paint.Color <- SKColors.White
                    canvas.DrawRect(SKRect(4.f, 8.f, 5.f, 9.f), paint)
                    canvas.DrawRect(SKRect(8.f, 8.f, 9.f, 9.f), paint)
                    let bright = encode ()
                    Expect.equal bright[edge] bright[center] "catchlights use the same ceiling on an edge or interior"
                    Expect.isGreaterThan ((lab bright[edge]).X - (lab plain[edge]).X) 0.13f "catchlights stay bright"

                    paint.Color <- SKColor(170uy, 170uy, 170uy)
                    canvas.DrawRect(SKRect(4.f, 4.f, 16.f, 28.f), paint)
                    paint.Color <- SKColors.Black
                    canvas.DrawRect(SKRect(8.f, 8.f, 9.f, 9.f), paint)
                    canvas.DrawRect(SKRect(9.f, 9.f, 10.f, 10.f), paint)
                    let diagonal = encode ()
                    paint.Color <- SKColor(170uy, 170uy, 170uy)
                    canvas.DrawRect(SKRect(9.f, 9.f, 10.f, 10.f), paint)
                    paint.Color <- SKColors.Black
                    canvas.DrawRect(SKRect(9.f, 8.f, 10.f, 9.f), paint)
                    let connected = encode ()

                    Expect.isLessThan
                        (lab connected[center]).X
                        (lab diagonal[center]).X
                        "connected ink takes the darker quantization"

            for color in StageColor.Ordered do
                testCase $"Pixel %A{color} ordered dither stays fixed across blink and viewport crop"
                <| fun () ->
                    use fixture = new PackFixture()
                    let gray = SKColor(102uy, 102uy, 102uy)
                    writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 gray false
                    writePng (Path.Combine(fixture.Root, "blink.png")) 16 12 SKColors.Black false

                    fixture.Manifest(
                        manifest.Replace("\"weary_open\":", "\"calm_blink\":\"blink.png\",\"weary_open\":")
                    )

                    use renderer = new CompanionRenderer()

                    let req =
                        { renderRequest (fixture.Load()) with
                            Columns = 28
                            Rows = 24
                            Mode = CellDisplay.Pixel
                            Color = color
                        }

                    let openEyes = renderer.Render req |> cellBuffer
                    let blink = renderer.Render { req with FaceKey = "calm_blink" } |> cellBuffer
                    Expect.notEqual openEyes[14, 4].Style blink[14, 4].Style "eyes changed"

                    let colors =
                        [
                            for y in 14..17 do
                                for x in 12..15 do
                                    let cell = openEyes[x, y]
                                    Expect.equal blink[x, y] cell "the unedited body keeps the same ordered pattern"
                                    yield cell.Style.Foreground
                        ]

                    if color = StageColor.Color then
                        Expect.equal
                            (Set.ofList colors)
                            (Set.ofList [ Rgb(99uy, 99uy, 99uy); Rgb(107uy, 107uy, 107uy) ])
                            "smooth interior uses both enclosing RGB555 levels"
                    else
                        Expect.hasLength (Set.ofList colors) 2 "smooth interior uses both enclosing ramp entries"

                    use bitmap = new SKBitmap(280, 240, SKColorType.Rgba8888, SKAlphaType.Premul)
                    use canvas = new SKCanvas(bitmap)
                    canvas.Clear gray

                    let encode placement columns rows =
                        encodeWithColor bitmap placement 4 8 CellDisplay.Pixel color dark ink columns rows

                    let full = encode (SKRect.Create(280.f, 240.f)) 70 30
                    let cropped = encode (SKRect.Create(-252.f, -40.f, 280.f, 240.f)) 5 5

                    for y in 0..4 do
                        for x in 0..4 do
                            let a, b = ((y + 5) * 70 + x + 63) * 5, (y * 5 + x) * 5

                            Expect.sequenceEqual
                                full[a .. a + 3]
                                cropped[b .. b + 3]
                                "crop matches the sprite phase across strips and bands"
            for color in StageColor.Ordered do
                testCase $"Braille %A{color} carves dark ink on dark backdrops and retains it on light ones"
                <| fun () ->
                    use bitmap = new SKBitmap(16, 32, SKColorType.Rgba8888, SKAlphaType.Premul)
                    use canvas = new SKCanvas(bitmap)
                    canvas.Clear(SKColor(221uy, 221uy, 221uy))

                    let encode backdrop =
                        encodeWithColor
                            bitmap
                            (SKRect.Create(16.f, 32.f))
                            8
                            16
                            CellDisplay.Braille
                            color
                            backdrop
                            ink
                            2
                            2

                    let plainDark, plainLight = encode dark, encode light
                    use paint = new SKPaint(Color = SKColors.Black)

                    for y in 0..4..28 do
                        canvas.DrawRect(SKRect(4.f, float32 y, 5.f, float32 (y + 4)), paint)

                    let linedDark, linedLight = encode dark, encode light

                    let dots (words: uint32 array) x =
                        System.Numerics.BitOperations.PopCount(words[x * 5] - 0x2800u)

                    Expect.isLessThan (dots linedDark 0) (dots plainDark 0) "dark line opens unlit gaps"
                    Expect.isGreaterThan (dots linedLight 0) (dots plainLight 0) "dark line becomes ink on light paper"
                    Expect.equal linedDark[2] 0x12161fu "dark background remains exact"
                    Expect.equal linedLight[2] 0xf5f1e9u "light background remains exact"
                    Expect.equal linedDark[3] 1u "stipple keeps art pickable"

                testCase $"Braille %A{color} ignores one-alpha stray dots and dark taps"
                <| fun () ->
                    use bitmap = new SKBitmap(8, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
                    use canvas = new SKCanvas(bitmap)

                    let encode () =
                        encodeWithColor bitmap (SKRect.Create(8.f, 16.f)) 8 16 CellDisplay.Braille color dark ink 1 1

                    canvas.Clear(SKColors.White.WithAlpha 1uy)
                    let faint = encode ()

                    Expect.sequenceEqual
                        faint[..3]
                        [| 0x20u; 0x12161fu; 0x12161fu; 0u |]
                        "faint pixels are neither drawn nor pickable"

                    let replaceTap color =
                        canvas.Clear SKColors.White

                        for y in 0..4..12 do
                            for x in 0..4..4 do
                                bitmap.SetPixel(x, y, color)

                        (encode ())[0]

                    let before = replaceTap SKColors.Transparent
                    let after = replaceTap (SKColors.Black.WithAlpha 1uy)
                    Expect.equal after before "isolated one-alpha black taps do not carve dots out of opaque white"
            testCase "Mono uses the theme ink's chroma and contrast while Braille keeps sprite hue"
            <| fun () ->
                use bitmap = new SKBitmap(8, 16, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                canvas.Clear SKColors.Coral

                for backdrop, ink in [ dark, ink; light, struct (40uy, 83uy, 76uy) ] do
                    let encode color =
                        encodeWithColor
                            bitmap
                            (SKRect.Create(8.f, 16.f))
                            8
                            16
                            CellDisplay.Braille
                            color
                            backdrop
                            ink
                            1
                            1

                    let mono, braille = encode StageColor.Mono, encode StageColor.Color
                    Expect.equal mono[0] braille[0] "dot masks share the same halftoning"
                    let theme = GlyphFitter.rgbWord ink |> lab
                    let paper = GlyphFitter.rgbWord backdrop |> lab
                    let tone = lab mono[1]
                    let mix = (tone.X - paper.X) / (theme.X - paper.X)
                    let spriteL = (lab 0xff7f50u).X
                    let expected = 0.38f + 0.36f * (if paper.X >= 0.5f then 1.f - spriteL else spriteL)
                    Expect.isLessThan (abs (mix - expected)) 0.008f "matches the legacy Braille Mono ramp"
                    Expect.equal mono[2] (GlyphFitter.rgbWord backdrop) "Mono leaves the exact backdrop"
                    Expect.equal mono[3] braille[3] "identical picking"
                    Expect.isLessThan (abs (tone.Y * theme.Z - tone.Z * theme.Y)) 0.0003f "theme hue is preserved"
                    Expect.isLessThan (tone.Y * (lab braille[1]).Y) 0.f "colored Braille retains coral rather than teal"
        ]

let private rendererTests =
    testList
        "renderer"
        [
            testCase "narrow stage yields"
            <| fun () ->
                Expect.isFalse (CompanionRenderer.shouldRender 19 8) "narrow"
                Expect.isFalse (CompanionRenderer.shouldRender 20 7) "short"
                Expect.isTrue (CompanionRenderer.shouldRender 20 8) "minimum"
            testList
                "encoders"
                [
                    for mode in CellDisplay.Ordered do
                        for backdrop, foreground in
                            [
                                struct (18uy, 22uy, 31uy), struct (232uy, 246uy, 245uy)
                                struct (245uy, 241uy, 233uy), struct (40uy, 83uy, 76uy)
                            ] do
                            testCase $"%A{mode} toggles and reuses Color and Mono on %A{backdrop}"
                            <| fun () ->
                                use fixture = new PackFixture()
                                use renderer = new CompanionRenderer()

                                let request =
                                    { renderRequest (fixture.Load()) with
                                        Mode = mode
                                        BackdropColor = backdrop
                                        ForegroundColor = foreground
                                    }

                                let monoRequest = { request with Color = StageColor.Mono }

                                let colored = renderer.Render request
                                let mono = renderer.Render monoRequest
                                Expect.equal renderer.CacheMisses 2L "color separates cache entries"

                                Expect.isTrue
                                    (obj.ReferenceEquals(colored, renderer.Render request))
                                    "returning to Color reuses its frame"

                                Expect.isTrue
                                    (obj.ReferenceEquals(mono, renderer.Render monoRequest))
                                    "returning to Mono reuses its frame"

                                Expect.equal renderer.CacheHits 2L "both colors reuse encoded frames"

                                let struct (r, g, b) = backdrop
                                let paper = Rgb(r, g, b)
                                let shadowRequest = { request with Silhouette = true }
                                let shadow = renderer.Render shadowRequest
                                Expect.equal renderer.CacheMisses 3L "the natural silhouette has its own cache key"

                                Expect.isTrue
                                    (obj.ReferenceEquals(shadow, renderer.Render shadowRequest))
                                    "repeat hover reuses shadow"

                                let shadowCells = cellBuffer shadow

                                Expect.notEqual
                                    (cellStyles shadow)
                                    (cellStyles colored)
                                    "sprite loses its original color"

                                let mutable tinted = false

                                for y in 0 .. shadow.Height - 1 do
                                    for x in 0 .. shadow.Width - 1 do
                                        Expect.equal
                                            (shadow.Hit(x, y))
                                            (colored.Hit(x, y))
                                            "alpha coverage survives tinting"

                                        for channel in
                                            [ shadowCells[x, y].Style.Foreground; shadowCells[x, y].Style.Background ] do
                                            if channel <> paper then
                                                match channel with
                                                | Rgb(red, green, blue) ->
                                                    let target =
                                                        if int r * 3 + int g * 6 + int b < 1280 then 255. else 0.

                                                    for before, after in [ r, red; g, green; b, blue ] do
                                                        let blend =
                                                            (float after - float before) / (target - float before)

                                                        Expect.isTrue
                                                            (blend >= -0.025 && blend <= 0.32)
                                                            "restrained light or dark shadow"

                                                    if abs (int red - int r) > 25 then
                                                        tinted <- true
                                                | _ -> failtest "Expected encoded RGB shadow"

                                Expect.isTrue tinted "opaque sprite cells survive"
                                let coloredCells = cellBuffer colored
                                let monoCells = cellBuffer mono

                                Expect.notEqual
                                    monoCells[6, 3].Style
                                    coloredCells[6, 3].Style
                                    "color change reaches the image"

                                for image, cells in [ colored, coloredCells; mono, monoCells ] do
                                    Expect.equal (image.Width, image.Height) (12, 6) "cell dimensions"

                                    Expect.equal
                                        (image.Hit(6, 3))
                                        (struct (0, 1.f - 3.5f / 6.f))
                                        "visible art is pickable at its row center"

                                    let struct (material, _) = image.Hit(0, 0)
                                    Expect.equal material -1 "transparent background not clickable"
                                    Expect.isNone image.GraphicsPayload "cell frame"
                                    Expect.equal cells[0, 0].Text " " "transparent margin is space"

                                    Expect.equal
                                        cells[0, 0].Style.Foreground
                                        paper
                                        "empty foreground is the exact backdrop"

                                    Expect.equal
                                        cells[0, 0].Style.Background
                                        paper
                                        "empty background is the exact backdrop"

                                    match mode with
                                    | CellDisplay.Chars -> Expect.equal cells[6, 3].Text " " "flat art uses Space"
                                    | CellDisplay.Pixel ->
                                        Expect.equal cells[6, 3].Text "▀" "logical pixels use a half block"
                                    | CellDisplay.Braille ->
                                        let code = Char.ConvertToUtf32(cells[6, 3].Text, 0)
                                        Expect.isTrue (code > 0x2800 && code <= 0x28ff) "visible Braille dots"
                                        Expect.equal cells[6, 3].Style.Background paper "Braille leaves exact paper"

                                for y in 0..5 do
                                    for x in 0..11 do
                                        Expect.equal (colored.Hit(x, y)) (mono.Hit(x, y)) "color keeps the pick mask"

                                        if mode = CellDisplay.Braille then
                                            Expect.equal
                                                coloredCells[x, y].Text
                                                monoCells[x, y].Text
                                                "all Braille dot masks match"

                                if mode = CellDisplay.Chars then
                                    Expect.equal
                                        coloredCells[6, 3].Style.Background
                                        (Rgb(220uy, 160uy, 100uy))
                                        "exact flat sprite color"
                ]
            testCase "request deduplication uses asset identity and visible dissolve steps"
            <| fun () ->
                use fixture = new PackFixture()
                let pack = fixture.Load()

                let source =
                    { renderRequest pack with
                        PreviousFaceKey = Some "calm_blink"
                        DissolveProgress = 0.25f
                    }

                let same request = source = request

                let reload =
                    { source with
                        Pack =
                            { pack with
                                DisplayName = "different metadata"
                                Faces = Map.empty
                            }
                        DissolveProgress = 0.38f
                    }

                Expect.isTrue
                    (same reload)
                    "equivalent asset identity and dissolve step ignore catalog metadata and maps"

                Expect.equal (hash source) (hash reload) "equal render inputs have the same hash"
                let before = GC.GetAllocatedBytesForCurrentThread()
                let mutable matches = 0

                for _ in 1..1024 do
                    if same reload then
                        matches <- matches + 1

                let bytes = GC.GetAllocatedBytesForCurrentThread() - before
                Expect.equal matches 1024 "all frame comparisons ran"
                Expect.equal bytes 0L "request equality allocates no managed memory"

                Expect.isFalse (same { reload with DissolveProgress = 0.66f }) "next dissolve step renders"

                Expect.isFalse
                    (same
                        { reload with
                            PreviousFaceKey = Some "cheerful"
                        })
                    "source face affects the dissolve"

                Expect.isFalse
                    (same
                        { reload with
                            Pack = { pack with AssetRevision = "updated" }
                        })
                    "revised in place"

                Expect.isFalse
                    (same
                        { reload with
                            Pack =
                                { pack with
                                    RootDirectory = fixture.Root + "-moved"
                                }
                        })
                    "same revision at another path"
            testCase "asset revisions refresh both bitmap and frame caches at the same paths"
            <| fun () ->
                use fixture = new PackFixture()
                use renderer = new CompanionRenderer()
                let original = fixture.Load()
                Expect.equal (fixture.Load()).AssetRevision original.AssetRevision "revision is deterministic"

                let req =
                    { renderRequest original with
                        FaceKey = "missing"
                    }

                let first = renderer.Render req

                let pixel image =
                    let cells = cellBuffer image
                    cells[6, 3].Style.Foreground

                Expect.equal (pixel first) (Rgb(220uy, 160uy, 100uy)) "original artwork"
                writePng original.Poses[PoseSlot.Natural] 32 48 SKColors.Magenta true
                let updated = fixture.Load()
                Expect.notEqual updated.AssetRevision original.AssetRevision "content changes revision"
                let next = renderer.Render { req with Pack = updated }
                Expect.equal (pixel next) (Rgb(255uy, 0uy, 255uy)) "retained renderer decodes new artwork"
                Expect.equal renderer.CacheMisses 2L "new revision misses frame cache"
                Expect.equal (pixel first) (Rgb(220uy, 160uy, 100uy)) "published old frame stays immutable"

                Expect.isTrue
                    (obj.ReferenceEquals(next, renderer.Render { req with Pack = fixture.Load() }))
                    "same revision stays cached"

            testList
                "Braille contrast"
                [
                    for name, color, backdrop in
                        [
                            "light on dark", SKColors.White, struct (0uy, 0uy, 0uy)
                            "dark on light", SKColors.Black, struct (255uy, 255uy, 255uy)
                        ] do
                        testCase name
                        <| fun () ->
                            use fixture = new PackFixture()
                            writePng (Path.Combine(fixture.Root, "pose.png")) 32 48 color true
                            use renderer = new CompanionRenderer()

                            let image =
                                renderer.Render
                                    { renderRequest (fixture.Load()) with
                                        Mode = CellDisplay.Braille
                                        FaceKey = "missing"
                                        BackdropColor = backdrop
                                    }

                            let cells = cellBuffer image

                            let visible =
                                [
                                    for y in 0 .. image.Height - 1 do
                                        for x in 0 .. image.Width - 1 do
                                            if Char.ConvertToUtf32(cells[x, y].Text, 0) > 0x2800 then
                                                yield cells[x, y]
                                ]

                            Expect.isNonEmpty visible "contrasting sprite has visible dots"
                            Expect.equal cells[6, 3].Text "⣿" "opaque interior lights every dot"

                            Expect.equal
                                cells[6, 3].Style.Foreground
                                (Rgb(color.Red, color.Green, color.Blue))
                                "lit samples set foreground"

                            Expect.equal
                                (let struct (material, _) = image.Hit(6, 3) in material)
                                0
                                "visible sprite is clickable"
                ]

            testCase "transparent natural pose uses the canvas and respects the alpha cutoff"
            <| fun () ->
                use fixture = new PackFixture()
                let path = Path.Combine(fixture.Root, "pose.png")
                writePng path 32 48 (SKColor(255uy, 255uy, 255uy, 25uy)) true
                let empty = fixture.Load()
                Expect.equal empty.NaturalBounds (SKRect.Create(32.f, 48.f)) "subthreshold pixels use the full canvas"
                Expect.equal empty.HeadBounds.Top 4.f "transparent columns retain the face top"
                writePng path 32 48 (SKColor(255uy, 255uy, 255uy, 26uy)) true
                Expect.equal (fixture.Load()).NaturalBounds (SKRect(4.f, 2.f, 28.f, 48.f)) "threshold is inclusive"

            testCase "an exterior pixel touching the exact head boundary cannot raise the head top"
            <| fun () ->
                use fixture = new PackFixture()
                fixture.Manifest(manifest.Replace("\"x\":8,\"y\":4,\"width\":16", "\"x\":13,\"y\":4,\"width\":10"))
                use bitmap = new SKBitmap(56, 48, SKColorType.Rgba8888, SKAlphaType.Premul)
                use canvas = new SKCanvas(bitmap)
                canvas.Clear SKColors.Transparent
                use paint = new SKPaint(Color = SKColors.White)
                canvas.DrawRect(SKRect(20.f, 1.f, 21.f, 2.f), paint)
                use image = SKImage.FromBitmap bitmap
                use png = image.Encode(SKEncodedImageFormat.Png, 100)
                File.WriteAllBytes(Path.Combine(fixture.Root, "pose.png"), png.ToArray())
                let pack = fixture.Load()
                Expect.isFalse pack.NaturalBounds.IsEmpty "the pose contributes opaque art"
                Expect.equal pack.HeadBounds.Left 12.f "protected left boundary"

                Expect.isGreaterThan
                    (21.f * (32.f / 56.f))
                    pack.HeadBounds.Left
                    "float32 scaling rounds the exterior edge inward"

                Expect.equal pack.HeadBounds.Top 4.f "touching at x = 12 does not overlap"
            testCase "one head-protected transform fills physical viewports across poses"
            <| fun () ->
                use fixture = new PackFixture()
                let root = fixture.Root

                fixture.Manifest(
                    manifest
                        .Replace("\"x\":8,\"y\":4", "\"x\":11,\"y\":8")
                        .Replace("\"rotation_deg\":0", "\"rotation_deg\":25")
                        .Replace("\"natural\":\"pose.png\"", "\"natural\":\"pose.png\",\"proud\":\"proud.png\"")
                )
                // The pose PNG is twice the manifest resolution. Red hair rises and widens on the proud pose.
                for pose in [ "pose"; "proud" ] do
                    use bitmap = new SKBitmap(64, 96)
                    use canvas = new SKCanvas(bitmap)
                    canvas.Clear SKColors.Transparent
                    use paint = new SKPaint(Color = SKColors.Coral)
                    canvas.DrawRect(SKRect(10.f, 20.f, 54.f, 88.f), paint)
                    paint.Color <- SKColors.Red
                    let inset = if pose = "proud" then 0.f else 4.f
                    canvas.DrawRect(SKRect(18.f + inset, 6.f + inset, 46.f - inset, 20.f), paint)
                    use image = SKImage.FromBitmap bitmap
                    use png = image.Encode(SKEncodedImageFormat.Png, 100)
                    File.WriteAllBytes(Path.Combine(root, pose + ".png"), png.ToArray())

                let pack = fixture.Load()
                Expect.equal pack.NaturalBounds (SKRect(5.f, 5.f, 27.f, 44.f)) "natural bounds in manifest coordinates"
                Expect.isLessThanOrEqual pack.HeadBounds.Top 3.f "includes higher pose"
                Expect.isGreaterThan pack.HeadBounds.Right 29.f "rotated face with margin"
                use renderer = new CompanionRenderer()

                for columns, rows in [ 160, 40; 100, 30; 80, 40; 50, 40; 30, 14 ] do
                    let req =
                        { renderRequest pack with
                            Columns = columns
                            Rows = rows
                            CellPixelWidth = 8
                            CellPixelHeight = 16
                            FaceKey = "missing"
                        }

                    let w, h =
                        float32 (columns * req.CellPixelWidth), float32 (rows * req.CellPixelHeight)

                    let placement = CompanionRenderer.placement pack w h
                    let scale = placement.Width / float32 pack.Canvas.Width

                    let projected =
                        SKRect(
                            placement.Left + pack.HeadBounds.Left * scale,
                            placement.Top + pack.HeadBounds.Top * scale,
                            placement.Left + pack.HeadBounds.Right * scale,
                            placement.Top + pack.HeadBounds.Bottom * scale
                        )

                    Expect.isTrue
                        (SKRect(-0.001f, -0.001f, w + 0.001f, h + 0.001f).Contains projected)
                        "entire rotated face and all pose hair fit"

                    let natural = renderer.Render req
                    let proud = renderer.Render { req with Pose = PoseSlot.Proud }
                    let cells = cellBuffer proud

                    let masks =
                        GlyphCatalog.glyphs ()
                        |> Array.map (fun g -> g.Codepoint, g.Coverage)
                        |> Map.ofArray

                    let isHair =
                        function
                        | Rgb(r, g, b) -> r >= 210uy && g <= 45uy && b <= 40uy
                        | _ -> false

                    let red =
                        [
                            for y in 0 .. rows - 1 do
                                for x in 0 .. columns - 1 do
                                    let cell = cells[x, y]
                                    let fg, bg = isHair cell.Style.Foreground, isHair cell.Style.Background

                                    if fg || bg then
                                        let mask = masks[Char.ConvertToUtf32(cell.Text, 0)]

                                        for i = 0 to 127 do
                                            if (if mask[i] >= 128uy then fg else bg) then
                                                yield x * 8 + i % 8, y * 16 + i / 8
                        ]

                    Expect.isNonEmpty red "hair visible"
                    let xs, ys = List.unzip red
                    let hairWidth = float32 (List.max xs - List.min xs + 1) / 8.f
                    let hairHeight = float32 (List.max ys - List.min ys + 1) / 16.f

                    Expect.isLessThanOrEqual
                        (abs (hairWidth - 14.f * scale / 8.f))
                        1.5f
                        "unclipped projected hair width"

                    Expect.isLessThanOrEqual
                        (abs (hairHeight - 7.f * scale / 16.f))
                        1.5f
                        "unclipped projected hair height"

                    Expect.isLessThanOrEqual (List.min ys / 16) 2 "head near top"
                    Expect.isGreaterThan (List.min xs / 8) 0 "left hair edge inside viewport"
                    Expect.isLessThan (List.max xs / 8) (columns - 1) "right hair edge inside viewport"
                    let center = columns / 2
                    Expect.equal (let struct (m, _) = proud.Hit(center, rows - 1) in m) 0 "torso reaches last row"

                    for y in rows / 2 .. rows - 1 do
                        for x in 0 .. columns - 1 do
                            let struct (hit, _) = proud.Hit(x, y)
                            Expect.equal (natural.Hit(x, y)) (proud.Hit(x, y)) "pose change leaves torso fixed"

                            let cell = cells[x, y]
                            let backdrop = Rgb(18uy, 22uy, 31uy)

                            let visible =
                                cell.Style.Background <> backdrop
                                || (cell.Text <> " " && cell.Style.Foreground <> backdrop)

                            Expect.equal
                                (hit >= 0)
                                visible
                                "picking aligns with character color even when the glyph is Space"

            testCase "off-column wings leave the protected head fixed and the portrait fills the height"
            <| fun () ->
                use fixture = new PackFixture()
                let pack = wingedPortrait fixture
                Expect.equal pack.NaturalBounds (SKRect(5.f, 6.f, 27.f, 46.f)) "only Natural defines the body bounds"

                Expect.equal
                    pack.HeadBounds
                    (SKRect(6.4f, 6.f, 25.6f, 20.f))
                    "only opaque pixels in face columns lift Top"

                use renderer = new CompanionRenderer()

                let req =
                    { renderRequest pack with
                        Columns = 40
                        Rows = 40
                        CellPixelWidth = 8
                        CellPixelHeight = 16
                        FaceKey = "missing"
                    }

                let placement = CompanionRenderer.placement pack 320.f 640.f
                let scale = placement.Width / float32 pack.Canvas.Width
                Expect.equal (pack.NaturalBounds.Height * scale) 640.f "portrait fills 100% of the viewport height"

                for pose in [ PoseSlot.Natural; PoseSlot.Proud ] do
                    let frame = renderer.Render { req with Pose = pose }

                    for row in [ 0; req.Rows - 1 ] do
                        let struct (hit, _) = frame.Hit(req.Columns / 2, row)
                        Expect.equal hit 0 "portrait reaches both the first and last row"

            testCase "a 20×40 vertical slit protects the head and bottom-aligns the torso across poses"
            <| fun () ->
                use fixture = new PackFixture()
                let pack = wingedPortrait fixture
                use renderer = new CompanionRenderer()

                let req =
                    { renderRequest pack with
                        Columns = 20
                        Rows = 40
                        CellPixelWidth = 8
                        CellPixelHeight = 16
                        FaceKey = "missing"
                    }

                let w, h = 160.f, 640.f
                let placement = CompanionRenderer.placement pack w h
                let scale = placement.Width / float32 pack.Canvas.Width
                let head = pack.HeadBounds

                let projected =
                    SKRect(
                        placement.Left + head.Left * scale,
                        placement.Top + head.Top * scale,
                        placement.Left + head.Right * scale,
                        placement.Top + head.Bottom * scale
                    )

                Expect.isLessThan scale (h / pack.NaturalBounds.Height) "face width limits height fit"

                Expect.isTrue
                    (SKRect(-0.001f, 0.f, w + 0.001f, h).Contains projected)
                    "protected head is inside the slit"

                Expect.isLessThanOrEqual
                    (abs (placement.Top + pack.NaturalBounds.Bottom * scale - h))
                    0.001f
                    "bottom alignment"

                let natural = renderer.Render req
                let proud = renderer.Render { req with Pose = PoseSlot.Proud }
                let naturalCells, proudCells = cellBuffer natural, cellBuffer proud
                let center = req.Columns / 2
                let faceRow = int ((placement.Top + 10.f * scale) / float32 req.CellPixelHeight)

                Expect.notEqual
                    naturalCells[center, faceRow].Style.Foreground
                    proudCells[center, faceRow].Style.Foreground
                    "poses differ"

                // Bilinear sampling extends the support of the proud-only wings and faint tuft by half a texel.
                let addedArt =
                    [
                        SKRect(-0.5f, -0.5f, 6.5f, 4.5f)
                        SKRect(25.5f, -0.5f, 32.5f, 4.5f)
                        SKRect(13.5f, 1.5f, 18.5f, 4.5f)
                    ]

                let mutable newHits = 0

                for row in 0 .. req.Rows - 1 do
                    for column in 0 .. req.Columns - 1 do
                        let left = (float32 (column * req.CellPixelWidth) - placement.Left) / scale
                        let top = (float32 (row * req.CellPixelHeight) - placement.Top) / scale
                        let right = left + float32 req.CellPixelWidth / scale
                        let bottom = top + float32 req.CellPixelHeight / scale

                        let canGainCoverage =
                            addedArt
                            |> List.exists (fun art ->
                                left < art.Right && right > art.Left && top < art.Bottom && bottom > art.Top)

                        let struct (oldHit, oldHeight) = natural.Hit(column, row)
                        let struct (newHit, newHeight) = proud.Hit(column, row)
                        Expect.equal newHeight oldHeight "pose changes leave the stage height fixed"

                        if oldHit <> newHit then
                            Expect.isTrue canGainCoverage $"only the added art changes coverage at %d{column},%d{row}"
                            Expect.equal (oldHit, newHit) (-1, 0) "faint new coverage is pickable"
                            newHits <- newHits + 1

                Expect.isGreaterThan newHits 0 "subthreshold pose details still contribute sampled coverage"
                let struct (hit, _) = proud.Hit(center, req.Rows - 1)
                Expect.equal hit 0 "the torso reaches the bottom row"
            testCase "face dissolve endpoints and intermediate remain distinct while body stays locked"
            <| fun () ->
                use fixture = new PackFixture()
                use renderer = new CompanionRenderer()

                let req =
                    { renderRequest (fixture.Load()) with
                        FaceKey = "weary_open"
                        PreviousFaceKey = Some "calm_open"
                    }

                let start = renderer.Render { req with DissolveProgress = 0.f }
                let middle = renderer.Render { req with DissolveProgress = 0.5f }
                let finish = renderer.Render { req with DissolveProgress = 1.f }
                Expect.notEqual (cellStyles middle) (cellStyles start) "distinct intermediate"
                Expect.notEqual (cellStyles middle) (cellStyles finish) "distinct endpoint"
                let a, b = cellBuffer start, cellBuffer middle
                Expect.equal a[6, 4].Style b[6, 4].Style "body remains fixed"
            testCase "missing poses and face suffixes fall back gracefully"
            <| fun () ->
                use fixture = new PackFixture()
                use renderer = new CompanionRenderer()
                fixture.Manifest(manifest.Replace("\"cheerful\":\"green.png\"", "\"cheerful\":\"blue.png\""))
                let req = renderRequest (fixture.Load())
                let natural = renderer.Render req
                let fallback = renderer.Render { req with Pose = PoseSlot.Duty }
                Expect.isTrue (obj.ReferenceEquals(natural, fallback)) "resolved pose cache key"

                let cheerful = renderer.Render { req with FaceKey = "cheerful" } |> cellStyles

                let noFace =
                    renderer.Render
                        { req with
                            Pack = { req.Pack with Faces = Map.empty }
                        }
                    |> cellStyles

                let missingSuffix =
                    renderer.Render
                        { req with
                            FaceKey = "cheerful_lip_small"
                        }
                    |> cellStyles

                let unknownFace =
                    renderer.Render { req with FaceKey = "unknown_open" } |> cellStyles

                Expect.notEqual cheerful (cellStyles natural) "cheerful and calm faces are distinguishable"
                Expect.notEqual cheerful noFace "the cheerful face contributes to the rendered cells"
                Expect.equal missingSuffix cheerful "an unavailable suffix uses the base emotion face"
                Expect.equal unknownFace noFace "an unknown emotion leaves the natural pose art visible"
            testCase "LRU quantizes dissolve retains hot frames and disposes cleanly"
            <| fun () ->
                use fixture = new PackFixture()
                use renderer = new CompanionRenderer(maxCachedFrames = 2)
                let req = renderRequest (fixture.Load())
                let a = renderer.Render req

                let b =
                    { req with
                        FaceKey = "weary_open"
                        PreviousFaceKey = Some "calm_open"
                        DissolveProgress = 0.30f
                    }

                let first = renderer.Render b
                let quantized = renderer.Render { b with DissolveProgress = 0.34f }
                Expect.isTrue (obj.ReferenceEquals(first, quantized)) "four dissolve cache steps"
                renderer.Render req |> ignore
                renderer.Render { req with FaceKey = "missing" } |> ignore
                Expect.equal renderer.CachedCount 2 "bounded cache"
                Expect.isTrue (obj.ReferenceEquals(a, renderer.Render req)) "recent entry retained"
                Expect.equal renderer.CacheHits 3L "cache hits"
                renderer.Render b |> ignore
                Expect.equal renderer.CacheMisses 4L "eviction causes miss"
                (renderer :> IDisposable).Dispose()
                (renderer :> IDisposable).Dispose()
                Expect.equal renderer.CachedCount 0 "dispose clears frames"

                Expect.throwsT<ObjectDisposedException>
                    (fun () -> renderer.Render req |> ignore)
                    "disposed owner refuses render"

                Expect.throwsT<ArgumentException>
                    (fun () -> new CompanionRenderer(maxCachedFrames = 0) |> ignore)
                    "capacity must be positive"
            testCase "frame LRU evicts by packed bytes and retains a single oversized frame"
            <| fun () ->
                use fixture = new PackFixture()

                let req =
                    { renderRequest (fixture.Load()) with
                        Columns = 12
                        Rows = 6
                        Mode = CellDisplay.Pixel
                    }

                use renderer =
                    new CompanionRenderer(64, CompanionEncoder.packagedAtlas, maxCachedFrameBytes = 2880L)

                let first = renderer.Render req
                let second = { req with FaceKey = "weary_open" }
                renderer.Render second |> ignore
                Expect.equal renderer.CachedCount 2 "two 1440-byte frames fit exactly"
                renderer.Render req |> ignore
                renderer.Render { req with FaceKey = "cheerful" } |> ignore
                Expect.equal renderer.CachedCount 2 "byte budget evicts below the count limit"
                Expect.isTrue (obj.ReferenceEquals(first, renderer.Render req)) "the hot frame survives"
                renderer.Render second |> ignore
                Expect.equal renderer.CacheMisses 4L "the oldest frame was evicted"

                let oversized = { req with Columns = 25 }
                let large = renderer.Render oversized
                Expect.equal renderer.CachedCount 1 "the newest 3000-byte frame can exceed the budget on its own"
                Expect.isTrue (obj.ReferenceEquals(large, renderer.Render oversized)) "the oversized frame is reusable"
                renderer.Render req |> ignore
                Expect.equal renderer.CachedCount 1 "a newer frame replaces the oversized frame"
                renderer.Render second |> ignore
                Expect.equal renderer.CachedCount 2 "eviction releases the exact bytes"
            testCase "procedural emotes and supplied overlay toggle"
            <| fun () ->
                use fixture = new PackFixture()
                use renderer = new CompanionRenderer()

                let req = renderRequest (fixture.Load())

                let plain = renderer.Render req

                for emote in [ EmoteOverlay.Sweatdrop; EmoteOverlay.Sparkle; EmoteOverlay.SleepZzz ] do
                    let decorated = renderer.Render { req with Emote = emote }
                    Expect.notEqual (cellStyles decorated) (cellStyles plain) "visible cue"

                    let hidden =
                        renderer.Render
                            { req with
                                Emote = emote
                                EmotesEnabled = false
                            }

                    Expect.equal (cellStyles hidden) (cellStyles plain) "emotes off"

                let pack =
                    { req.Pack with
                        Overlays = Map.ofList [ EmoteOverlay.Sparkle, Path.Combine(fixture.Root, "green.png") ]
                    }

                Expect.notEqual
                    (renderer.Render
                        { req with
                            Pack = pack
                            Emote = EmoteOverlay.Sparkle
                        }
                     |> cellStyles)
                    (cellStyles plain)
                    "pack overlay"
        ]

let private incrementalTests =
    testList
        "incremental frames"
        [
            testCase "a different pack with the same asset revision invalidates dirty reuse"
            <| fun () ->
                use fixture = new PackFixture()
                use renderer = new CompanionRenderer()
                use cold = new CompanionRenderer()

                let request =
                    { renderRequest (fixture.Load()) with
                        Mode = CellDisplay.Pixel
                    }

                let updated =
                    { request with
                        Pack =
                            { request.Pack with
                                Poses =
                                    request.Pack.Poses.Add(PoseSlot.Natural, Path.Combine(fixture.Root, "green.png"))
                            }
                    }

                let original = renderer.Render request |> cellStyles
                let rendered = renderer.Render updated |> cellStyles
                Expect.equal renderer.IncrementalFrames 0L "pack mismatch requires a cold encode"
                Expect.equal rendered (cold.Render updated |> cellStyles) "new pack matches a cold render"
                Expect.notEqual rendered original "the changed pose is drawn"

            for mode in CellDisplay.Ordered do
                for color in StageColor.Ordered do
                    testCase $"%A{mode} %A{color} matches cold encodes word for word"
                    <| fun () ->
                        use fixture = new PackFixture()

                        fixture.Manifest(
                            """{"schema_version":1,"id":"deepseek","display_name":"Whale","author":"Test Artist","license":"CC BY-NC-SA 4.0","license_file":"LICENSE.txt","model_match":["deepseek"],"canvas":{"width":288,"height":432},"face_rect":{"x":119,"y":67,"width":64,"height":48,"rotation_deg":31},"poses":{"natural":"pose.png"},"faces":{"natural":{"calm_open":"green.png","calm_blink":"blue.png","calm_lip_small":"lip.png","weary_open":"blue.png"}},"overlays":{"sparkle":"green.png"}}"""
                        )

                        writePng (Path.Combine(fixture.Root, "pose.png")) 288 432 (SKColor(220uy, 160uy, 100uy)) false
                        writePng (Path.Combine(fixture.Root, "lip.png")) 16 12 (SKColor(245uy, 70uy, 50uy, 191uy)) false
                        let pack = fixture.Load()

                        let words (image: TerminalFrame.Image) =
                            let data = Array.zeroCreate<uint32>(image.Width * image.Height * 5)
                            image.CopyWordsTo(data.AsSpan())
                            data

                        for columns, rows, cellWidth, cellHeight in [ 28, 38, 8, 16; 71, 12, 4, 8 ] do
                            use renderer = new CompanionRenderer(maxCachedFrames = 2)

                            let req =
                                { renderRequest pack with
                                    Columns = columns
                                    Rows = rows
                                    CellPixelWidth = cellWidth
                                    CellPixelHeight = cellHeight
                                    Mode = mode
                                    Color = color
                                }

                            let original = renderer.Render req
                            let initialWords = words original

                            renderer.Render
                                { req with
                                    ForegroundColor = struct (50uy, 238uy, 179uy)
                                }
                            |> ignore

                            let blink = { req with FaceKey = "calm_blink" }
                            let lip = { req with FaceKey = "calm_lip_small" }

                            let dissolve =
                                { req with
                                    FaceKey = "weary_open"
                                    PreviousFaceKey = Some "calm_open"
                                    DissolveProgress = 0.33f
                                }

                            let decorated =
                                { dissolve with
                                    DissolveProgress = 0.67f
                                    Emote = EmoteOverlay.Sweatdrop
                                }

                            let mutable previousWords = initialWords

                            for next in
                                [
                                    blink
                                    lip
                                    dissolve
                                    { dissolve with
                                        PreviousFaceKey = Some "calm_lip_small"
                                    }
                                    decorated
                                    { decorated with
                                        Emote = EmoteOverlay.Sparkle
                                    }
                                    { decorated with
                                        Emote = EmoteOverlay.SleepZzz
                                    }
                                    { decorated with EmotesEnabled = false }
                                ] do
                                use cold = new CompanionRenderer()
                                let before = renderer.IncrementalFrames
                                let actual = renderer.Render next |> words
                                let expected = cold.Render next |> words

                                Expect.equal
                                    renderer.IncrementalFrames
                                    (before + 1L)
                                    "cache miss encodes only the dirty cells"

                                Expect.sequenceEqual actual expected "all five words per cell"

                                if next = blink || next = lip || next = dissolve then
                                    Expect.notEqual actual previousWords "the face update changes visible cells"

                                previousWords <- actual

                            Expect.sequenceEqual (words original) initialWords "the original image remains immutable"
        ]


let tests =
    testList
        "companion rendering/unit"
        [
            encoderAlgorithmTests
            rendererTests
            incrementalTests
            testList
                "edges"
                [
                    for mode in CellDisplay.Ordered do
                        testCase $"scrim preserves picking in %A{mode}"
                        <| fun () ->
                            use fixture = new PackFixture()
                            use renderer = new CompanionRenderer()

                            let image =
                                renderer.Render
                                    { renderRequest (fixture.Load()) with
                                        Mode = mode
                                    }

                            let cells = cellBuffer image
                            let visible = image.Hit(6, 3)
                            let struct (material, _) = visible
                            Expect.equal material 0 "visible art is pickable"
                            cells.DimRect(0, 0, image.Width, image.Height, Rgb(0uy, 0uy, 0uy), 1.)

                            Expect.equal
                                cells[0, 0].Style.Background
                                (Rgb(0uy, 0uy, 0uy))
                                "scrim changes empty cell color"

                            let struct (material, _) = image.Hit(0, 0)
                            Expect.equal material -1 "scrim cannot make empty space pickable"
                            Expect.equal (image.Hit(6, 3)) visible "scrim preserves the visible cell's hit and height"
                    testCase "transparent face dissolve preserves coverage"
                    <| fun () ->
                        use fixture = new PackFixture()
                        writePng (Path.Combine(fixture.Root, "green.png")) 16 12 (SKColor(0uy, 255uy, 0uy, 128uy)) false
                        writePng (Path.Combine(fixture.Root, "blue.png")) 16 12 (SKColor(0uy, 0uy, 255uy, 128uy)) false
                        use renderer = new CompanionRenderer()

                        let req =
                            { renderRequest (fixture.Load()) with
                                FaceKey = "weary_open"
                                PreviousFaceKey = Some "calm_open"
                            }

                        let middle = renderer.Render { req with DissolveProgress = 0.34f } |> cellBuffer

                        match middle[6, 1].Style.Background with
                        | Rgb(r, g, b) ->
                            Expect.isTrue
                                (g > 50uy && b > 40uy && r > 90uy)
                                "weighted translucent patches preserve underlying base"
                        | color -> failtestf "Expected truecolor, got %A" color
                    testCase "large cell pixels retain cell dimensions and corrupt assets are rejected"
                    <| fun () ->
                        use fixture = new PackFixture()
                        let pack = fixture.Load()
                        use renderer = new CompanionRenderer()

                        let req =
                            { renderRequest pack with
                                Columns = 17
                                CellPixelWidth = 128
                            }

                        let image = renderer.Render req
                        Expect.equal (image.Width, image.Height) (17, 6) "terminal dimensions"
                        Expect.isNone image.GraphicsPayload "large cells still use text"

                        Expect.throwsT<ArgumentException>
                            (fun () ->
                                renderer.Render
                                    { req with
                                        DissolveProgress = Single.NaN
                                    }
                                |> ignore)
                            "nonfinite dissolve"

                        File.WriteAllBytes(Path.Combine(fixture.Root, "pose.png"), [| 1uy |])
                        use fresh = new CompanionRenderer()

                        Expect.throwsT<InvalidDataException>
                            (fun () -> fresh.Render(renderRequest pack) |> ignore)
                            "corrupt image refusal"
                ]
        ]
