// Hardware regression: animated contours, exact static frames, and bounded temporal error.
#r "Galatea.Protocol.dll"
#r "Galatea.Client.dll"

open System
open System.IO
open System.Numerics
open Galatea.Avatar

let vertex p =
    {
        Position = p
        Normal = -Vector3.UnitZ
        UV = Vector2.Zero
        Bones = [| 0 |]
        Weights = [| 1.f |]
        Sdef = None
        EdgeScale = 1.f
    }

let model =
    {
        Name = "moving high-contrast contour"
        SourceSha256 = None
        Vertices =
            [|
                vertex (Vector3(-1.f, 0.f, 0.f))
                vertex (Vector3(0.f, 2.f, 0.f))
                vertex (Vector3(1.f, 0.f, 0.f))
            |]
        Indices = [| 0; 1; 2 |]
        Textures = [||]
        Materials =
            [|
                {
                    Name = "surface"
                    Diffuse = Vector4(0.9f, 0.8f, 0.5f, 1.f)
                    Texture = -1
                    Specular = Vector3.Zero
                    Shininess = 0.f
                    Ambient = Vector3.Zero
                    SphereTexture = -1
                    SphereMode = 0
                    ToonTexture = -1
                    First = 0
                    Count = 3
                    DoubleSided = true
                    EdgeEnabled = false
                    EdgeSize = 0.f
                    EdgeColor = Vector4.Zero
                }
            |]
        Bones = [| Bone.simple "首" Vector3.Zero -1 |]
        Morphs = [||]
        RigidBodies = [||]
        Joints = [||]
        Height = 2.f
    }

let glyphs =
    AvatarAssets.read "avatar/shaders/glyphs.bin"
    |> GlyphAtlas.readBytes
    |> Array.map (fun g -> uint32 g.Codepoint, g.Coverage)
    |> dict

let toLab (color: Vector3) =
    let linear channel =
        let v = channel / 255.f

        if v <= 0.04045f then
            v / 12.92f
        else
            MathF.Pow((v + 0.055f) / 1.055f, 2.4f)

    let rgb = Vector3(linear color.X, linear color.Y, linear color.Z)

    let lms x y z =
        Vector3.Dot(rgb, Vector3(x, y, z)) |> MathF.Cbrt

    let root =
        Vector3(
            lms 0.4122214708f 0.5363325363f 0.0514459929f,
            lms 0.2119034982f 0.6806995451f 0.1073969566f,
            lms 0.0883024619f 0.2817188376f 0.6299787005f
        )

    Vector3(
        Vector3.Dot(root, Vector3(0.2104542553f, 0.7936177850f, -0.0040720468f)),
        Vector3.Dot(root, Vector3(1.9779984951f, -2.4285922050f, 0.4505937099f)),
        Vector3.Dot(root, Vector3(0.0259040371f, 0.7827717662f, -0.8086757660f))
    )

let lab (word: uint32) =
    let channel shift = float32 ((word >>> shift) &&& 255u)
    Vector3(channel 16, channel 8, channel 0) |> toLab

let bayer = [| 0; 8; 2; 10; 12; 4; 14; 6; 3; 11; 1; 9; 15; 7; 13; 5 |]

let smoothstep low high value =
    let t = Math.Clamp((value - low) / (high - low), 0.f, 1.f)
    t * t * (3.f - 2.f * t)

let weightedSquared (delta: Vector3) =
    1.5625f * delta.X * delta.X + delta.Y * delta.Y + delta.Z * delta.Z

let cellSamples (samples: uint32 array) c =
    let cellX, cellY = c % 40, c / 40
    let mutable fullyOccupied = true

    let colors =
        Array.init 128 (fun p ->
            let sample = samples[((cellY * 16 + p / 8) * 320 + cellX * 8 + p % 8) * 2]
            fullyOccupied <- fullyOccupied && sample >>> 24 <> 0u

            let rgb =
                ((sample &&& 255u) <<< 16)
                ||| (sample &&& 0xff00u)
                ||| ((sample >>> 16) &&& 255u)

            lab rgb)

    if fullyOccupied then
        let low = Array.reduce (fun a b -> Vector3.Min(a, b)) colors
        let high = Array.reduce (fun a b -> Vector3.Max(a, b)) colors
        let contrast = weightedSquared (high - low) |> MathF.Sqrt

        let gradient =
            smoothstep 0.003f 0.014f contrast * (1.f - smoothstep 0.035f 0.085f contrast)

        let offset =
            (float32 bayer[cellY % 4 * 4 + cellX % 4] - 7.5f) * (0.014f / 16.f) * gradient

        for p in 0..127 do
            let color = colors[p]
            colors[p] <- Vector3(Math.Clamp(color.X + offset, 0.f, 1.f), color.Y, color.Z)

    colors

let error (colors: Vector3 array) (cells: uint32 array) c =
    let mask = glyphs[cells[c * 5]]
    let foreground = lab cells[c * 5 + 1]
    let background = lab cells[c * 5 + 2]
    let mutable sum = 0.

    for p in 0..127 do
        let coverage = float32 mask[p] / 255.f
        let reconstructed = Vector3.Lerp(background, foreground, coverage)
        sum <- sum + float (weightedSquared (colors[p] - reconstructed))

    sum

let allowance error =
    Math.Clamp(error * 0.12, 128. * 0.000036, 128. * 0.000144)

let tolerance = 0.00006

let check text success =
    if not success then
        failwith text
    else
        printfn "PASS: %s" text

