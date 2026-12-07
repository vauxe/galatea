module Galatea.App.GlyphAtlasTests

open System
open System.Buffers.Binary
open System.IO
open System.Numerics
open Expecto
open Galatea.Avatar
open Galatea.Terminal

let private repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../.."))

let private fixture: GlyphAtlas.Glyph array =
    [|
        {
            Codepoint = 32
            Imported = false
            Coverage = Array.zeroCreate 128
        }
        {
            Codepoint = 0x2581
            Imported = true
            Coverage = Array.init 128 (fun i -> if i >= 120 then 255uy else 0uy)
        }
    |]

let private rejects bytes =
    Expect.throwsT<InvalidDataException> (fun () -> GlyphAtlas.decode bytes |> ignore) "invalid atlas rejected"

let private lmsToLinear (lms: Vector3) =
    Vector3(
        Vector3.Dot(lms, Vector3(4.0767416621f, -3.3077115913f, 0.2309699292f)),
        Vector3.Dot(lms, Vector3(-1.2684380046f, 2.6097574011f, -0.3413193965f)),
        Vector3.Dot(lms, Vector3(-0.0041960863f, -0.7034186147f, 1.7076147010f))
    )

let private gamutLow = -0.000001f
let private gamutHigh = 1.000001f

let private inGamut (rgb: Vector3) =
    Vector3.Min(rgb, Vector3 gamutHigh) = rgb
    && Vector3.Max(rgb, Vector3 gamutLow) = rgb

let private outerGamutScale lightness (direction: Vector3) sample =
    let limit delta =
        if delta > 0.f then (1.f - lightness) / delta
        elif delta < 0.f then -lightness / delta
        else Single.PositiveInfinity

    // The cube roots of LMS stay in [0, 1] for every legal linear sRGB color.
    let extent = min (limit direction.X) (min (limit direction.Y) (limit direction.Z))
    let neutral = Vector3 lightness
    let endpoint = neutral + extent * direction
    let p0, p3 = sample 0.f, sample extent
    let p1 = lmsToLinear (neutral * neutral * endpoint)
    let p2 = lmsToLinear (neutral * endpoint * endpoint)
    let d0, d1, d2 = p1 - p0, p2 - p1, p3 - p2
    let cuts = ResizeArray<float32>(8)
    cuts.Add 0.f
    cuts.Add extent

    let add fraction =
        if fraction > 0.f && fraction < 1.f then
            cuts.Add(fraction * extent)

    let extrema d0 d1 d2 =
        if min d0 (min d1 d2) < 0.f && max d0 (max d1 d2) > 0.f then
            let a = d0 - 2.f * d1 + d2
            let b = 2.f * (d1 - d0)

            if a = 0.f then
                add (-d0 / b)
            else
                let discriminant = b * b - 4.f * a * d0

                if discriminant > 0.f then
                    let q = -0.5f * (b + MathF.CopySign(MathF.Sqrt discriminant, b))
                    add (q / a)
                    add (d0 / q)

    extrema d0.X d1.X d2.X
    extrema d0.Y d1.Y d2.Y
    extrema d0.Z d1.Z d2.Z
    cuts.Sort()

    // All channels are monotone between adjacent extrema. Check the furthest interval first.
    let mutable i = cuts.Count - 1
    let mutable boundary = 0.f

    while i > 0 do
        let start, finish = cuts[i - 1], cuts[i]
        let first = sample start
        let mutable exit = finish
        let mutable color = sample exit

        for channel = 0 to 2 do
            let value = color[channel]

            if value < gamutLow || value > gamutHigh then
                let crossesLimit x =
                    if value < gamutLow then x < gamutLow else x > gamutHigh

                if crossesLimit first[channel] then
                    exit <- start
                    color <- first
                else
                    let mutable low, high = start, exit

                    for _ = 1 to 20 do
                        let middle = (low + high) * 0.5f
                        let candidate = sample middle

                        if crossesLimit candidate[channel] then
                            high <- middle
                        else
                            low <- middle

                    exit <- low
                    color <- sample exit

        if inGamut color then
            boundary <- exit
            i <- 0
        else
            i <- i - 1

    boundary

