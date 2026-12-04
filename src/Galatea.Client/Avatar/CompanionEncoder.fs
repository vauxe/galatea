namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Runtime.Intrinsics
open System.Threading.Tasks
open SkiaSharp

exception internal CompanionAtlasUnavailable of string

module internal CompanionEncoder =
    open GlyphFitter

    let atlas load =
        lazy
            (try
                compile (load ())
             with (:? IOException | :? InvalidDataException | :? UnauthorizedAccessException) as error ->
                 raise (CompanionAtlasUnavailable $"Companion chars unavailable (glyphs.bin): %s{error.Message}"))

    let packagedAtlas = atlas GlyphCatalog.glyphs

    let private linearPremul =
        Array.init (256 * 256) (fun index ->
            let alpha, channel = index / 256, index % 256

            if alpha = 0 then
                0.f
            elif alpha = 255 then
                linear8[channel]
            else
                let straight = min 1.f (float32 channel / float32 alpha)

                srgbToLinear straight * (float32 alpha / 255.f))

    [<Struct>]
    type private Source =
        {
            Width: int
            Height: int
            RowBytes: int
            Left: float
            Top: float
            CellWidth: float
            CellHeight: float
        }

    [<Struct>]
    type private Footprint =
        {
            Start: float
            End: float
            First: int
            Last: int
            Scale: float
            Box: bool
        }

    let private footprint origin pitch index =
        let start = origin + float index * pitch

        if pitch >= 1. then
            let finish = origin + float (index + 1) * pitch

            {
                Start = start
                End = finish
                First = int (floor start)
                Last = int (ceil finish) - 1
                Scale = 1. / (finish - start)
                Box = true
            }
        else
            let center = start + (pitch - 1.) * 0.5
            let first = int (floor center)

            {
                Start = center
                End = 0.
                First = first
                Last = first + 1
                Scale = 1.
                Box = false
            }

    let private weight (axis: Footprint) index =
        if axis.Box then
            (min axis.End (float (index + 1)) - max axis.Start (float index)) * axis.Scale
        else
            1. - abs (axis.Start - float index)

    [<Struct>]
    type private Tap = { First: int; Last: int; Offset: int }

    [<Struct>]
    type private Axis =
        {
            Taps: Tap array
            Weights: float array
        }

    let private axisTable extent origin pitch first count =
        // Adjacent box taps share boundaries, so only a boundary texel can be stored twice.
        let weights =
            Array.zeroCreate<float>(if pitch >= 1. then extent + count else 2 * count)

        let taps = Array.zeroCreate<Tap> count
        let mutable offset = 0

        for i = 0 to count - 1 do
            let tap = footprint origin pitch (first + i)
            let lo, hi = max 0 tap.First, min (extent - 1) tap.Last

            taps[i] <-
                {
                    First = lo
                    Last = hi
                    Offset = offset
                }

            for index = lo to hi do
                weights[offset] <- weight tap index
                offset <- offset + 1

        { Taps = taps; Weights = weights }

    let private sample (pixels: Span<byte>) rowBytes (xs: Axis) (ys: Axis) x y =
        let x = xs.Taps[x]
        let y = ys.Taps[y]
        let mutable sum = Vector256<float>.Zero

        for py = y.First to y.Last do
            let wy = ys.Weights[y.Offset + (py - y.First)]
            let row = py * rowBytes

            for px = x.First to x.Last do
                let index = row + px * 4
                let alpha = int pixels[index + 3]

                if alpha <> 0 then
                    let offset = alpha * 256

                    let premul =
                        Vector256.Create(
                            float linearPremul[offset + int pixels[index]],
                            float linearPremul[offset + int pixels[index + 1]],
                            float linearPremul[offset + int pixels[index + 2]],
                            float alpha / 255.
                        )

                    sum <- sum + premul * (wy * xs.Weights[x.Offset + (px - x.First)])

        sum

    let private toSample (value: Vector256<float>) =
        Vector4(
            float32 (value.GetElement 0),
            float32 (value.GetElement 1),
            float32 (value.GetElement 2),
            float32 (value.GetElement 3)
        )

    let private rgb (value: Vector4) = Vector3(value.X, value.Y, value.Z)

    let private canvasPhase origin pitch =
        let phase = int (floor (origin / pitch + 0.5))
        ((phase % 4) + 4) % 4

    let private threshold x y = (bayer4 x y + 0.5f) / 16.f

    let private write (buffer: uint32 array) columns rows col row glyph foreground background visible =
        let index = (row * columns + col) * 5
        buffer[index] <- glyph
        buffer[index + 1] <- foreground
        buffer[index + 2] <- background
        buffer[index + 3] <- if visible then 1u else 0u
        buffer[index + 4] <- BitConverter.SingleToUInt32Bits(1.f - (float32 row + 0.5f) / float32 rows)

    let private monoRamp backdrop foreground =
        let paper, themeInk = unpackLab backdrop, unpackLab foreground

        let ink =
            if abs (themeInk.X - paper.X) >= 0.35f then
                themeInk
            else
                Vector3((if paper.X < 0.5f then 0.88f else 0.12f), 0.f, 0.f)

        let low, high = min paper.X ink.X, max paper.X ink.X
        struct (low, high - low, ink.Y * 0.35f, ink.Z * 0.35f)

    let private shadowRamp (struct (r, g, b)) =
        let target = if int r * 3 + int g * 6 + int b < 1280 then 255.f else 0.f

        let tone amount =
            let blend channel =
                byte (float32 channel + (target - float32 channel) * amount)

            unpackLab (rgbWord (struct (blend r, blend g, blend b)))

        let a, b = tone 0.18f, tone 0.26f
        struct (min a.X b.X, abs (a.X - b.X), (a.Y + b.Y) * 0.5f, (a.Z + b.Z) * 0.5f)

    let inline private rampColor struct (low, span, inkY, inkZ) (lightness: float32) =
        let t = Math.Clamp(lightness, 0.f, 1.f)
        gamutLinear (Vector3(low + span * (0.06f + 0.88f * t), inkY, inkZ))

    let private charsBand
        (pixels: Span<byte>)
        rowBytes
        xs
        ys
        buffer
        columns
        rows
        (region: SKRectI)
        backdrop
        ramp
        templates
        =
        let background = unpackLinear backdrop
        let samples = Array.zeroCreate<Vector3> 128
        let integral = Array.zeroCreate<Vector4> 153

        for row = region.Top to region.Bottom - 1 do
            for col = region.Left to region.Right - 1 do
                let tx = (col - region.Left) * 8
                let ty = (row - region.Top) * 16
                let mutable minAlpha, maxAlpha = 1.f, 0.f
                let mutable first = Vector3.Zero
                let mutable flat = true

                for y = 0 to 15 do
                    for x = 0 to 7 do
                        let value = sample pixels rowBytes xs ys (tx + x) (ty + y) |> toSample
                        minAlpha <- min minAlpha value.W
                        maxAlpha <- max maxAlpha value.W

                        let sprite =
                            match ramp with
                            | ValueSome ramp when value.W > 0.f ->
                                rampColor ramp (linearToLab (rgb value / value.W)).X * value.W
                            | _ -> rgb value

                        let color = sprite + background * (1.f - min 1.f value.W)
                        let index = y * 8 + x

                        if index = 0 then
                            first <- color
                        elif flat then
                            flat <- Vector3.DistanceSquared(first, color) <= 1e-12f

                        samples[index] <- color

                if maxAlpha = 0.f then
                    write buffer columns rows col row 0x20u backdrop backdrop false
                elif flat then
                    let color = packLinear first
                    write buffer columns rows col row 0x20u color color true
                else
                    for i = 0 to 127 do
                        samples[i] <- linearToLab samples[i]

                    let fit = fitCell templates integral samples col row (minAlpha >= 0.999999f)
                    write buffer columns rows col row fit.Codepoint fit.Foreground fit.Background true

    [<Struct; RequireQualifiedAccess>]
    type private Feature =
        | None
        | Ink
        | Catchlight

    [<Struct>]
    type private Shade =
        {
            Lab: Vector3
            Alpha: float32
            MinLightness: float32
            Feature: Feature
        }

    type private TapScratch() =
        member val Colors = Array.zeroCreate<Vector4> 16
        member val Lightness = Array.zeroCreate<float32> 16
        member val Sorted = Array.zeroCreate<float32> 16

    let private taps (pixels: Span<byte>) rowBytes xs ys (scratch: TapScratch) x y =
        let colors = scratch.Colors
        let mutable sum = Vector256<float>.Zero

        for dy = 0 to 3 do
            for dx = 0 to 3 do
                let value = sample pixels rowBytes xs ys (x + dx) (y + dy)
                colors[dy * 4 + dx] <- toSample value
                sum <- sum + value

        toSample (sum * 0.0625)

    let private subcell (scratch: TapScratch) (mean: Vector4) =
        let mutable minimum = 1.f

        for tap in scratch.Colors do
            if tap.W >= 0.25f then
                minimum <- min minimum (linearToLab (rgb tap / tap.W)).X

        {
            Lab = linearToLab (rgb mean / mean.W)
            Alpha = mean.W
            MinLightness = minimum
            Feature = Feature.None
        }

    let private supportedInk (values: float32 array) limit index =
        (index % 4 <> 0 && values[index - 1] <= limit)
        || (index % 4 <> 3 && values[index + 1] <= limit)
        || (index >= 4 && values[index - 4] <= limit)
        || (index < 12 && values[index + 4] <= limit)

    let private pixelShade (scratch: TapScratch) (mean: Vector4) =
        let colors, lightness, sorted = scratch.Colors, scratch.Lightness, scratch.Sorted
        let mutable count = 0

        for i = 0 to 15 do
            let tap = colors[i]

            if tap.W >= 0.5f then
                let light = (linearToLab (rgb tap / tap.W)).X
                lightness[i] <- light
                sorted[count] <- light
                count <- count + 1
            else
                lightness[i] <- Single.PositiveInfinity

        Array.Sort(sorted, 0, count)
        let median = (sorted[(count - 1) / 2] + sorted[count / 2]) * 0.5f
        let mutable dark, bright = Vector4.Zero, Vector4.Zero
        let mutable darkCount, brightCount = 0, 0
        let mutable darkExcursion, brightExcursion = 0.f, 0.f

        for i = 0 to 15 do
            let light = lightness[i]

            if light <= median - 0.10f then
                darkCount <- darkCount + 1

                if supportedInk lightness (median - 0.05f) i then
                    dark <- dark + colors[i]
                    darkExcursion <- max darkExcursion (median - light)
            elif light <> Single.PositiveInfinity && light >= median + 0.18f then
                bright <- bright + colors[i]
                brightCount <- brightCount + 1
                brightExcursion <- max brightExcursion (light - median)

        let ink = darkCount <= 4 && dark.W > 0.f

        let shine =
            count >= 8
            && brightCount >= 1
            && brightCount <= 3
            && (brightCount > 1 || brightExcursion >= 0.22f)

        let average = rgb mean / mean.W

        let color, feature =
            if ink && (not shine || darkExcursion >= brightExcursion) then
                Vector3.Lerp(average, rgb dark / dark.W, 0.55f), Feature.Ink
            elif shine then
                Vector3.Lerp(average, rgb bright / bright.W, 0.60f), Feature.Catchlight
            else
                average, Feature.None

        {
            Lab = linearToLab color
            Alpha = mean.W
            MinLightness = 0.f
            Feature = feature
        }

    let private linear555 =
        Array.init 32 (fun level -> srgbToLinear (float32 level / 31.f))

    let private quantize555 value threshold strength =
        let mutable low, high = 0, 31

        while high - low > 1 do
            let middle = (low + high) / 2

            if value < linear555[middle] then
                high <- middle
            else
                low <- middle

        let fraction = (value - linear555[low]) / (linear555[high] - linear555[low])

        let level =
            if fraction >= 0.5f + strength * (threshold - 0.5f) then
                high
            else
                low

        uint32 ((level <<< 3) ||| (level >>> 2))

    let private surrounded (line: Shade array) (above: Shade array) (below: Shade array) index =
        line[index].Alpha >= 0.5f
        && line[index - 1].Alpha >= 0.5f
        && line[index + 1].Alpha >= 0.5f
        && above[index].Alpha >= 0.5f
        && below[index].Alpha >= 0.5f

    let private pixelColor backdrop (ramp: uint32 array option) phase (lines: Shade array array) row index =
        let previous, current, next =
            lines[(row + 4) % 5], lines[row % 5], lines[(row + 1) % 5]

        let pixel = current[index]

        if pixel.Alpha < 0.5f then
            backdrop
        else
            let lab = pixel.Lab
            let interior = surrounded current previous next index

            let shade, outlined =
                if interior || pixel.Feature = Feature.Catchlight then
                    lab, false
                else
                    let outerAbove, outerBelow = lines[(row + 3) % 5], lines[(row + 2) % 5]

                    let reference =
                        if surrounded current previous next (index - 1) then
                            current[index - 1]
                        elif surrounded current previous next (index + 1) then
                            current[index + 1]
                        elif surrounded previous outerAbove current index then
                            previous[index]
                        elif surrounded next current outerBelow index then
                            next[index]
                        elif surrounded previous outerAbove current (index - 1) then
                            previous[index - 1]
                        elif surrounded previous outerAbove current (index + 1) then
                            previous[index + 1]
                        elif surrounded next current outerBelow (index - 1) then
                            next[index - 1]
                        elif surrounded next current outerBelow (index + 1) then
                            next[index + 1]
                        else
                            pixel

                    let outline = reference.Lab
                    let light = max 0.f (outline.X - 0.08f)

                    if lab.X <= light then
                        lab, false
                    else
                        Vector3(light, outline.Y * 1.05f, outline.Z * 1.05f), true

            let smooth differs =
                interior
                && pixel.Feature = Feature.None
                && not (
                    differs current[index - 1].Lab
                    || differs current[index + 1].Lab
                    || differs previous[index].Lab
                    || differs next[index].Lab
                )

            match ramp with
            | Some shades ->
                let level = Math.Clamp(shade.X, 0.f, 1.f) * 15.f

                let quantized =
                    if pixel.Feature = Feature.Catchlight then
                        ceil level
                    elif outlined || pixel.Feature = Feature.Ink then
                        floor level
                    else
                        let split =
                            if smooth (fun neighbor -> abs (lab.X - neighbor.X) >= 0.12f) then
                                phase
                            else
                                0.5f

                        let lower = floor level
                        if level - lower >= split then lower + 1.f else lower

                shades[int quantized]
            | None ->
                let strength =
                    if smooth (fun neighbor -> Vector3.DistanceSquared(lab, neighbor) >= 0.0144f) then
                        0.75f
                    else
                        0.f

                let color = gamutLinear shade

                (quantize555 color.X phase strength <<< 16)
                ||| (quantize555 color.Y phase strength <<< 8)
                ||| quantize555 color.Z phase strength

    let private pixelBand
        (pixels: Span<byte>)
        source
        xs
        ys
        (buffer: uint32 array)
        columns
        rows
        (region: SKRectI)
        backdrop
        ramp
        =
        let size = 64
        let lines = Array.init 5 (fun _ -> Array.zeroCreate<Shade>(size + 4))
        let scratch = TapScratch()
        let pitchX, pitchY = source.CellWidth, source.CellHeight * 0.5
        let phaseX, phaseY = canvasPhase source.Left pitchX, canvasPhase source.Top pitchY
        let start, finish = region.Top * 2, region.Bottom * 2

        // An extra sample beyond the outline guard classifies interior neighbors on the guard itself.
        for left in region.Left .. size .. region.Right - 1 do
            let width = min size (region.Right - left)
            let tx = (left - region.Left) * 4

            for sy = start - 2 to finish + 1 do
                let line = lines[(sy + 5) % 5]

                for index = 0 to width + 3 do
                    let mean =
                        taps pixels source.RowBytes xs ys scratch (tx + index * 4) ((sy - start + 2) * 4)

                    line[index] <-
                        if mean.W >= 0.5f then
                            pixelShade scratch mean
                        else
                            Unchecked.defaultof<Shade>

                let y = sy - 2

                if y >= start then
                    let current = lines[y % 5]

                    for dx = 0 to width - 1 do
                        let col, i = left + dx, dx + 2
                        let cell = ((y / 2) * columns + col) * 5
                        let covered = current[i].Alpha >= 0.5f
                        let phase = threshold (phaseX + col) (phaseY + y)
                        let color = pixelColor backdrop ramp phase lines y i

                        if y % 2 = 0 then
                            buffer[cell + 1] <- color
                            buffer[cell + 3] <- if covered then 1u else 0u
                        else
                            let visible = covered || buffer[cell + 3] = 1u
                            let glyph = if visible then 0x2580u else 0x20u
                            write buffer columns rows col (y / 2) glyph buffer[cell + 1] color visible

    let private dots = [| 0; 3; 1; 4; 2; 5; 6; 7 |]

    let private dotBand
        (pixels: Span<byte>)
        source
        xs
        ys
        buffer
        columns
        rows
        (region: SKRectI)
        backdrop
        foreground
        mono
        shadow
        =
        let scratch = TapScratch()
        let subcells = Array.zeroCreate<Shade> 8
        let lightBackdrop = (unpackLab backdrop).X >= 0.5f
        let themeInk, paper = unpackLab foreground, unpackLab backdrop
        let pitchX, pitchY = source.CellWidth * 0.5, source.CellHeight * 0.25
        let phaseX, phaseY = canvasPhase source.Left pitchX, canvasPhase source.Top pitchY

        for row = region.Top to region.Bottom - 1 do
            for col = region.Left to region.Right - 1 do
                let tx = (col - region.Left) * 8
                let ty = (row - region.Top) * 16
                let mutable coverage, lightness = 0.f, 0.f
                let mutable best = 0

                for i = 0 to 7 do
                    let mean =
                        taps pixels source.RowBytes xs ys scratch (tx + (i % 2) * 4) (ty + (i / 2) * 4)

                    let shade =
                        if mean.W > 0.f then
                            subcell scratch mean
                        else
                            Unchecked.defaultof<Shade>

                    subcells[i] <- shade
                    coverage <- coverage + shade.Alpha
                    lightness <- lightness + shade.Lab.X * shade.Alpha

                    if shade.Alpha > subcells[best].Alpha then
                        best <- i

                if subcells[best].Alpha < 0.1f then
                    write buffer columns rows col row 0x20u backdrop backdrop false
                else
                    let reference = lightness / coverage
                    let mutable mask = 0
                    let mutable sum = Vector3.Zero
                    let mutable weight = 0.f

                    for i = 0 to 7 do
                        let shade = subcells[i]

                        if shade.Alpha > 0.15f then
                            let l = shade.Lab.X
                            let ink = smoothstep 0.035f 0.25f (reference - shade.MinLightness)
                            let shine = 0.16f * smoothstep 0.025f 0.25f (l - reference)
                            let density = smoothstep 0.08f 1.f l + shine - 0.55f * ink

                            let tone = Math.Clamp((if lightBackdrop then 1.f - density else density), 0.f, 1.f)
                            let occupancy = smoothstep 0.2f 0.6f shade.Alpha
                            let phase = threshold (phaseX + col * 2 + i % 2) (phaseY + row * 4 + i / 2)

                            if tone * occupancy >= phase then
                                let chroma = Vector2(shade.Lab.Y, shade.Lab.Z).Length()
                                let w = shade.Alpha * (1.f + 5.f * chroma)
                                sum <- sum + shade.Lab * w
                                weight <- weight + w
                                mask <- mask ||| (1 <<< dots[i])

                    let color =
                        if mask = 0 then
                            mask <- 1 <<< dots[best]
                            subcells[best].Lab
                        else
                            sum / weight

                    let fg =
                        match shadow with
                        | ValueSome ramp -> packLinear (rampColor ramp color.X)
                        | ValueNone when mono ->
                            let tone = if lightBackdrop then 1.f - color.X else color.X
                            let amount = 0.38f + 0.36f * tone

                            packLab (
                                Vector3(
                                    paper.X + (themeInk.X - paper.X) * amount,
                                    themeInk.Y * amount,
                                    themeInk.Z * amount
                                )
                            )
                        | ValueNone ->
                            let shadow = 1.f - color.X

                            if lightBackdrop then
                                packLab (Vector3(color.X * 0.90f, color.Y, color.Z))
                            else
                                let saturation = 1.f + 0.16f * shadow

                                packLab (
                                    Vector3(
                                        color.X + 0.09f * shadow * shadow,
                                        color.Y * saturation,
                                        color.Z * saturation
                                    )
                                )

                    write buffer columns rows col row (0x2800u + uint32 mask) fg backdrop true

    let private samplingSource (bitmap: SKBitmap) (placement: SKRect) cellWidth cellHeight =
        let width, height = float placement.Width, float placement.Height

        {
            Width = bitmap.Width
            Height = bitmap.Height
            RowBytes = bitmap.RowBytes
            Left = -float placement.Left * float bitmap.Width / width
            Top = -float placement.Top * float bitmap.Height / height
            CellWidth = float cellWidth * float bitmap.Width / width
            CellHeight = float cellHeight * float bitmap.Height / height
        }

    let private tapsPerCell mode =
        if mode = CellDisplay.Pixel then
            struct (4, 8)
        else
            struct (8, 16)

    let private firstCell limit (before: int -> bool) =
        let mutable lo, hi = 0, limit

        while lo < hi do
            let mid = (lo + hi) / 2

            if before mid then lo <- mid + 1 else hi <- mid

        lo

    let private affectedAxis origin pitch taps count guard start finish =
        let first =
            firstCell (count + 2 * guard) (fun cell ->
                let tap = footprint origin pitch ((cell - guard + 1) * taps - 1)

                if tap.Box then
                    tap.End <= float start
                else
                    tap.Start <= float (start - 1))
            - guard

        let last =
            firstCell (count + 2 * guard) (fun cell ->
                let tap = footprint origin pitch ((cell - guard) * taps)
                tap.Start < float finish)
            - guard

        if first >= last then
            struct (first, first)
        else
            struct (max 0 (first - guard), min count (last + guard))

    let affectedCells bitmap placement cellWidth cellHeight mode columns rows (dirty: SKRectI) =
        let source = samplingSource bitmap placement cellWidth cellHeight
        let struct (tapsX, tapsY) = tapsPerCell mode
        let guardX, guardY = if mode = CellDisplay.Pixel then 2, 1 else 0, 0

        // Include offscreen logical pixels because Pixel's outline samples its guards there.
        let struct (left, right) =
            affectedAxis source.Left (source.CellWidth / float tapsX) tapsX columns guardX dirty.Left dirty.Right

        let struct (top, bottom) =
            affectedAxis source.Top (source.CellHeight / float tapsY) tapsY rows guardY dirty.Top dirty.Bottom

        SKRectI(left, top, min columns right, min rows bottom)

    let encodeRegion
        (templates: Lazy<Template array>)
        bitmap
        placement
        cellWidth
        cellHeight
        mode
        color
        silhouette
        backdrop
        foreground
        (cells: CellFrame)
        (region: SKRectI)
        =
        let columns, rows = cells.Columns, cells.Rows

        let region =
            SKRectI(max 0 region.Left, max 0 region.Top, min columns region.Right, min rows region.Bottom)

        if region.Width > 0 && region.Height > 0 then
            let source = samplingSource bitmap placement cellWidth cellHeight
            let buffer = cells.Buffer

            let shadow =
                if silhouette then
                    ValueSome(shadowRamp backdrop)
                else
                    ValueNone

            let backdrop, foreground = rgbWord backdrop, rgbWord foreground

            let atlas =
                if mode = CellDisplay.Chars then
                    templates.Value
                else
                    Array.empty

            let mono = color = StageColor.Mono

            let ramp =
                match shadow with
                | ValueSome _ -> shadow
                | ValueNone when mono -> ValueSome(monoRamp backdrop foreground)
                | ValueNone -> ValueNone

            let pixelRamp =
                match mode, ramp with
                | CellDisplay.Pixel, ValueSome ramp ->
                    Some(Array.init 16 (fun level -> packLinear (rampColor ramp (float32 level / 15.f))))
                | _ -> None

            let struct (tapsX, tapsY) = tapsPerCell mode
            let guardX, guardY = if mode = CellDisplay.Pixel then 8, 8 else 0, 0
            let pitchX, pitchY = source.CellWidth / float tapsX, source.CellHeight / float tapsY

            let xs =
                axisTable
                    source.Width
                    source.Left
                    pitchX
                    (region.Left * tapsX - guardX)
                    (region.Width * tapsX + 2 * guardX)

            let workers = min region.Height (min 8 Environment.ProcessorCount)

            let band worker =
                let first = region.Top + worker * region.Height / workers
                let last = region.Top + (worker + 1) * region.Height / workers
                let bandRegion = SKRectI(region.Left, first, region.Right, last)

                let ys =
                    axisTable
                        source.Height
                        source.Top
                        pitchY
                        (first * tapsY - guardY)
                        ((last - first) * tapsY + 2 * guardY)

                let pixels = bitmap.GetPixelSpan()

                match mode with
                | CellDisplay.Chars ->
                    charsBand pixels source.RowBytes xs ys buffer columns rows bandRegion backdrop ramp atlas
                | CellDisplay.Pixel -> pixelBand pixels source xs ys buffer columns rows bandRegion backdrop pixelRamp
                | CellDisplay.Braille ->
                    dotBand pixels source xs ys buffer columns rows bandRegion backdrop foreground mono shadow

            if workers = 1 then
                band 0
            else
                Parallel.For(0, workers, ParallelOptions(MaxDegreeOfParallelism = workers), band)
                |> ignore

    let encode templates bitmap placement cellWidth cellHeight mode color backdrop foreground (cells: CellFrame) =
        encodeRegion
            templates
            bitmap
            placement
            cellWidth
            cellHeight
            mode
            color
            false
            backdrop
            foreground
            cells
            (SKRectI(0, 0, cells.Columns, cells.Rows))
