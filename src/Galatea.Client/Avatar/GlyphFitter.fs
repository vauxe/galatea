namespace Galatea.Avatar

open System
open System.Numerics
open System.Runtime.CompilerServices
open System.Runtime.InteropServices

module internal GlyphFitter =
    let srgbToLinear value =
        if value <= 0.04045f then
            value / 12.92f
        else
            MathF.Pow((value + 0.055f) / 1.055f, 2.4f)

    let linear8 = Array.init 256 (fun value -> srgbToLinear (float32 value / 255.f))

    let private midpoints =
        Array.init 255 (fun value -> srgbToLinear ((float32 value + 0.5f) / 255.f))

    let private linearTo8 =
        Array.init 4097 (fun value ->
            let index = Array.BinarySearch(midpoints, float32 value / 4096.f)
            if index < 0 then ~~~index else index + 1)

    let private channel8 value =
        let value = Math.Clamp(value, 0.f, 1.f)
        let index = linearTo8[int (value * 4096.f)]

        if index < 255 && value >= midpoints[index] then
            index + 1
        else
            index

    let rgbWord struct (r: byte, g: byte, b: byte) =
        (uint32 r <<< 16) ||| (uint32 g <<< 8) ||| uint32 b

    let packLinear (rgb: Vector3) =
        (uint32 (channel8 rgb.X) <<< 16)
        ||| (uint32 (channel8 rgb.Y) <<< 8)
        ||| uint32 (channel8 rgb.Z)

    let unpackLinear (word: uint32) =
        Vector3(linear8[int (word >>> 16)], linear8[int (word >>> 8 &&& 255u)], linear8[int (word &&& 255u)])

    let linearToLab (rgb: Vector3) =
        let l =
            MathF.Cbrt(Vector3.Dot(rgb, Vector3(0.4122214708f, 0.5363325363f, 0.0514459929f)))

        let m =
            MathF.Cbrt(Vector3.Dot(rgb, Vector3(0.2119034982f, 0.6806995451f, 0.1073969566f)))

        let s =
            MathF.Cbrt(Vector3.Dot(rgb, Vector3(0.0883024619f, 0.2817188376f, 0.6299787005f)))

        let root = Vector3(l, m, s)

        Vector3(
            Vector3.Dot(root, Vector3(0.2104542553f, 0.7936177850f, -0.0040720468f)),
            Vector3.Dot(root, Vector3(1.9779984951f, -2.4285922050f, 0.4505937099f)),
            Vector3.Dot(root, Vector3(0.0259040371f, 0.7827717662f, -0.8086757660f))
        )

    let private lmsToLinear (lms: Vector3) =
        Vector3(
            Vector3.Dot(lms, Vector3(4.0767416621f, -3.3077115913f, 0.2309699292f)),
            Vector3.Dot(lms, Vector3(-1.2684380046f, 2.6097574011f, -0.3413193965f)),
            Vector3.Dot(lms, Vector3(-0.0041960863f, -0.7034186147f, 1.7076147010f))
        )

    let private gamutLow = -0.000001f
    let private gamutHigh = 1.000001f

    let private inGamut (rgb: Vector3) =
        Vector3.Min(rgb, Vector3 gamutHigh).Equals rgb
        && Vector3.Max(rgb, Vector3 gamutLow).Equals rgb

    let inline private sampleLms (neutral: Vector3) (direction: Vector3) (scale: float32) =
        let lms = neutral + scale * direction
        lmsToLinear (lms * lms * lms)

    let private lmsLimit lightness delta =
        if delta > 0.f then (1.f - lightness) / delta
        elif delta < 0.f then -lightness / delta
        else Single.PositiveInfinity

    [<Literal>]
    let private maxCuts = 8

    [<Struct; InlineArray(maxCuts)>]
    type private GamutCuts =
        val mutable first: float32

    let private addCut (cuts: Span<float32>) (count: byref<int>) extent fraction =
        if fraction > 0.f && fraction < 1.f then
            cuts[count] <- fraction * extent
            count <- count + 1

    let private addExtrema (cuts: Span<float32>) (count: byref<int>) extent d0 d1 d2 =
        if min d0 (min d1 d2) < 0.f && max d0 (max d1 d2) > 0.f then
            let a = d0 - 2.f * d1 + d2
            let b = 2.f * (d1 - d0)

            if a = 0.f then
                addCut cuts &count extent (-d0 / b)
            else
                let discriminant = b * b - 4.f * a * d0

                if discriminant > 0.f then
                    let q = -0.5f * (b + MathF.CopySign(MathF.Sqrt discriminant, b))
                    addCut cuts &count extent (q / a)
                    addCut cuts &count extent (d0 / q)

    let inline private crossesLimit below value =
        if below then value < gamutLow else value > gamutHigh

    let private outerGamutScale lightness (neutral: Vector3) (direction: Vector3) =
        // The cube roots of LMS stay in [0, 1] for every legal linear sRGB color.
        let extent =
            min (lmsLimit lightness direction.X) (min (lmsLimit lightness direction.Y) (lmsLimit lightness direction.Z))

        let endpoint = neutral + extent * direction
        let p0 = sampleLms neutral direction 0.f
        let p3 = sampleLms neutral direction extent
        let p1 = lmsToLinear (neutral * neutral * endpoint)
        let p2 = lmsToLinear (neutral * endpoint * endpoint)
        let d0 = p1 - p0
        let d1 = p2 - p1
        let d2 = p3 - p2
        let mutable storage = GamutCuts()
        let cuts = MemoryMarshal.CreateSpan(&storage.first, maxCuts)
        cuts[0] <- 0.f
        cuts[1] <- extent
        let mutable count = 2
        addExtrema cuts &count extent d0.X d1.X d2.X
        addExtrema cuts &count extent d0.Y d1.Y d2.Y
        addExtrema cuts &count extent d0.Z d1.Z d2.Z

        for i = 1 to count - 1 do
            let cut = cuts[i]
            let mutable j = i

            while j > 0 && cut.CompareTo(cuts[j - 1]) < 0 do
                cuts[j] <- cuts[j - 1]
                j <- j - 1

            cuts[j] <- cut

        // All channels are monotone between adjacent extrema. Check the furthest interval first.
        let mutable i = count - 1
        let mutable boundary = 0.f

        while i > 0 do
            let start = cuts[i - 1]
            let finish = cuts[i]
            let first = sampleLms neutral direction start
            let mutable exit = finish
            let mutable color = sampleLms neutral direction exit

            for channel = 0 to 2 do
                let value = color[channel]

                if value < gamutLow || value > gamutHigh then
                    let below = value < gamutLow

                    if crossesLimit below first[channel] then
                        exit <- start
                        color <- first
                    else
                        let mutable low = start
                        let mutable high = exit

                        for _ = 1 to 20 do
                            let middle = (low + high) * 0.5f
                            let candidate = sampleLms neutral direction middle

                            if crossesLimit below candidate[channel] then
                                high <- middle
                            else
                                low <- middle

                        exit <- low
                        color <- sampleLms neutral direction exit

            if inGamut color then
                boundary <- exit
                i <- 0
            else
                i <- i - 1

        boundary

    let gamutLinear (lab: Vector3) =
        let lab = Vector3(Math.Clamp(lab.X, 0.f, 1.f), lab.Y, lab.Z)
        let neutral = Vector3 lab.X

        let direction =
            Vector3(
                0.3963377774f * lab.Y + 0.2158037573f * lab.Z,
                -0.1055613458f * lab.Y - 0.0638541728f * lab.Z,
                -0.0894841775f * lab.Y - 1.2914855480f * lab.Z
            )

        let requested = sampleLms neutral direction 1.f

        let rgb =
            if inGamut requested then
                requested
            else
                let boundary = outerGamutScale lab.X neutral direction
                // A ray can reenter the gamut near blue. Channel clipping bridges that internal gap continuously.
                if boundary >= 1.f then
                    requested
                else
                    sampleLms neutral direction boundary

        Vector3.Clamp(rgb, Vector3.Zero, Vector3.One)

    let packLab lab = packLinear (gamutLinear lab)
    let unpackLab word = linearToLab (unpackLinear word)

    let bayer4 x y =
        let m0 = (((x ^^^ y) &&& 1) <<< 1) ||| (y &&& 1)
        let m1 = ((((x >>> 1) ^^^ (y >>> 1)) &&& 1) <<< 1) ||| ((y >>> 1) &&& 1)
        float32 ((m0 <<< 2) ||| m1)

    let smoothstep low high value =
        let t = Math.Clamp((value - low) / (high - low), 0.f, 1.f)
        t * t * (3.f - 2.f * t)

    let private weightedDot (a: Vector3) (b: Vector3) =
        Vector3.Dot(a * b, Vector3(1.5625f, 1.f, 1.f))

    [<Struct>]
    type Rectangle =
        {
            TopLeft: int
            TopRight: int
            BottomLeft: int
            BottomRight: int
            Coverage: float32
        }

    type Template =
        {
            Codepoint: uint32
            Index: int
            Rectangles: Rectangle array
            Sum: int
            Square: int
            A: float32
            C: float32
            D: float32
            Det: float32
            IsBinary: bool
            IsSimple: bool
        }

    let compile (glyphs: GlyphAtlas.Glyph array) =
        glyphs
        |> Array.mapi (fun index glyph ->
            let rectangles = ResizeArray<Rectangle>()
            let mutable sum, square = 0, 0

            for y = 0 to 15 do
                let mutable x = 0

                while x < 8 do
                    let start = x
                    let value = glyph.Coverage[y * 8 + x]
                    x <- x + 1

                    while x < 8 && glyph.Coverage[y * 8 + x] = value do
                        x <- x + 1

                    if value <> 0uy then
                        let width = x - start
                        sum <- sum + width * int value
                        square <- square + width * int value * int value
                        let coverage = float32 value / 255.f
                        let left, right = y * 9 + start, y * 9 + x
                        let mutable i = 0
                        let mutable merged = false

                        while not merged && i < rectangles.Count do
                            let rect = rectangles[i]

                            if rect.BottomLeft = left && rect.BottomRight = right && rect.Coverage = coverage then
                                rectangles[i] <-
                                    { rect with
                                        BottomLeft = left + 9
                                        BottomRight = right + 9
                                    }

                                merged <- true

                            i <- i + 1

                        if not merged then
                            rectangles.Add
                                {
                                    TopLeft = left
                                    TopRight = right
                                    BottomLeft = left + 9
                                    BottomRight = right + 9
                                    Coverage = coverage
                                }

            {
                Codepoint = uint32 glyph.Codepoint
                Index = index
                Rectangles = rectangles.ToArray()
                Sum = sum
                Square = square
                A = float32 square / 65025.f
                C = float32 (255 * sum - square) / 65025.f
                D = float32 (8323200 + square - 510 * sum) / 65025.f
                Det = float32 (128 * square - sum * sum) / 65025.f
                IsBinary = square = sum * 255
                IsSimple =
                    match glyph.Codepoint with
                    | 0x20
                    | 0x2580
                    | 0x2584
                    | 0x2588
                    | 0x258c
                    | 0x2590 -> true
                    | _ -> false
            })
        |> Array.sortBy (fun glyph -> struct (glyph.Index <> 0 && not glyph.IsSimple, glyph.Index))

    let solveChannel
        (a: float32)
        (c: float32)
        (d: float32)
        (det: float32)
        (s: float32)
        (t: float32)
        (low: float32)
        (high: float32)
        =
        let fg = (s * d - t * c) / det
        let bg = (t * a - s * c) / det

        if fg >= low && fg <= high && bg >= low && bg <= high then
            struct (fg, bg)
        else
            let mutable best = struct (0.f, 0.f)
            let mutable bestGain = Single.NegativeInfinity

            for edge = 0 to 3 do
                let limit = if edge % 2 = 0 then low else high

                let f, b =
                    if edge < 2 then
                        limit, Math.Clamp((t - c * limit) / d, low, high)
                    else
                        Math.Clamp((s - c * limit) / a, low, high), limit

                let gain = 2.f * (f * s + b * t) - a * f * f - 2.f * c * f * b - d * b * b

                if gain > bestGain then
                    best <- struct (f, b)
                    bestGain <- gain

            best

    [<Struct>]
    type Fit =
        {
            Codepoint: uint32
            Foreground: uint32
            Background: uint32
            Error: float32
        }

    let inline private boxCorrection (gradient: Vector3) (point: Vector3) low high =
        Vector3.Min(gradient * (low - point), gradient * (high - point))

    let private lowerBound moment (glyph: Template) (low: Vector3) (high: Vector3) s t fg bg =
        let fg = Vector3.Clamp(fg, low, high)
        let bg = Vector3.Clamp(bg, low, high)
        let gf = glyph.A * fg + glyph.C * bg - s
        let gb = glyph.C * fg + glyph.D * bg - t
        let error = moment + weightedDot fg (gf - s) + weightedDot bg (gb - t)
        let correction = boxCorrection gf fg low high + boxCorrection gb bg low high

        // The exact byte-mask matrix is positive semidefinite. The tangent uses half-gradients.
        // With Lab differences < 1.001, component moments < 129, and M < 512, propagating
        // float32 roundoff gives < 0.00426 for the tangent and < 0.00194 for the packed score.
        max 0.f (error + 2.f * weightedDot correction Vector3.One - 0.0064f)

    let fitColors (integral: Vector4 array) (total: Vector3) (origin: Vector3) (glyph: Template) =
        let mutable moment = Vector4.Zero

        for rect in glyph.Rectangles do
            let area =
                integral[rect.BottomRight] + integral[rect.TopLeft]
                - integral[rect.TopRight]
                - integral[rect.BottomLeft]

            moment <- moment + area * rect.Coverage

        let s = Vector3(moment.X, moment.Y, moment.Z)
        let t = total - s

        let struct (fg, bg) =
            if glyph.Det = 0.f then
                let mean = total / 128.f
                struct (mean, mean)
            elif glyph.IsBinary then
                struct (s / glyph.A, t / glyph.D)
            else
                let struct (fl, bl) =
                    solveChannel glyph.A glyph.C glyph.D glyph.Det s.X t.X -origin.X (1.f - origin.X)

                let struct (fa, ba) =
                    solveChannel glyph.A glyph.C glyph.D glyph.Det s.Y t.Y (-0.5f - origin.Y) (0.5f - origin.Y)

                let struct (fb, bb) =
                    solveChannel glyph.A glyph.C glyph.D glyph.Det s.Z t.Z (-0.5f - origin.Z) (0.5f - origin.Z)

                struct (Vector3(fl, fa, fb), Vector3(bl, ba, bb))

        struct (s, t, fg, bg)

    let quantizedFit moment total origin (glyph: Template) s fg bg =
        let f = packLab (fg + origin)
        let b = packLab (bg + origin)
        let background = unpackLab b
        let centered = background - origin
        let delta = unpackLab f - background

        let error =
            moment - 2.f * weightedDot centered total
            + 128.f * weightedDot centered centered
            - 2.f * weightedDot delta (s - centered * (float32 glyph.Sum / 255.f))
            + glyph.A * weightedDot delta delta

        {
            Codepoint = glyph.Codepoint
            Foreground = f
            Background = b
            Error = max 0.f error
        }

    let prepareCell (integral: Vector4 array) (samples: Vector3 array) col row fullCoverage =
        let mutable offset, simplicity = 0.f, 0.f

        if fullCoverage then
            let mutable low, high = samples[0], samples[0]

            for i = 1 to 127 do
                low <- Vector3.Min(low, samples[i])
                high <- Vector3.Max(high, samples[i])

            let span = high - low
            let contrast = MathF.Sqrt(weightedDot span span)
            simplicity <- 1.f - smoothstep 0.035f 0.065f contrast

            let gradient =
                smoothstep 0.003f 0.014f contrast * (1.f - smoothstep 0.035f 0.085f contrast)

            offset <- (bayer4 col row - 7.5f) * (0.014f / 16.f) * gradient

        let origin =
            if offset = 0.f then
                samples[0]
            else
                Vector3(Math.Clamp(samples[0].X + offset, 0.f, 1.f), samples[0].Y, samples[0].Z)

        for y = 0 to 15 do
            let mutable sum = Vector4.Zero

            for x = 0 to 7 do
                let sample = samples[y * 8 + x]

                let color =
                    if offset = 0.f then
                        sample - origin
                    else
                        Vector3(Math.Clamp(sample.X + offset, 0.f, 1.f), sample.Y, sample.Z) - origin

                sum <- sum + Vector4(color, weightedDot color color)
                let i = (y + 1) * 9 + x + 1
                integral[i] <- integral[i - 9] + sum

        struct (origin, offset, simplicity)

    let prefersSpace (samples: Vector3 array) offset simplicity first =
        if first.Codepoint = 0x20u && simplicity > 0.f then
            let background = unpackLab first.Background
            let mutable residual = 0.f

            for i = 0 to 127 do
                let sample = samples[i]

                let delta =
                    Vector3(Math.Clamp(sample.X + offset, 0.f, 1.f), sample.Y, sample.Z)
                    - background

                residual <- residual + weightedDot delta delta

            residual <= 128.f * 0.000144f * simplicity
        else
            false

    let fitCell (atlas: Template array) (integral: Vector4 array) samples col row fullCoverage =
        let struct (origin, offset, simplicity) =
            prepareCell integral samples col row fullCoverage

        let moment = integral[152]
        let total = Vector3(moment.X, moment.Y, moment.Z)
        let struct (s, _, fg, bg) = fitColors integral total origin atlas[0]
        let first = quantizedFit moment.W total origin atlas[0] s fg bg
        let mutable best = first
        let mutable bestScore = first.Error

        if not (prefersSpace samples offset simplicity first) then
            let complexPenalty = simplicity * (0.000018f * 128.f)
            let mutable bestIndex = atlas[0].Index

            if not atlas[0].IsSimple then
                bestScore <- bestScore + complexPenalty

            // RGB8 Oklab chroma is inside ±0.5. Pad lightness for the rounded RGB-to-Lab transform.
            let low = Vector3(-0.000002f, -0.5f, -0.5f) - origin
            let high = Vector3(1.000002f, 0.5f, 0.5f) - origin

            for i = 1 to atlas.Length - 1 do
                let glyph = atlas[i]
                let penalty = if glyph.IsSimple then 0.f else complexPenalty
                let struct (s, t, fg, bg) = fitColors integral total origin glyph
                let bound = lowerBound moment.W glyph low high s t fg bg + penalty

                if bound < bestScore || (bound = bestScore && glyph.Index < bestIndex) then
                    let candidate = quantizedFit moment.W total origin glyph s fg bg
                    let score = candidate.Error + penalty

                    if score < bestScore || (score = bestScore && glyph.Index < bestIndex) then
                        best <- candidate
                        bestScore <- score
                        bestIndex <- glyph.Index

        best

    let fit atlas samples col row fullCoverage =
        fitCell atlas (Array.zeroCreate 153) samples col row fullCoverage