let private previousGamutLinear (lab: Vector3) =
    let lab = Vector3(Math.Clamp(lab.X, 0.f, 1.f), lab.Y, lab.Z)
    let neutral = Vector3 lab.X

    let direction =
        Vector3(
            0.3963377774f * lab.Y + 0.2158037573f * lab.Z,
            -0.1055613458f * lab.Y - 0.0638541728f * lab.Z,
            -0.0894841775f * lab.Y - 1.2914855480f * lab.Z
        )

    let sample scale =
        let lms = neutral + scale * direction
        lmsToLinear (lms * lms * lms)

    let requested = sample 1.f

    let rgb =
        if inGamut requested then
            requested
        else
            let boundary = outerGamutScale lab.X direction sample
            // A ray can reenter the gamut near blue. Channel clipping bridges that internal gap continuously.
            if boundary >= 1.f then requested else sample boundary

    Vector3.Clamp(rgb, Vector3.Zero, Vector3.One)


let private fitUnpruned (atlas: GlyphFitter.Template array) samples col row fullCoverage =
    let integral = Array.zeroCreate<Vector4> 153

    let struct (origin, offset, simplicity) =
        GlyphFitter.prepareCell integral samples col row fullCoverage

    let moment = integral[152]
    let total = Vector3(moment.X, moment.Y, moment.Z)

    let evaluate glyph =
        let struct (s, _, fg, bg) = GlyphFitter.fitColors integral total origin glyph
        GlyphFitter.quantizedFit moment.W total origin glyph s fg bg

    let score (glyph: GlyphFitter.Template) (fit: GlyphFitter.Fit) =
        fit.Error
        + (if glyph.IsSimple then
               0.f
           else
               simplicity * (0.000018f * 128.f))

    let first = evaluate atlas[0]
    let mutable best = first

    if not (GlyphFitter.prefersSpace samples offset simplicity first) then
        let mutable bestScore = score atlas[0] first

        for glyph in atlas[1..] |> Array.sortBy _.Index do
            let candidate = evaluate glyph
            let candidateScore = score glyph candidate

            if candidateScore < bestScore then
                best <- candidate
                bestScore <- candidateScore

    best

