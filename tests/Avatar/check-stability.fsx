// Hardware regression: animated contours, exact static frames, and bounded temporal error.
#r "../../src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll"

open System
open System.IO
open System.Numerics
open Galatea.Avatar

let vertex p =
    { Position = p
      Normal = -Vector3.UnitZ
      UV = Vector2.Zero
      Bones = [| 0 |]
      Weights = [| 1.f |]
      Sdef = None }

let model =
    { Name = "moving high-contrast contour"
      SourceSha256 = None
      Vertices =
        [| vertex (Vector3(-1.f, 0.f, 0.f))
           vertex (Vector3(0.f, 2.f, 0.f))
           vertex (Vector3(1.f, 0.f, 0.f)) |]
      Indices = [| 0; 1; 2 |]
      Textures = [||]
      Materials =
        [| { Name = "surface"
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
             EdgeColor = Vector4.Zero } |]
      Bones =
        [| { Name = "首"
             Position = Vector3.Zero
             Parent = -1
             RotationSource = -1
             RotationWeight = 0.f } |]
      Morphs = [||]
      Height = 2.f }

let glyphs =
    GlyphAtlas.read (Path.Combine(NativeLibraries.AssetDirectory, "shaders/glyphs.bin"))
    |> Array.map (fun g -> uint32 g.Codepoint, g.Coverage)
    |> dict

let error (samples: uint32 array) (cells: uint32 array) c =
    let mask = glyphs[cells[c * 5]]
    let mutable sum = 0.

    for y in 0..15 do
        for x in 0..7 do
            let sample = samples[((c / 40 * 16 + y) * 320 + c % 40 * 8 + x) * 2]
            let a = float mask[y * 8 + x] / 255.

            for channel in 0..2 do
                let source = float ((sample >>> (8 * channel)) &&& 255u)
                let fg = float ((cells[c * 5 + 1] >>> (16 - 8 * channel)) &&& 255u)
                let bg = float ((cells[c * 5 + 2] >>> (16 - 8 * channel)) &&& 255u)
                let delta = source - a * fg - (1. - a) * bg
                sum <- sum + delta * delta

    sum

let check text success =
    if not success then
        failwith text
    else
        printfn "PASS: %s" text

let run () =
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
        let state =
            { Scene.fullView Scene.initial with
                Time = float i / 30.
                Action = Action.Nod
                ActionStart = 0. }

        let frame = renderer.CaptureFrame(state, 40, 20)
        independent.Reset()
        let reference = independent.CaptureFrame(state, 40, 20)

        if frame.Samples <> reference.Samples then
            failwith "History changed source pixels."

        for cell in 0 .. 40 * 20 - 1 do
            let actual = error frame.Samples frame.Cells cell
            let best = error reference.Samples reference.Cells cell
            let excess = actual - best - max 1536. (best * 0.25)
            worst <- max worst excess

            if previous.Length > 0 && frame.Cells[cell * 5 + 3] <> 0u then
                let oldError = error frame.Samples previous cell
                let bound = best + max 1536. (best * 0.25)

                // Leave room for the GPU's float residual when testing eligibility.
                if oldError < bound - 16. then
                    if frame.Cells[cell * 5 .. cell * 5 + 2] <> previous[cell * 5 .. cell * 5 + 2] then
                        failwith "An eligible previous reconstruction lost priority."

                    if oldError < 1520. then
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

    check "moving contours respect the current-frame error bound" (worst < 16.)
    check "previous reconstructions retain priority within the fixed allowance" (retainedWithinFloor > 0)
    check "previous reconstructions retain priority within the fitted bound" (retainedWithinBound > 0)
    check "animation continues to change the displayed contour" (changed > 20)
    printfn "Character substitutions: temporal %d, independent %d" changed independentChanged
    check "temporal fitting reduces animated character substitutions" (changed < independentChanged)

    let away =
        renderer.CaptureFrame(
            { Scene.fullView Scene.initial with
                Pan = Vector3(100.f, 0.f, 0.f) },
            40,
            20
        )

    check
        "camera discontinuity clears the previous character silhouette"
        (away.Cells
         |> Array.mapi (fun i v -> i, v)
         |> Array.forall (fun (i, v) -> i % 5 <> 3 || v = 0u))

    check "disocclusion changes source samples" (away.Samples <> sourceBefore)

run ()