let animatedState frame =
    { Scene.fullView Scene.initial with
        Time = float frame / 30.
        Action = Action.Nod
        ActionStart = 0.
    }

let checkChars () =
    use renderer = new StageRenderer.Renderer(model)
    use independent = new StageRenderer.Renderer(model)
    let mutable worst = 0.
    let mutable previous: uint32 array = [||]
    let mutable changed = 0
    let mutable independentChanged = 0
    let mutable previousIndependent: uint32 array = [||]
    let mutable sourceBefore: uint32 array = [||]
    let mutable retainedWithinFloor = 0
    let mutable retainedWithinBound = 0

    for i in 0..90 do
        let state = animatedState i
        let frame = renderer.CaptureFrame(state, 40, 20)
        independent.Reset()
        let reference = independent.CaptureFrame(state, 40, 20)

        if frame.Samples <> reference.Samples then
            failwith "History changed source pixels."

        for cell in 0 .. 40 * 20 - 1 do
            let colors = cellSamples frame.Samples cell
            let actual = error colors frame.Cells cell
            let best = error colors reference.Cells cell
            let excess = actual - best - allowance best
            worst <- max worst excess

            if previous.Length > 0 && frame.Cells[cell * 5 + 3] <> 0u then
                let oldError = error colors previous cell
                let bound = best + allowance best

                // Leave room for the GPU's float residual when testing eligibility.
                if oldError < bound - tolerance then
                    if frame.Cells[cell * 5 .. cell * 5 + 2] <> previous[cell * 5 .. cell * 5 + 2] then
                        failwith "An eligible previous reconstruction lost priority."

                    if oldError < allowance 0. - tolerance then
                        retainedWithinFloor <- retainedWithinFloor + 1
                    else
                        retainedWithinBound <- retainedWithinBound + 1

            if previous.Length > 0 && frame.Cells[cell * 5] <> previous[cell * 5] then
                changed <- changed + 1

            if
                previousIndependent.Length > 0
                && reference.Cells[cell * 5] <> previousIndependent[cell * 5]
            then
                independentChanged <- independentChanged + 1

        previousIndependent <- reference.Cells
        previous <- frame.Cells
        sourceBefore <- frame.Samples
        let repeated = renderer.CaptureFrame(state, 40, 20)

        if repeated.Cells <> frame.Cells then
            failwith "Repeated pose changed glyphs or colors."

    check "moving contours respect the current-frame error bound" (worst < tolerance)
    check "previous reconstructions retain priority within the fixed allowance" (retainedWithinFloor > 0)
    check "previous reconstructions retain priority within the fitted bound" (retainedWithinBound > 0)
    check "animation continues to change the displayed contour" (changed > 20)
    printfn "Character substitutions: temporal %d, independent %d" changed independentChanged
    check "temporal fitting reduces animated character substitutions" (changed < independentChanged)

    let away =
        renderer.CaptureFrame(
            { Scene.fullView Scene.initial with
                Pan = Vector3(100.f, 0.f, 0.f)
            },
            40,
            20
        )

    check
        "camera discontinuity clears the previous character silhouette"
        (away.Cells
         |> Array.mapi (fun i v -> i, v)
         |> Array.forall (fun (i, v) -> i % 5 <> 3 || v = 0u))

    check "disocclusion changes source samples" (away.Samples <> sourceBefore)

let checkBraille () =
    use renderer = new StageRenderer.Renderer(model)

    use independent = new StageRenderer.Renderer(model)

    let render (renderer: StageRenderer.Renderer) state =
        use frame =
            renderer.RenderFrame(
                { state with
                    Mode = AvatarRenderMode.Cell CellDisplay.Braille
                },
                40,
                20
            )

        match frame with
        | RenderedViewport.Frame cells -> cells.Words.ToArray()
        | RenderedViewport.Unavailable -> failwith "Expected a renderable Braille viewport."

    let mask codepoint =
        if codepoint = 32u then 0u else codepoint - 0x2800u

    let dotChanges (previous: uint32 array) (current: uint32 array) =
        seq { 0..5 .. current.Length - 1 }
        |> Seq.sumBy (fun i -> BitOperations.PopCount(mask previous[i] ^^^ mask current[i]))

    let mutable previous = render renderer (animatedState 0)
    let mutable previousIndependent = render independent (animatedState 0)
    let mutable changed = 0
    let mutable independentChanged = 0

    for i in 1..90 do
        let state = animatedState i
        let cells = render renderer state
        independent.Reset()
        let reference = render independent state
        changed <- changed + dotChanges previous cells
        independentChanged <- independentChanged + dotChanges previousIndependent reference
        previous <- cells
        previousIndependent <- reference

        if render renderer state <> cells then
            failwith "Repeated pose changed Braille dots or colors."

    printfn "Braille dot changes: temporal %d, independent %d" changed independentChanged
    check "Braille dots follow the animated surface" (changed > 20)
    check "Braille hysteresis reduces animated dot changes" (changed < independentChanged)
    check "repeated poses preserve Braille dots and colors" true

    let state = animatedState 90

    let away =
        render
            renderer
            { state with
                Pan = Vector3(100.f, 0.f, 0.f)
            }

    check
        "a camera jump clears Braille silhouettes"
        (seq { 0..5 .. away.Length - 1 } |> Seq.forall (fun i -> away[i] = 32u))

    check "a camera jump discards Braille history" (render renderer state = previousIndependent)

checkChars ()
checkBraille ()