let tests =
    testList
        "unit.avatar glyph atlas"
        [
            testCase "shipped atlas contains the 86 modern-terminal templates"
            <| fun _ ->
                let path = Path.Combine(repo, "src/Galatea.App/Avatar/Assets/shaders/glyphs.bin")
                let glyphs = GlyphAtlas.read path
                Expect.sequenceEqual (GlyphAtlas.encode glyphs) (File.ReadAllBytes path) "lossless file round trip"

                let blocks = "▀▁▂▃▅▆▇▉▊▋▌▍▎▏▖▗▘▙▚" |> Seq.map int |> Set.ofSeq

                let expected =
                    [|
                        0x20
                        yield! [ 0x2500..0x2503 ]
                        yield! [ 0x256d..0x2570 ]
                        yield! blocks
                        yield! [ 0x25e2..0x25e3 ]
                        yield! [ 0x1fb00..0x1fb1d ]
                        yield! [ 0x1fb3c..0x1fb51 ]
                        yield! [ 0x1fb68..0x1fb6b ]
                    |]

                GlyphCatalog.validate ()
                Expect.sequenceEqual (GlyphCatalog.glyphs ()) glyphs "the application packages the same atlas"
                Expect.equal CompanionEncoder.packagedAtlas.Value.Length 86 "the packaged atlas compiles"
                Expect.equal glyphs.Length 86 "the default repertoire fits in one 128-lane workgroup"
                Expect.sequenceEqual (glyphs |> Array.map _.Codepoint) expected "selected codepoints in atlas order"

                let masks = glyphs |> Array.map _.Coverage |> Set.ofArray
                Expect.equal masks.Count glyphs.Length "masks are unique"

                for glyph in glyphs do
                    Expect.equal glyph.Coverage.Length 128 "8x16 coverage"
                    Expect.equal (TextWidth.measure (Char.ConvertFromUtf32 glyph.Codepoint)) 1 "single terminal column"
                    Expect.equal glyph.Imported (glyph.Codepoint <> 32) "only the baseline is synthetic"

                    Expect.equal
                        (glyph.Coverage |> Array.forall (fun a -> a = 0uy || a = 255uy))
                        (glyph.Codepoint = 32 || blocks.Contains glyph.Codepoint)
                        "space and blocks use binary coverage, and the remaining templates retain graded coverage"

                    let complement = glyph.Coverage |> Array.map (fun a -> 255uy - a)
                    Expect.isFalse (masks.Contains complement) "a foreground/background swap covers the complement"

                    if glyph.Codepoint <> 32 then
                        Expect.isTrue (glyph.Coverage |> Array.exists ((<>) 0uy)) "visible selected character"
            testCase "binary coverage uses exact merged rectangles and deterministic atlas order"
            <| fun () ->
                let mask = Array.init 128 (fun i -> if i < 64 then 255uy else 0uy)

                let upper =
                    { fixture[1] with
                        Codepoint = 0x2580
                        Coverage = mask
                    }

                let duplicate = { upper with Codepoint = 0x2594 }
                let templates = GlyphFitter.compile [| fixture[0]; upper; duplicate |]
                let glyph = templates[1]
                Expect.isTrue glyph.IsBinary "binary weighting"
                Expect.isTrue glyph.IsSimple "the upper half block is simple"
                Expect.equal (glyph.Sum, glyph.Square) (64 * 255, 64 * 65025) "integer coverage moments"
                Expect.equal (glyph.A, glyph.C, glyph.D, glyph.Det) (64.f, 0.f, 64.f, 4096.f) "normal equations"
                Expect.hasLength glyph.Rectangles 1 "equal runs merge vertically"
                let rect = glyph.Rectangles[0]

                Expect.equal
                    (rect.TopLeft, rect.TopRight, rect.BottomLeft, rect.BottomRight)
                    (0, 8, 72, 80)
                    "integral corners"

                let foreground, background = 0xe66c29u, 0x238cb7u

                let samples =
                    mask
                    |> Array.map (fun coverage ->
                        GlyphFitter.unpackLab (if coverage = 255uy then foreground else background))

                let fit = GlyphFitter.fit templates samples 0 0 true
                Expect.equal fit.Codepoint (uint32 upper.Codepoint) "equal scores prefer the earlier atlas index"

                Expect.equal
                    (fit.Foreground, fit.Background)
                    (foreground, background)
                    "binary fit recovers exact endpoints"

                Expect.isLessThan fit.Error 0.00001f "quantized reconstruction residual"
            testCase "graded template fits both colors and scores the sRGB8 round trip"
            <| fun () ->
                let graded =
                    { fixture[1] with
                        Coverage =
                            [|
                                for a in [ 0uy; 64uy; 192uy; 255uy ] do
                                    yield! Array.replicate 32 a
                            |]
                    }

                let templates = GlyphFitter.compile [| fixture[0]; graded |]
                Expect.isFalse templates[1].IsBinary "graded coverage"
                Expect.hasLength templates[1].Rectangles 3 "three nonzero runs merge"
                let foreground = GlyphFitter.unpackLab 0xe68f54u + Vector3(0.0008f, 0.f, 0.f)
                let background = GlyphFitter.unpackLab 0x395f7au

                let samples =
                    graded.Coverage
                    |> Array.map (fun a -> Vector3.Lerp(background, foreground, float32 a / 255.f))

                let fit = GlyphFitter.fit templates samples 0 0 false
                Expect.equal fit.Codepoint (uint32 graded.Codepoint) "graded shape beats the uniform baseline"

                let f, b =
                    GlyphFitter.unpackLab fit.Foreground, GlyphFitter.unpackLab fit.Background

                let error =
                    samples
                    |> Array.mapi (fun i sample ->
                        let d = sample - Vector3.Lerp(b, f, float32 graded.Coverage[i] / 255.f)
                        1.5625f * d.X * d.X + d.Y * d.Y + d.Z * d.Z)
                    |> Array.sum

                Expect.isGreaterThan error 0.f "quantization contributes to the score"
                Expect.isLessThan (abs (error - fit.Error)) 0.00001f "moment score agrees with the direct residual"
                Expect.isLessThan (Vector3.Distance(f, foreground)) 0.003f "foreground recovered"
                Expect.isLessThan (Vector3.Distance(b, background)) 0.003f "background recovered"
            testCase "box clipping reoptimizes the other endpoint and gamut mapping preserves hue and lightness"
            <| fun () ->
                let struct (f, b) = GlyphFitter.solveChannel 3.f 1.f 2.f 5.f 3.1f 1.1f -0.3f 0.7f
                Expect.equal f 0.7f "foreground reaches the shifted box constraint"
                Expect.isLessThan (abs (b - 0.2f)) 0.000001f "background is optimal along the box edge"
                let requested = Vector3(0.67f, 0.48f, -0.29f)
                let rgb = GlyphFitter.gamutLinear requested
                let mapped = GlyphFitter.linearToLab rgb
                Expect.equal (Vector3.Clamp(rgb, Vector3.Zero, Vector3.One)) rgb "legal linear channels"
                Expect.isLessThan (abs (mapped.X - requested.X)) 0.00001f "preserves lightness"
                Expect.isLessThan (abs (mapped.Y * requested.Z - mapped.Z * requested.Y)) 0.00001f "preserves hue"
                Expect.isLessThan (abs mapped.Y) (abs requested.Y) "reduces out-of-gamut chroma"
            testCase "saturated blue chroma steps reach the outer gamut boundary continuously"
            <| fun () ->
                let original = GlyphFitter.unpackLab 0x052173u

                let sample scale =
                    Vector3(original.X, original.Y * scale, original.Z * scale)
                    |> GlyphFitter.gamutLinear

                let boundary = sample 1.6f
                let mapped = GlyphFitter.linearToLab boundary
                let scale = mapped.Z / original.Z
                Expect.equal (GlyphFitter.packLinear (sample 1.f)) 0x052173u "the original color round-trips"

                Expect.equal
                    (GlyphFitter.packLab (GlyphFitter.unpackLab 0x0000ffu))
                    0x0000ffu
                    "sRGB blue stays in gamut"

                Expect.isLessThan (abs (scale - 1.4324f)) 0.0005f "outer root of the linear green channel"
                Expect.equal boundary.Y 0.f "green reaches the gamut boundary"
                Expect.isGreaterThan boundary.X 0.f "red has reentered the gamut at the outer intersection"
                Expect.isLessThan (abs (mapped.X - original.X)) 0.00001f "lightness is preserved"
                Expect.isLessThan (abs (mapped.Y - original.Y * scale)) 0.00001f "hue is preserved"

                for step in 1..500 do
                    let scale = 1.f + 0.004f * float32 step

                    Expect.isLessThan
                        (Vector3.Distance(sample scale, sample (scale - 0.004f)))
                        0.002f
                        "0.4% chroma step"

                for scale in [ 1.436f; 1.908f; 2.864f ] do
                    Expect.isLessThan
                        (Vector3.Distance(sample scale, boundary))
                        0.00001f
                        "the boundary is stable past reentry"
            testCase "stack gamut search matches the previous floats and allocates nothing"
            <| fun () ->
                let colors =
                    [|
                        0x052173u
                        0xff0000u
                        0x00ff00u
                        0x0000ffu
                        0xffff00u
                        0x00ffffu
                        0xff00ffu
                        0xfa5812u
                        0x740affu
                        0x000000u
                        0xffffffu
                    |]

                let samples =
                    [|
                        for word in colors do
                            let lab = GlyphFitter.unpackLab word

                            for i in 0..750 do
                                let scale = float32 i * 0.004f
                                yield Vector3(lab.X, lab.Y * scale, lab.Z * scale)
                        yield Vector3(-0.1f, 0.5f, -0.5f)
                        yield Vector3(1.1f, -0.5f, 0.5f)
                    |]

                let bits (value: Vector3) =
                    struct (BitConverter.SingleToInt32Bits value.X,
                            BitConverter.SingleToInt32Bits value.Y,
                            BitConverter.SingleToInt32Bits value.Z)

                for lab in samples do
                    Expect.equal
                        (bits (GlyphFitter.gamutLinear lab))
                        (bits (previousGamutLinear lab))
                        "gamut float bits"

                let mutable sum = Vector3.Zero
                let before = GC.GetAllocatedBytesForCurrentThread()

                for lab in samples do
                    sum <- sum + GlyphFitter.gamutLinear lab

                let allocated = GC.GetAllocatedBytesForCurrentThread() - before
                Expect.isTrue (sum.LengthSquared() > 0.f) "the measured search produced colors"
                Expect.equal allocated 0L "gamut search heap bytes"
            testCase "pruned fit matches every field of the original atlas scan"
            <| fun () ->
                let upper =
                    { fixture[1] with
                        Codepoint = 0x2580
                        Coverage = Array.init 128 (fun i -> if i < 64 then 255uy else 0uy)
                    }

                let earlier = { upper with Codepoint = 0x2500 }

                let graded =
                    { upper with
                        Codepoint = 0x2501
                        Coverage = Array.init 128 (fun i -> byte (127 + i % 2))
                    }

                let tied = GlyphFitter.compile [| fixture[0]; earlier; graded; upper |]
                Expect.equal tied[1].Codepoint 0x2580u "simple glyph first, ahead of the earlier tied glyph"

                let palette =
                    [|
                        0x000000u
                        0xffffffu
                        0xff0000u
                        0x00ff00u
                        0x0000ffu
                        0xffff00u
                        0xff00ffu
                        0x052173u
                        0x7e8384u
                    |]
                    |> Array.map GlyphFitter.unpackLab

                let edge = Array.init 128 (fun i -> palette[if i < 64 then 2 else 4])
                let rng = Random 5639

                let cells =
                    [|
                        yield edge
                        for c in palette do
                            yield Array.create 128 c
                        for i in 0..15 do
                            let a, b = palette[i % palette.Length], palette[(i + 4) % palette.Length]
                            yield Array.init 128 (fun j -> Vector3.Lerp(a, b, float32 (j % 8) / 7.f))

                            yield
                                Array.init 128 (fun j ->
                                    Vector3((if j < 64 then 0.5f else 0.5f + float32 i * 0.003f), 0.f, 0.f))
                        for _ in 1..32 do
                            yield Array.init 128 (fun _ -> palette[rng.Next palette.Length])
                            yield Array.init 128 (fun _ -> GlyphFitter.unpackLab (uint32 (rng.Next(1 <<< 24))))
                    |]

                Expect.equal (GlyphFitter.fit tied edge 0 0 true).Codepoint 0x2500u "the earlier original index wins"

                for atlas in [ CompanionEncoder.packagedAtlas.Value; tied ] do
                    for i = 0 to cells.Length - 1 do
                        for covered in [ false; true ] do
                            let col, row = i % 4, i / 4
                            let expected = fitUnpruned atlas cells[i] col row covered
                            let actual = GlyphFitter.fit atlas cells[i] col row covered

                            Expect.equal
                                (actual.Codepoint, actual.Foreground, actual.Background)
                                (expected.Codepoint, expected.Foreground, expected.Background)
                                "glyph and packed colors"

                            Expect.equal
                                (BitConverter.SingleToInt32Bits actual.Error)
                                (BitConverter.SingleToInt32Bits expected.Error)
                                "quantized error bits"
            testCase "covered gradients admit Space within the direct residual allowance"
            <| fun () ->
                let upper =
                    { fixture[1] with
                        Codepoint = 0x2580
                        Coverage = Array.init 128 (fun i -> if i < 64 then 255uy else 0uy)
                    }

                let atlas = GlyphFitter.compile [| fixture[0]; upper |]

                let samples =
                    Array.init 128 (fun i -> Vector3((if i < 64 then 0.507f else 0.493f), 0.f, 0.f))

                let darkPhase = GlyphFitter.fit atlas samples 0 0 true
                let lightPhase = GlyphFitter.fit atlas samples 1 0 true
                Expect.equal darkPhase.Codepoint 0x20u "Space preserves subtle fully covered shading"
                Expect.equal lightPhase.Codepoint 0x20u "allowance applies across Bayer phases"
                Expect.isLessThan darkPhase.Background lightPhase.Background "Bayer offset keeps subtle gradient steps"
                let partial = GlyphFitter.fit atlas samples 0 0 false
                Expect.equal partial.Codepoint 0x2580u "the same partial cell keeps its shape"
            testCase "format preserves lower rows and rejects incompatible or malformed records"
            <| fun _ ->
                let headerSize = 12
                let stride = 144
                let secondRecord = headerSize + stride
                let encoded = GlyphAtlas.encode fixture

                let headerWord offset =
                    BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(offset, 4))

                Expect.equal (headerWord 0) 0x414C5447u "atlas magic"
                Expect.equal (headerWord 4) (uint32 fixture.Length) "record count"
                Expect.equal (headerWord 8) (uint32 stride) "record stride"
                Expect.equal encoded.Length (headerSize + fixture.Length * stride) "12-byte header followed by records"
                Expect.sequenceEqual (GlyphAtlas.decode encoded) fixture "bottom row survives"

                for bytes in
                    [
                        [||]
                        encoded[.. headerSize - 2]
                        encoded[.. encoded.Length - 2]
                        Array.append encoded [| 0uy |]
                        Array.concat [ encoded[..3]; [| 2uy; 0uy; 0uy; 0uy |]; encoded[4..] ]
                        Array.zeroCreate (GlyphAtlas.MaximumBytes + 1)
                    ] do
                    rejects bytes

                for offset, value in
                    [
                        0, 0u
                        4, 0u
                        4, 1u
                        4, 3u
                        4, UInt32.MaxValue
                        8, 80u
                        headerSize, 0u
                        headerSize + 4, 2u
                        headerSize + 8, 16u
                        headerSize + 12, 8u
                        secondRecord, 32u
                        secondRecord, 0xd800u
                        secondRecord, 0x200du
                        secondRecord, 0x301u
                    ] do
                    let changed = Array.copy encoded
                    BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(offset, 4), value)
                    rejects changed

                let changed = Array.copy encoded
                changed[headerSize + 16] <- 1uy
                rejects changed

                for glyphs in
                    [
                        [||]
                        [| fixture[1] |]
                        [| fixture[0]; fixture[0] |]
                        [|
                            fixture[0]
                            { fixture[1] with
                                Coverage = Array.zeroCreate 64
                            }
                        |]
                        fixture
                        |> Array.map (fun g ->
                            { g with
                                Coverage = Array.zeroCreate 64
                            })
                    ] do
                    Expect.throwsT<InvalidDataException>
                        (fun () -> GlyphAtlas.encode glyphs |> ignore)
                        "invalid or legacy input rejected"
            testCase "independent scalar contract excludes combining and format characters"
            <| fun _ ->
                for cp in [ 0; 9; 0x7f; 0x301; 0x200d; 0xfe0f; 0xd800; 0x110000 ] do
                    Expect.isFalse (GlyphAtlas.isIndependentScalar cp) "not an independent character"

                Expect.isTrue (GlyphAtlas.isIndependentScalar (int 'A')) "letters remain valid scalars"
            testCase "worker frame decoding requires the requested cell count"
            <| fun _ ->
                let bytes = Array.zeroCreate<byte> 20
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0x2580u)

                let decode rows =
                    match WorkerProtocol.decodeFrameWithKind WorkerProtocol.frame 1 rows (ReadOnlyMemory bytes) with
                    | RenderedViewport.Frame cells -> cells
                    | RenderedViewport.Unavailable -> failtest "Expected a rendered viewport"

                use valid = decode 1
                Expect.equal valid.Words[0] 0x2580u "packed glyph is preserved"

                Expect.throwsT<InvalidDataException> (fun () -> use frame = decode 2 in ()) "truncated cell data"
        ]
