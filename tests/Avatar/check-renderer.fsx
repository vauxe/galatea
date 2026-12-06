// Run after building avatar-native and the Debug App. Uses the selected WebGPU adapter.
#r "Galatea.Protocol.dll"
#r "Galatea.Client.dll"

open System
open System.Numerics
open System.Runtime.InteropServices
open Galatea.Avatar
open Galatea.App.Common
open System.Text.Json

module MaterialJson =
    let rec private write (writer: Utf8JsonWriter) (value: obj) =
        match value with
        | :? JsonElement as node -> node.WriteTo writer
        | :? string as text -> writer.WriteStringValue text
        | :? bool as flag -> writer.WriteBooleanValue flag
        | :? int as index -> writer.WriteNumberValue index
        | :? float32 as number -> writer.WriteNumberValue number
        | :? float as number -> writer.WriteNumberValue number
        | :? System.Collections.Generic.IDictionary<string, obj> as fields ->
            writer.WriteStartObject()

            for KeyValue(key, field) in fields do
                writer.WritePropertyName key
                write writer field

            writer.WriteEndObject()
        | :? System.Collections.IEnumerable as values ->
            writer.WriteStartArray()

            for item in values do
                write writer item

            writer.WriteEndArray()
        | _ -> invalidArg "value" "Unsupported material fixture value."

    let text (value: JsonElement) = value.GetRawText()

    let objectValue (fields: (string * obj) list) =
        JsonCodec.writeString JsonCodec.compact (fun writer ->
            writer.WriteStartObject()

            for key, value in fields do
                writer.WritePropertyName key
                write writer value

            writer.WriteEndObject())
        |> JsonElement.Parse


let check name condition =
    if not condition then
        failwith name

    printfn "PASS: %s" name

let textureImage width height (pixels: Rgba32 array) =
    {
        Width = width
        Height = height
        Rgba = MemoryMarshal.AsBytes(ReadOnlySpan<Rgba32> pixels).ToArray()
    }

let model doubleSided alpha reverse =
    let vertex x y =
        {
            Position = Vector3(x, y, 0.f)
            Normal = -Vector3.UnitZ
            UV = Vector2.Zero
            Bones = [| 0 |]
            Weights = [| 1.f |]
            Sdef = None
            EdgeScale = 1.f
        }

    {
        Name = "clockwise PMX triangle"
        SourceSha256 = None
        Vertices = [| vertex -1.f 0.f; vertex 0.f 2.f; vertex 1.f 0.f |]
        Indices = if reverse then [| 2; 1; 0 |] else [| 0; 1; 2 |]
        Textures = [||]
        Materials =
            [|
                {
                    Name = "surface"
                    Diffuse = Vector4(0.8f, 0.5f, 0.3f, alpha)
                    Texture = -1
                    Specular = Vector3.Zero
                    Shininess = 0.f
                    Ambient = Vector3.Zero
                    SphereTexture = -1
                    SphereMode = 0
                    ToonTexture = -1
                    First = 0
                    Count = 3
                    DoubleSided = doubleSided
                    EdgeEnabled = false
                    EdgeSize = 0.f
                    EdgeColor = Vector4.Zero
                }
            |]
        Bones = [| Bone.simple "root" Vector3.Zero -1 |]
        Morphs = [||]
        RigidBodies = [||]
        Joints = [||]
        Height = 2.f
    }

let state = Scene.fullView Scene.initial

// Draw admission must preserve alpha cutouts and the shader's picking threshold.
let checkAlphaBounds () =
    for alpha in [ 0uy; 1uy; 38uy; 39uy; 127uy; 128uy; 253uy; 254uy; 255uy ] do
        let source = model true 1.f false

        let textured =
            { source with
                Textures = [| textureImage 1 1 [| Rgba32(255uy, 255uy, 255uy, alpha) |] |]
                Materials = [| { source.Materials[0] with Texture = 0 } |]
            }

        let picking scene =
            use renderer = new StageRenderer.Renderer(scene)
            use frame = renderer.RenderPixels(state, 320, 320)

            frame.Words.ToArray()
            |> Array.chunkBySize 2
            |> Array.map (fun sample -> sample[0] >>> 24)

        let actual = picking textured
        let reference = picking (model true (float32 alpha / 255.f) false)
        check (sprintf "texture and material alpha retain identical picking (%d)" alpha) (actual = reference)

        check
            (sprintf "alpha bounds preserve the picking cutoff (%d)" alpha)
            ((actual |> Array.exists ((<>) 0u)) = (alpha >= 39uy))

checkAlphaBounds ()

let words =
    function
    | RenderedViewport.Frame frame -> frame.Words.ToArray()
    | RenderedViewport.Unavailable -> failwith "Expected a renderable avatar viewport."

let render model =
    use renderer = new StageRenderer.Renderer(model)
    use frame = renderer.RenderFrame(state, 80, 24)
    words frame

let hits (words: uint32 array) =
    words |> Array.chunkBySize 5 |> Array.filter (fun cell -> cell[3] <> 0u)

for alpha in [ 1.f; 0.5f ] do
    let front = render (model false alpha false)
    let back = render (model false alpha true)
    let doubleBack = render (model true alpha true)
    check (sprintf "front surface and picking, alpha %g" alpha) ((hits front).Length > 100)
    check (sprintf "back surface is not pickable, alpha %g" alpha) ((hits back).Length = 0)
    check (sprintf "double-sided back surface and picking, alpha %g" alpha) ((hits doubleBack).Length > 100)

    let empty = render (model false 0.f false)
    check (sprintf "back surface contributes no color, alpha %g" alpha) (back = empty)

    let reversed = model true alpha true

    let flipped =
        render
            { reversed with
                Vertices = reversed.Vertices |> Array.map (fun v -> { v with Normal = -v.Normal })
            }

    check (sprintf "double-sided back lighting reverses the normal, alpha %g" alpha) (front = flipped)

let receiverScene doubleSided reverse hidden =
    let source = model doubleSided 1.f reverse

    let receiver =
        [|
            for x, y in [ -3.f, -2.f; -3.f, 4.f; 3.f, 4.f; 3.f, -2.f ] ->
                { source.Vertices[0] with
                    Position = Vector3(x, y, 1.f)
                }
        |]

    { source with
        Vertices = Array.append source.Vertices receiver
        Indices = Array.append source.Indices [| 3; 4; 5; 3; 5; 6 |]
        Materials =
            [|
                { source.Materials[0] with
                    Count = if hidden then 0 else 3
                }
                { source.Materials[0] with
                    First = 3
                    Count = 6
                    DoubleSided = false
                }
            |]
        Height = 6.f
    }

let emptyShadow = render (receiverScene false false true)
let backShadow = render (receiverScene false true false)
check "single-sided back surface casts no shadow on the receiver" (emptyShadow = backShadow)

let doubleShadow = render (receiverScene true true false)

let changedReceiverCells =
    Array.zip (Array.chunkBySize 5 emptyShadow) (Array.chunkBySize 5 doubleShadow)
    |> Array.filter (fun (a, b) -> a[3] = 2u && b[3] = 2u && a[..2] <> b[..2])

check "double-sided back surface casts a visible shadow on the receiver" (changedReceiverCells.Length > 10)

let checkBudget () =
    use bounded = new StageRenderer.Renderer(model false 1.f false)

    use viewport = bounded.RenderFrame(state, 512, 512)

    let rejected =
        match viewport with
        | RenderedViewport.Unavailable -> true
        | RenderedViewport.Frame _ -> false

    check "frame budget rejects excessive targets before allocation" rejected

checkBudget ()

let checkHistory () =
    use renderer = new StageRenderer.Renderer(model true 1.f false)
    use first = renderer.RenderFrame(state, 80, 24)
    use repeated = renderer.RenderFrame(state, 80, 24)
    check "unchanged input retains identical characters and colors" (words first = words repeated)
    renderer.Reset()
    use reset = renderer.RenderFrame(state, 80, 24)
    check "history reset reproduces the independent fit" (words first = words reset)
    use changed = renderer.RenderFrame({ state with Yaw = state.Yaw + 0.5f }, 80, 24)
    check "camera changes replace historical output" (words first <> words changed)

checkHistory ()

let checkCapture () =
    use renderer = new StageRenderer.Renderer(model true 1.f false)
    use baseline = renderer.RenderFrame(state, 80, 24)
    renderer.Reset()
    let capture = renderer.CaptureFrame(state, 80, 24)
    check "diagnostic capture preserves fitted cells" (words baseline = capture.Cells)
    check "diagnostic capture includes every resolved sample" (capture.Samples.Length = 80 * 24 * 128 * 2)

    check
        "diagnostic capture retains source material identity"
        (capture.Samples
         |> Array.indexed
         |> Array.exists (fun (i, value) -> i % 2 = 0 && value >>> 24 = 1u))

    let repeated = renderer.CaptureFrame(state, 80, 24)
    check "diagnostic capture is deterministic" (capture.Samples = repeated.Samples && capture.Cells = repeated.Cells)
    use pixels = renderer.RenderPixels(state, 640, 384)

    if renderer.IsSoftware then
        check
            "software cell capture uses a lower supersampling scale than image pixels"
            (pixels.Words.ToArray() <> capture.Samples)
    else
        check "pixel output matches diagnostic source samples" (pixels.Words.ToArray() = capture.Samples)

    use ordinary = renderer.RenderFrame(state, 80, 24)
    check "ordinary rendering works after capture" (words ordinary = capture.Cells)
    use cancelled = new System.Threading.CancellationTokenSource()
    cancelled.Cancel()

    let rejected =
        try
            renderer.CaptureFrame(state, 80, 24, cancelled.Token) |> ignore
            false
        with :? System.OperationCanceledException ->
            true

    check "capture observes cancellation" rejected

checkCapture ()

let checkVisualModes () =
    use renderer = new StageRenderer.Renderer(model true 1.f false)

    let palette =
        { state with
            BackdropColor = 0xf6f6f6u
            ForegroundColor = 0x151515u
        }

    let capture mode color =
        renderer.CaptureFrame(
            { palette with
                Mode = mode
                Color = color
            },
            24,
            12
        )

    let chars = capture (AvatarRenderMode.Cell CellDisplay.Chars) StageColor.Color

    for mode in CellDisplay.Ordered do
        let color = capture (AvatarRenderMode.Cell mode) StageColor.Color
        let mono = capture (AvatarRenderMode.Cell mode) StageColor.Mono
        let positions = [| 0..5 .. mono.Cells.Length - 1 |]

        check
            (sprintf "%O keeps picking across display and Mono changes" mode)
            (positions
             |> Array.forall (fun i -> mono.Cells[i + 3] = chars.Cells[i + 3] && mono.Cells[i + 4] = chars.Cells[i + 4]))

        check
            (sprintf "%O uses the exact palette backdrop" mode)
            (mono.Cells[0] = 0x20u
             && mono.Cells[1] = palette.BackdropColor
             && mono.Cells[2] = palette.BackdropColor)

        check (sprintf "%O Mono changes surface color" mode) (color.Cells <> mono.Cells)

        check
            (sprintf "%O Mono settles deterministically" mode)
            (mono.Cells = (capture (AvatarRenderMode.Cell mode) StageColor.Mono).Cells)

    for mode in [ AvatarRenderMode.Graphics; AvatarRenderMode.Sixel ] do
        let color = capture mode StageColor.Color
        let mono = capture mode StageColor.Mono

        let isNeutral word =
            (word &&& 255u) = ((word >>> 8) &&& 255u)
            && (word &&& 255u) = ((word >>> 16) &&& 255u)

        check
            (sprintf "%O Mono ramps foreground samples before compositing" mode)
            (seq { 0..2 .. mono.Samples.Length - 2 }
             |> Seq.forall (fun i ->
                 isNeutral mono.Samples[i]
                 && (mono.Samples[i] >>> 24) = (color.Samples[i] >>> 24)
                 && mono.Samples[i + 1] = color.Samples[i + 1]))

        check (sprintf "%O Mono changes the image" mode) (color.Samples <> mono.Samples)

checkVisualModes ()

let checkCaptureBudget () =
    use renderer = new StageRenderer.Renderer(model true 1.f false)

    let rejected =
        try
            renderer.CaptureFrame(state, 512, 512) |> ignore
            false
        with :? InvalidOperationException as error ->
            error.Message.Contains("512 MiB", StringComparison.Ordinal)

    check "diagnostic capture obeys the frame allocation budget" rejected

checkCaptureBudget ()

let checkPixelOwnership () =
    use renderer = new StageRenderer.Renderer(model true 1.f false)
    let frame = renderer.RenderPixels(state, 640, 384)
    (frame :> IDisposable).Dispose()
    (frame :> IDisposable).Dispose()

    let disposed =
        try
            frame.Words.Length |> ignore
            false
        with :? ObjectDisposedException ->
            true

    check "disposed pixel frames reject access" disposed
    use resized = renderer.RenderPixels(state, 320, 192)
    check "pixel viewport resizing returns exact sample dimensions" (resized.Words.Length = 320 * 192 * 2)

    let rejected =
        try
            renderer.RenderPixels(state, 321, 192) |> ignore
            false
        with :? ArgumentException ->
            true

    check "unaligned pixel viewports fail before submission" rejected

checkPixelOwnership ()

// A sloped, smooth-shaded surface must not shadow itself across the filter footprint.
let checkSlopedReceiver () =
    let fixture = model true 1.f false
    let fingerprint = String.replicate 64 "1"

    let profile =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "avatar-shadow-" + Guid.NewGuid().ToString("N") + ".json")

    try
        for slope in [ -1.2f; 0.f; 1.2f ] do
            let source =
                { fixture with
                    SourceSha256 = Some fingerprint
                    Vertices =
                        fixture.Vertices
                        |> Array.map (fun v ->
                            { v with
                                Position = Vector3(v.Position.X, v.Position.Y, v.Position.X * slope)
                                Normal = Vector3.Normalize(Vector3(0.3f, 0.1f, -1.f))
                            })
                }

            let pixels shadow =
                System.IO.File.WriteAllText(
                    profile,
                    MaterialJson.text (
                        MaterialJson.objectValue
                            [
                                "model", box (source.Name)
                                "modelSha256", box (fingerprint)
                                "lighting",
                                box (
                                    (MaterialJson.objectValue
                                        [
                                            "direction", box ([| -0.35f; 0.45f; -0.82f |])
                                            "key", box (1.2f)
                                            "fill", box (0.32f)
                                            "rim", box (0.f)
                                            "shadow", box (shadow)
                                            "exposure", box (1.f)
                                        ])
                                )
                                "materials",
                                box (
                                    [|
                                        (MaterialJson.objectValue
                                            [
                                                "index", box (0)
                                                "name", box ("surface")
                                                "role", box ("generic")
                                                "roughness", box (0.6f)
                                                "metalness", box (0.f)
                                                "reflectance", box (0.03f)
                                                "wrap", box (0.f)
                                                "authoredBlend", box (0.f)
                                            ])
                                    |]
                                )
                            ]
                    )
                )

                use renderer = new StageRenderer.Renderer(source, materialProfile = profile)
                use frame = renderer.RenderPixels(state, 640, 384)
                frame.Words.ToArray()

            let unshadowed, shadowed = pixels 0.f, pixels 1.f
            let mutable changed, total = 0, 0

            for i in 0..2 .. unshadowed.Length - 2 do
                if unshadowed[i] >>> 24 <> 0u then
                    total <- total + 1

                    if
                        [ 0; 8; 16 ]
                        |> List.exists (fun shift ->
                            abs (
                                int ((unshadowed[i] >>> shift) &&& 255u)
                                - int ((shadowed[i] >>> shift) &&& 255u)
                            )
                                >
                                2)
                    then
                        changed <- changed + 1

            check
                (sprintf "sloped receiver has no widespread self-shadow acne (%g, %d/%d)" slope changed total)
                (total > 100 && float changed / float total < 0.005)
    finally
        System.IO.File.Delete profile

checkSlopedReceiver ()

let checkSdef () =
    let original = model true 1.f false

    let bones =
        [|
            { original.Bones[0] with
                Name = "頭"
                Position = Vector3(0.f, 1.f, 0.f)
            }
            original.Bones[0]
        |]

    let state =
        { Scene.initial with
            Zoom = 0.16f
            Pan = Vector3(0.f, -0.5f, 0.f)
        }

    for weight, angle in [ 0.f, 1.1f; 1.f, 1.1f; 0.5f, 1.1f; 0.25f, 1.1f; 0.5f, 3.12f ] do
        let control =
            {
                Center = Vector3(0.1f, 0.5f, 0.f)
                Radius0 = Vector3(-0.2f, 0.f, 0.f)
                Radius1 = Vector3(0.2f, 1.f, 0.f)
            }

        let source =
            { original with
                Bones = bones
                Vertices =
                    original.Vertices
                    |> Array.map (fun v ->
                        { v with
                            Bones = [| 0; 1 |]
                            Weights = [| weight; 1.f - weight |]
                            Sdef = Some control
                        })
                Morphs = [| Morph.vertex "test" [| struct (0, Vector3(0.05f, 0.02f, 0.f)) |] |]
            }

        let matrices =
            [| Matrix4x4.CreateRotationZ angle; Matrix4x4.CreateRotationZ(-angle) |]

        let skinning = Skinning.Evaluator(matrices)

        let expected =
            { source with
                Morphs = [||]
                Vertices =
                    source.Vertices
                    |> Array.mapi (fun i v ->
                        let p = v.Position + (if i = 0 then Vector3(0.05f, 0.02f, 0.f) else Vector3.Zero)
                        let position = skinning.Position(v, p)

                        let rotation =
                            Quaternion.Slerp(
                                Skinning.rotation matrices[v.Bones[0]],
                                Skinning.rotation matrices[v.Bones[1]],
                                1.f - v.Weights[0]
                            )

                        let normal = Vector3.Transform(v.Normal, rotation)

                        { v with
                            Position = position
                            Normal = Vector3.Normalize normal
                            Sdef = None
                            Bones = [| 0 |]
                            Weights = [| 1.f |]
                        })
            }

        use gpu = new GpuRaster.Renderer(source)

        use actual =
            gpu.RenderPixels(
                state,
                (fun () ->
                    {
                        Matrices = matrices
                        MorphWeights = [| 1.f |]
                    }),
                640,
                384
            )

        use oracle = new GpuRaster.Renderer(expected)

        use reference =
            oracle.RenderPixels(
                state,
                (fun () ->
                    {
                        Matrices = Array.create 2 Matrix4x4.Identity
                        MorphWeights = [||]
                    }),
                640,
                384
            )

        let a = actual.Words.ToArray()
        let b = reference.Words.ToArray()
        let mutable changed, total = 0, 0

        for i in 0..2 .. a.Length - 2 do
            if (a[i] >>> 24) <> 0u || (b[i] >>> 24) <> 0u then
                total <- total + 1

                if
                    (a[i] >>> 24) <> (b[i] >>> 24)
                    || [ 0; 8; 16 ]
                       |> List.exists (fun shift ->
                           abs (int ((a[i] >>> shift) &&& 255u) - int ((b[i] >>> shift) &&& 255u)) > 2)
                then
                    changed <- changed + 1

        check
            (sprintf
                "SDEF GPU matches CPU pose and Morph oracle (weight %g, angle %g; changed %d/%d)"
                weight
                angle
                changed
                total)
            (total > 100 && float changed / float total < 0.005)

checkSdef ()

// Independent lighting fixtures isolate reflection energy and shadow softness.
let checkStudioLighting () =
    let profile =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "avatar-studio-" + Guid.NewGuid().ToString("N") + ".json")

    let fingerprint = String.replicate 64 "A"

    let pixels source reflection radius roughness shadow key =
        let source =
            { source with
                SourceSha256 = Some fingerprint
            }

        System.IO.File.WriteAllText(
            profile,
            MaterialJson.text (
                MaterialJson.objectValue
                    [
                        "model", box (source.Name)
                        "modelSha256", box (fingerprint)
                        "lighting",
                        box (
                            (MaterialJson.objectValue
                                [
                                    "direction", box ([| -0.35f; 0.45f; -0.82f |])
                                    "key", box (key)
                                    "fill", box (0.f)
                                    "rim", box (0.f)
                                    "shadow", box (shadow)
                                    "exposure", box (1.f)
                                    "reflection", box (reflection)
                                    "sourceRadius", box (radius)
                                ])
                        )
                        "materials",
                        box (
                            source.Materials
                            |> Array.mapi (fun index material ->
                                (MaterialJson.objectValue
                                    [
                                        "index", box (index)
                                        "name", box (material.Name)
                                        "role", box ("generic")
                                        "roughness", box (roughness)
                                        "metalness", box (0.f)
                                        "reflectance", box (0.08f)
                                        "authoredBlend", box (0.f)
                                    ]))
                        )
                    ]
            )
        )

        use renderer = new StageRenderer.Renderer(source, materialProfile = profile)
        use frame = renderer.RenderPixels(state, 640, 384)
        frame.Words.ToArray()

    let rgb word =
        [| for shift in [ 0; 8; 16 ] -> int ((word >>> shift) &&& 255u) |] |> Array.sum

    try
        let fixture = model true 1.f false
        let dark = pixels fixture 0.f 0.f 0.3f 0.f 0.f
        let reflected = pixels fixture 1.f 0.f 0.3f 0.f 0.f
        let rough = pixels fixture 1.f 0.f 0.9f 0.f 0.f

        let indices =
            [|
                for i in 0..2 .. dark.Length - 2 do
                    if dark[i] >>> 24 = 1u then
                        yield i
            |]

        let energy (words: uint32 array) =
            indices |> Array.sumBy (fun i -> rgb words[i])

        check
            "HDR environment lights a material with all direct lights disabled"
            (indices.Length > 100 && energy reflected > energy dark + indices.Length * 20)

        check
            "roughness changes prefiltered reflection response"
            (abs (energy reflected - energy rough) > indices.Length * 10)

        check "studio reflections reproduce identical fixed inputs" (reflected = pixels fixture 1.f 0.f 0.3f 0.f 0.f)
        let source = receiverScene true false false
        let unshadowed = pixels source 0.f 0.2f 0.6f 0.f 1.2f
        let hard = pixels source 0.f 0.f 0.6f 1.f 1.2f
        let soft = pixels source 0.f 0.2f 0.6f 1.f 1.2f

        let receiver =
            [|
                for i in 0..2 .. soft.Length - 2 do
                    if soft[i] >>> 24 = 2u then
                        yield i
            |]

        let changed (a: uint32 array) (b: uint32 array) =
            receiver
            |> Array.filter (fun i -> abs (rgb a[i] - rgb b[i]) > 6)
            |> Array.length

        check "soft shadows retain occluder visibility" (changed unshadowed soft > 100)
        check "angular source radius changes the shadow transition" (changed hard soft > 20)
        check "soft shadows reproduce identical fixed inputs" (soft = pixels source 0.f 0.2f 0.6f 1.f 1.2f)

        let transition (words: uint32 array) =
            receiver
            |> Array.filter (fun i ->
                let reference = float (rgb unshadowed[i])
                let value = float (rgb words[i])
                value > reference * 0.15 && value < reference * 0.85)
            |> Array.length

        check
            (sprintf
                "soft shadows widen the partial-visibility transition (%d > %d)"
                (transition soft)
                (transition hard))
            (transition soft > transition hard)

        for slope in [ -1.2f; 0.f; 1.2f ] do
            let sloped =
                { fixture with
                    Vertices =
                        fixture.Vertices
                        |> Array.map (fun v ->
                            { v with
                                Position = Vector3(v.Position.X, v.Position.Y, v.Position.X * slope)
                                Normal = Vector3.Normalize(Vector3(0.3f, 0.1f, -1.f))
                            })
                }

            let reference = pixels sloped 0.f 0.2f 0.6f 0.f 1.2f
            let actual = pixels sloped 0.f 0.2f 0.6f 1.f 1.2f

            let surface =
                [|
                    for i in 0..2 .. actual.Length - 2 do
                        if actual[i] >>> 24 = 1u then
                            yield i
                |]

            let changed =
                surface
                |> Array.filter (fun i -> abs (rgb actual[i] - rgb reference[i]) > 6)
                |> Array.length

            check
                (sprintf "soft shadows avoid sloped receiver acne (%g, %d/%d)" slope changed surface.Length)
                (surface.Length > 100 && float changed / float surface.Length < 0.005)
    finally
        System.IO.File.Delete(profile)

checkStudioLighting ()

let checkSecondaryMotion () =
    let source =
        { model true 1.f false with
            SourceSha256 = Some(String.replicate 64 "A")
        }

    let path =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "avatar-motion-" + Guid.NewGuid().ToString("N") + ".json")

    try
        System.IO.File.WriteAllText(
            path,
            MaterialJson.text (
                MaterialJson.objectValue
                    [
                        "modelSha256", box (source.SourceSha256.Value)
                        "springs",
                        box (
                            [|
                                (MaterialJson.objectValue
                                    [
                                        "bone", box (0)
                                        "name", box ("root")
                                        "tip", box ([| 1.f; 0.f; 0.f |])
                                        "stiffness", box (4.f)
                                        "damping", box (3.f)
                                        "gravity", box ([| 0.f; -2.f; 0.f |])
                                        "radius", box (0.04f)
                                        "maxAngle", box (0.6f)
                                    ])
                            |]
                        )
                        "colliders", box (([||]: obj array))
                    ]
            )
        )

        use renderer = new StageRenderer.Renderer(source, motionProfile = path)

        let pixels time =
            use frame = renderer.RenderPixels({ state with Time = time }, 640, 384)
            frame.Words.ToArray()

        let initial = pixels 0.

        for i in 1..60 do
            pixels (float i / 30.) |> ignore

        let moved = pixels 2.
        check "secondary bone motion reaches GPU color and picking" (moved <> initial)
        check "paused secondary motion preserves exact pixel output" (pixels 2. = moved)
        renderer.Reset()
        check "renderer reset clears secondary-motion history" (pixels 2. = initial)
    finally
        System.IO.File.Delete(path)

checkSecondaryMotion ()

// A pigment override must match a constant albedo while preserving alpha and picking.
let checkPaint () =
    let path =
        IO.Path.Combine(IO.Path.GetTempPath(), "avatar-paint-" + Guid.NewGuid().ToString("N") + ".json")

    let fingerprint = String.replicate 64 "B"
    let pigment = Rgba32(51uy, 153uy, 204uy, 255uy)

    let pixels alpha (color: Rgba32) weight =
        let source = model true 1.f false

        let source =
            { source with
                SourceSha256 = Some fingerprint
                Textures = [| textureImage 1 1 [| Rgba32(color.R, color.G, color.B, alpha) |] |]
                Materials =
                    [|
                        { source.Materials[0] with
                            Texture = 0
                            Diffuse = Vector4.One
                        }
                    |]
            }

        let material =
            System.Collections.Generic.Dictionary<string, obj>(
                dict
                    [
                        "index", box 0
                        "name", box source.Materials[0].Name
                        "role", box "generic"
                        "authoredBlend", box 0.f
                    ]
            )

        match weight with
        | Some value ->
            material.Add("paintColor", box [| 0.2f; 0.6f; 0.8f |])
            material.Add("paintWeight", box value)
        | None -> ()

        IO.File.WriteAllText(
            path,
            MaterialJson.text (
                MaterialJson.objectValue
                    [
                        "model", box (source.Name)
                        "modelSha256", box (fingerprint)
                        "lighting",
                        box (
                            (MaterialJson.objectValue
                                [
                                    "direction", box ([| 0.f; 0.f; -1.f |])
                                    "key", box (1.f)
                                    "fill", box (0.2f)
                                    "rim", box (0.f)
                                    "shadow", box (0.f)
                                    "exposure", box (1.f)
                                ])
                        )
                        "materials", box ([| material |])
                    ]
            )
        )

        use renderer = new StageRenderer.Renderer(source, materialProfile = path)
        use frame = renderer.RenderPixels(state, 320, 192)
        frame.Words.ToArray()

    try
        for alpha in [ 0uy; 128uy; 255uy ] do
            let red = Rgba32(230uy, 30uy, 20uy, 255uy)
            let reference = pixels alpha pigment None
            let painted = pixels alpha red (Some 1.f)
            let mutable maximumError = 0
            let mutable coverageMatches = true

            for i in 0..2 .. reference.Length - 2 do
                coverageMatches <-
                    coverageMatches
                    && ((reference[i] >>> 24) = (painted[i] >>> 24))
                    && reference[i + 1] = painted[i + 1]

                for shift in [ 0; 8; 16 ] do
                    maximumError <-
                        max
                            maximumError
                            (abs (int ((reference[i] >>> shift) &&& 255u) - int ((painted[i] >>> shift) &&& 255u)))

            check
                (sprintf "paint matches constant albedo and retains alpha/picking (%d, error %d)" alpha maximumError)
                (coverageMatches && maximumError <= 1)

            check
                (sprintf "zero paint weight preserves authored pixels (%d)" alpha)
                (pixels alpha red None = pixels alpha red (Some 0.f))
    finally
        IO.File.Delete path

checkPaint ()

// A smooth height field remains visible to every direction within this emitter cone.
// This complements planar receivers; it does not qualify layered contact shadows.
let checkCurvedReceiver () =
    let seed = model true 1.f false
    let grid = 20

    let vertices =
        [|
            for y in 0..grid do
                for x in 0..grid do
                    let a = 2.f * float32 x / float32 grid - 1.f
                    let b = 2.f * float32 y / float32 grid
                    let z = 0.15f * sin (2.8f * a) * cos (2.8f * b)
                    let dx = 0.42f * cos (2.8f * a) * cos (2.8f * b)
                    let dy = -0.42f * sin (2.8f * a) * sin (2.8f * b)

                    yield
                        { seed.Vertices[0] with
                            Position = Vector3(a, b, z)
                            Normal = Vector3.Normalize(Vector3(dx, dy, -1.f))
                        }
        |]

    let indices =
        [|
            for y in 0 .. grid - 1 do
                for x in 0 .. grid - 1 do
                    let a = y * (grid + 1) + x
                    yield! [| a; a + grid + 1; a + 1; a + 1; a + grid + 1; a + grid + 2 |]
        |]

    let direction = Vector3.Normalize(Vector3(-0.35f, 0.45f, -0.82f))

    let exposed =
        indices
        |> Array.chunkBySize 3
        |> Array.forall (fun ids ->
            let a, b, c =
                vertices[ids[0]].Position, vertices[ids[1]].Position, vertices[ids[2]].Position

            Vector3.Dot(Vector3.Normalize(Vector3.Cross(b - a, c - a)), direction) > sin 0.2f)

    check "curved receiver fixture faces the complete emitter cone" exposed

    let source =
        { seed with
            Name = "curved receiver"
            SourceSha256 = Some(String.replicate 64 "C")
            Vertices = vertices
            Indices = indices
            Materials =
                [|
                    { seed.Materials[0] with
                        Count = indices.Length
                    }
                |]
        }

    let path =
        IO.Path.Combine(IO.Path.GetTempPath(), "avatar-curve-" + Guid.NewGuid().ToString("N") + ".json")

    let pixels radius shadow =
        IO.File.WriteAllText(
            path,
            MaterialJson.text (
                MaterialJson.objectValue
                    [
                        "model", box (source.Name)
                        "modelSha256", box (source.SourceSha256.Value)
                        "lighting",
                        box (
                            (MaterialJson.objectValue
                                [
                                    "direction", box ([| direction.X; direction.Y; direction.Z |])
                                    "key", box (1.2f)
                                    "fill", box (0.1f)
                                    "rim", box (0.f)
                                    "shadow", box (shadow)
                                    "exposure", box (1.f)
                                    "sourceRadius", box (radius)
                                ])
                        )
                        "materials",
                        box (
                            [|
                                (MaterialJson.objectValue
                                    [
                                        "index", box (0)
                                        "name", box ("surface")
                                        "role", box ("generic")
                                        "authoredBlend", box (0.f)
                                        "roughness", box (1.f)
                                        "reflectance", box (0.f)
                                    ])
                            |]
                        )
                    ]
            )
        )

        use renderer = new StageRenderer.Renderer(source, materialProfile = path)
        use frame = renderer.RenderPixels(state, 640, 384)
        frame.Words.ToArray()

    let rgb word =
        [ 0; 8; 16 ] |> List.sumBy (fun shift -> int ((word >>> shift) &&& 255u))

    try
        let reference = pixels 0.2f 0.f

        let visible =
            [|
                for i in 0..2 .. reference.Length - 2 do
                    if reference[i] >>> 24 <> 0u then
                        yield i
            |]

        for radius in [ 0.f; 0.2f ] do
            let actual = pixels radius 1.f

            let changed =
                visible
                |> Array.filter (fun i -> abs (rgb actual[i] - rgb reference[i]) > 6)
                |> Array.length

            check
                (sprintf "unobstructed curved receiver has no widespread acne (%g, %d/%d)" radius changed visible.Length)
                (visible.Length > 10000 && float changed / float visible.Length < 0.005)
    finally
        IO.File.Delete path

checkCurvedReceiver ()

// Isolate artistic shape shading from cast shadows and unrelated material responses.
let checkToonDiffuse () =
    let path =
        IO.Path.Combine(IO.Path.GetTempPath(), "avatar-toon-" + Guid.NewGuid().ToString("N") + ".json")

    let fingerprint = String.replicate 64 "B"

    let pixels source selected band key shadow =
        let source =
            { source with
                SourceSha256 = Some fingerprint
            }

        let materials =
            source.Materials
            |> Array.mapi (fun index material ->
                let entry =
                    Collections.Generic.Dictionary<string, obj>(
                        dict
                            [
                                "index", box index
                                "name", box material.Name
                                "role", box "generic"
                                "authoredBlend", box 0.f
                            ]
                    )

                if index = selected then
                    band |> Option.iter (fun value -> entry.Add("toon", box value))

                entry)

        IO.File.WriteAllText(
            path,
            MaterialJson.text (
                MaterialJson.objectValue
                    [
                        "model", box (source.Name)
                        "modelSha256", box (fingerprint)
                        "lighting",
                        box (
                            (MaterialJson.objectValue
                                [
                                    "direction", box ([| -0.35f; 0.45f; -0.82f |])
                                    "key", box (key)
                                    "fill", box (0.2f)
                                    "rim", box (0.1f)
                                    "shadow", box (shadow)
                                    "exposure", box (1.f)
                                    "reflection", box (0.5f)
                                ])
                        )
                        "materials", box (materials)
                    ]
            )
        )

        use renderer = new StageRenderer.Renderer(source, materialProfile = path)
        use frame = renderer.RenderPixels(state, 320, 192)
        frame.Words.ToArray()

    let band weight shift softness =
        Some(
            MaterialJson.objectValue
                [
                    "shadeColor", box ([| 0.8f; 0.55f; 0.65f |])
                    "weight", box (weight)
                    "shift", box (shift)
                    "softness", box (softness)
                ]
        )

    let rgb word =
        [ 0; 8; 16 ] |> List.sumBy (fun shift -> int ((word >>> shift) &&& 255u))

    try
        let fixture = model true 1.f false
        let baseline = pixels fixture 0 None 1.f 0.f
        check "zero Toon weight preserves studio pixels" (baseline = pixels fixture 0 (band 0.f 0.f 0.f) 1.f 0.f)
        let lit = pixels fixture 0 (band 1.f 1.f 0.f) 1.f 0.f
        let shade = pixels fixture 0 (band 1.f -1.f 0.f) 1.f 0.f

        let interior =
            [|
                for i in 0..2 .. lit.Length - 2 do
                    if lit[i] >>> 24 = 1u then
                        yield i
            |]

        check
            "Toon shift controls light and shade regions"
            (interior.Length > 100
             && interior |> Array.averageBy (fun i -> float (rgb lit[i] - rgb shade[i])) > 30.)

        check "zero-width Toon bands reproduce fixed inputs" (shade = pixels fixture 0 (band 1.f -1.f 0.f) 1.f 0.f)

        check
            "Toon does not alter fill, rim, or reflections with the key disabled"
            (pixels fixture 0 None 0.f 0.f = pixels fixture 0 (band 1.f 0.f 0.2f) 0.f 0.f)

        let source = receiverScene true false false
        let original = pixels source 0 None 1.f 1.f
        let selective = pixels source 0 (band 1.f -1.f 0.2f) 1.f 1.f

        let receiver =
            // MSAA legitimately mixes neighboring materials at boundaries.
            [|
                for y in 1..190 do
                    for x in 1..318 do
                        let sameMaterial =
                            [
                                for dy in -1 .. 1 do
                                    for dx in -1 .. 1 -> original[((y + dy) * 320 + x + dx) * 2] >>> 24 = 2u
                            ]

                        if List.forall id sameMaterial then
                            yield (y * 320 + x) * 2
            |]

        check
            "Toon controls do not recolor other materials"
            (receiver.Length > 100
             && receiver |> Array.forall (fun i -> original[i] = selective[i]))

        let unshadowed = pixels source 1 (band 1.f 0.f 0.2f) 1.f 0.f
        let shadowed = pixels source 1 (band 1.f 0.f 0.2f) 1.f 1.f

        check
            "Toon diffuse retains cast shadows"
            (receiver
             |> Array.filter (fun i -> rgb unshadowed[i] - rgb shadowed[i] > 20)
             |> Array.length
                >
                20)
    finally
        IO.File.Delete path

checkToonDiffuse ()

// Verify ordered two-pass alpha blending, UV/Material Morphs, anime shading extensions, bloom, hair drop shadow, and AgX grading.
let checkAnimeAndPipelineExtensions () =
    let tempRoot =
        IO.Path.Combine(IO.Path.GetTempPath(), "avatar-anime-gpu-" + Guid.NewGuid().ToString("N"))

    IO.Directory.CreateDirectory tempRoot |> ignore

    try
        let rgbSum word =
            [ 0; 8; 16 ] |> List.sumBy (fun shift -> int ((word >>> shift) &&& 255u))

        let channel shift word = int ((word >>> shift) &&& 255u)

        // 1. Ordered alpha blending: foreground red layer (z = -0.2, alpha = 0.85) over background blue layer (z = 0.2, alpha = 0.85).
        // Under ordered Over blending, swapping draw order reverses the dominant hue; commutative WBOIT would produce identical mud.
        let layeredModel redFirst =
            let quad z =
                [|
                    for x, y in [ -1.f, 0.f; -1.f, 2.f; 1.f, 2.f; 1.f, 0.f ] ->
                        {
                            Position = Vector3(x, y, z)
                            Normal = -Vector3.UnitZ
                            UV = Vector2.Zero
                            Bones = [| 0 |]
                            Weights = [| 1.f |]
                            Sdef = None
                            EdgeScale = 1.f
                        }
                |]

            let backVerts = quad 0.2f
            let frontVerts = quad -0.2f

            let mat name color first =
                {
                    Name = name
                    Diffuse = color
                    Texture = -1
                    Specular = Vector3.Zero
                    Shininess = 0.f
                    Ambient = Vector3.Zero
                    SphereTexture = -1
                    SphereMode = 0
                    ToonTexture = -1
                    First = first
                    Count = 6
                    DoubleSided = true
                    EdgeEnabled = false
                    EdgeSize = 0.f
                    EdgeColor = Vector4.Zero
                }

            let blueBack = mat "back" (Vector4(0.05f, 0.1f, 0.95f, 0.85f)) 0
            let redFront = mat "front" (Vector4(0.95f, 0.1f, 0.05f, 0.85f)) 6

            {
                Name = "ordered-layers"
                SourceSha256 = None
                Vertices = Array.append backVerts frontVerts
                Indices = [| 0; 1; 2; 0; 2; 3; 4; 5; 6; 4; 6; 7 |]
                Textures = [||]
                Materials =
                    if redFirst then
                        [| redFront; blueBack |]
                    else
                        [| blueBack; redFront |]
                Bones = [| Bone.simple "root" Vector3.Zero -1 |]
                Morphs = [||]
                RigidBodies = [||]
                Joints = [||]
                Height = 2.f
            }

        let sampleCenter scene =
            use r = new StageRenderer.Renderer(scene)
            use px = r.RenderPixels(state, 320, 192)
            px.Words[(96 * 320 + 160) * 2]

        let backThenFront = sampleCenter (layeredModel false)
        let frontThenBack = sampleCenter (layeredModel true)

        check
            "ordered MSAA translucency preserves foreground dominance over background"
            (channel 0 backThenFront > channel 16 backThenFront + 80
             && backThenFront <> frontThenBack)

        // 2. UV Morph & Material Morph on GPU.
        let baseTri = model true 1.f false

        let uvMatModel =
            { baseTri with
                Vertices =
                    [|
                        { baseTri.Vertices[0] with
                            UV = Vector2(0.1f, 0.2f)
                        }
                        { baseTri.Vertices[1] with
                            UV = Vector2(0.2f, 0.2f)
                        }
                        { baseTri.Vertices[2] with
                            UV = Vector2(0.2f, 0.3f)
                        }
                    |]
                Textures =
                    [|
                        textureImage
                            2
                            2
                            [|
                                Rgba32(250uy, 20uy, 20uy, 255uy)
                                Rgba32(20uy, 250uy, 20uy, 255uy)
                                Rgba32(20uy, 250uy, 20uy, 255uy)
                                Rgba32(20uy, 20uy, 250uy, 255uy)
                            |]
                    |]
                Materials =
                    [|
                        { baseTri.Materials[0] with
                            Texture = 0
                            Diffuse = Vector4.One
                        }
                    |]
                Morphs =
                    [|
                        { Morph.vertex "にこり" [||] with
                            Data =
                                MorphData.Uv
                                    [|
                                        struct (0, Vector2(0.7f, 0.6f))
                                        struct (1, Vector2(0.7f, 0.6f))
                                        struct (2, Vector2(0.7f, 0.6f))
                                    |]
                        }
                        { Morph.vertex "びっくり" [||] with
                            Data =
                                MorphData.Material
                                    [|
                                        {
                                            Material = 0
                                            IsAdditive = false
                                            Diffuse = Vector4(0.f, 0.f, 0.f, 1.f)
                                            Specular = Vector3.Zero
                                            Shininess = 0.f
                                            Ambient = Vector3.Zero
                                            EdgeColor = Vector4.One
                                            EdgeSize = 1.f
                                            TextureTint = Vector4.One
                                        }
                                    |]
                        }
                    |]
            }

        do
            use r = new StageRenderer.Renderer(uvMatModel)
            use neutralPx = r.RenderPixels(state, 320, 192)

            use uvShiftedPx =
                r.RenderPixels(
                    { state with
                        Time = 1.
                        Expression = Expression.Happy
                    },
                    320,
                    192
                )

            use darkenedPx =
                r.RenderPixels(
                    { state with
                        Time = 2.
                        Expression = Expression.Surprise
                    },
                    320,
                    192
                )

            use restoredPx = r.RenderPixels({ state with Time = 3. }, 320, 192)
            let a = neutralPx.Words.ToArray()
            let b = uvShiftedPx.Words.ToArray()
            let c = darkenedPx.Words.ToArray()
            let d = restoredPx.Words.ToArray()
            check "GPU UV morph shifts sampled texture coordinates" (a <> b)

            let energy (words: uint32 array) =
                [|
                    for i in 0..2 .. words.Length - 2 do
                        if words[i] >>> 24 = 1u then
                            yield rgbSum words[i]
                |]
                |> Array.sum

            check
                "GPU Material morph scales material diffuse energy and restores cleanly"
                (energy c < energy a / 2 && a = d)

        // Additive Material Morph reveals default-hidden (Diffuse.W = 0) decal geometry (e.g. blush / tears).
        let hiddenDecalModel =
            { uvMatModel with
                Materials =
                    [|
                        { uvMatModel.Materials[0] with
                            Diffuse = Vector4(1.f, 0.35f, 0.45f, 0.f)
                        }
                    |]
                Morphs =
                    [|
                        { Morph.vertex "照れ" [||] with
                            Data =
                                MorphData.Material
                                    [|
                                        {
                                            Material = 0
                                            IsAdditive = true
                                            Diffuse = Vector4(0.f, 0.f, 0.f, 1.f)
                                            Specular = Vector3.Zero
                                            Shininess = 0.f
                                            Ambient = Vector3.Zero
                                            EdgeColor = Vector4.Zero
                                            EdgeSize = 0.f
                                            TextureTint = Vector4.Zero
                                        }
                                    |]
                        }
                    |]
            }

        do
            use r = new StageRenderer.Renderer(hiddenDecalModel)
            use hiddenPx = r.RenderPixels(state, 320, 192)

            use revealedPx =
                r.RenderPixels(
                    { state with
                        Time = 1.
                        Expression = Expression.Shy
                    },
                    320,
                    192
                )

            let countHit (words: uint32 array) =
                let mutable n = 0

                for i in 0..2 .. words.Length - 2 do
                    if (words[i] >>> 24) = 1u then
                        n <- n + 1

                n

            check
                "GPU additive Material morph reveals initially transparent (diffuse.a = 0) decal"
                (countHit (hiddenPx.Words.ToArray()) = 0
                 && countHit (revealedPx.Words.ToArray()) > 100)

        // 3. Anime optical extensions (Kajiya-Kay hair specular, Subsurface band, Screen-space hair drop shadow, and HDR bloom).
        let fingerprint = String.replicate 64 "E"
        let layeredHairFace = receiverScene true false false

        let layeredHairFace =
            { layeredHairFace with
                Name = "hair-over-face"
                SourceSha256 = Some fingerprint
            }

        let profilePath = IO.Path.Combine(tempRoot, "anime-profile.json")

        let renderHairFace hairShadow bloom sss hairSpec =
            IO.File.WriteAllText(
                profilePath,
                MaterialJson.text (
                    MaterialJson.objectValue
                        [
                            "model", box (layeredHairFace.Name)
                            "modelSha256", box (fingerprint)
                            "lighting",
                            box (
                                (MaterialJson.objectValue
                                    [
                                        "direction", box ([| -0.35f; 0.55f; -0.75f |])
                                        "key", box (1.6f)
                                        "fill", box (0.25f)
                                        "rim", box (0.15f)
                                        "shadow", box (0.f)
                                        "exposure", box (1.2f)
                                        "reflection", box (0.6f)
                                        "ao", box (0.f)
                                        "bloom", box (bloom)
                                        "hairShadow", box (hairShadow)
                                    ])
                            )
                            "materials",
                            box (
                                [|
                                    box (
                                        MaterialJson.objectValue
                                            [
                                                "index", box (0)
                                                "name", box (layeredHairFace.Materials[0].Name)
                                                "role", box ("hair")
                                                "hairSpecular", box (hairSpec)
                                                "authoredBlend", box (0.f)
                                            ]
                                    )
                                    box (
                                        MaterialJson.objectValue
                                            [
                                                "index", box (1)
                                                "name", box (layeredHairFace.Materials[1].Name)
                                                "role", box ("face")
                                                "subsurface", box (sss)
                                                "authoredBlend", box (0.f)
                                            ]
                                    )
                                |]
                            )
                        ]
                )
            )

            use r = new StageRenderer.Renderer(layeredHairFace, materialProfile = profilePath)
            use px = r.RenderPixels(state, 320, 192)
            px.Words.ToArray()

        let baseNoDrop = renderHairFace 0.f 0.f 0.f 0.f
        let withDrop = renderHairFace 0.9f 0.f 0.f 0.f

        let faceShadowedPixels =
            [|
                for i in 0..2 .. baseNoDrop.Length - 2 do
                    if (baseNoDrop[i] >>> 24) = 2u && rgbSum baseNoDrop[i] - rgbSum withDrop[i] > 15 then
                        yield i
            |]

        check
            "screen-space hair drop shadow casts onto underlying face receiver without shadow maps"
            (faceShadowedPixels.Length > 25)

        let withHairSpec = renderHairFace 0.f 0.f 0.f 1.5f

        let hairEnergy (words: uint32 array) =
            [|
                for i in 0..2 .. words.Length - 2 do
                    if (words[i] >>> 24) = 1u then
                        yield rgbSum words[i]
            |]
            |> Array.sum

        check
            "Kajiya-Kay shifted hair specular adds visible anisotropic highlight energy"
            (hairEnergy withHairSpec > hairEnergy baseNoDrop)

        let withBloom = renderHairFace 0.f 1.2f 0.5f 1.5f
        check "HDR bloom alters surface highlight radiance" (withBloom <> withHairSpec)

        // 4. 4x MSAA Inverted-Hull Geometry Outline modulated by per-vertex EdgeScale without expanding picking hit mask.
        let outlineScene edgeScale =
            let baseM = model false 1.f false

            let frontVerts =
                baseM.Vertices
                |> Array.mapi (fun idx v ->
                    let radial =
                        if idx = 0 then Vector3(-0.7f, -0.3f, -0.65f)
                        elif idx = 1 then Vector3(0.f, 0.8f, -0.6f)
                        else Vector3(0.7f, -0.3f, -0.65f)

                    { v with
                        Normal = Vector3.Normalize radial
                        EdgeScale = edgeScale
                    })

            let backVerts =
                frontVerts
                |> Array.map (fun v ->
                    { v with
                        Normal = Vector3(v.Normal.X, v.Normal.Y, 0.65f) |> Vector3.Normalize
                    })

            { baseM with
                Vertices = Array.append frontVerts backVerts
                Indices = [| 0; 1; 2; 3; 5; 4 |]
                Materials =
                    [|
                        { baseM.Materials[0] with
                            Count = 6
                            DoubleSided = false
                            EdgeEnabled = true
                            EdgeSize = 1.8f
                            EdgeColor = Vector4(0.1f, 0.05f, 0.08f, 1.f)
                        }
                    |]
            }

        let renderOutline edgeScale =
            use r = new StageRenderer.Renderer(outlineScene edgeScale)
            use px = r.RenderPixels(state, 320, 192)
            px.Words.ToArray()

        let zeroScalePx = renderOutline 0.f
        let fullScalePx = renderOutline 1.5f

        let bgAlteredByHull =
            [|
                for i in 0..2 .. zeroScalePx.Length - 2 do
                    if (zeroScalePx[i] >>> 24) = 0u && zeroScalePx[i] <> fullScalePx[i] then
                        yield i
            |]

        let pickUnchanged =
            [|
                for i in 0..2 .. zeroScalePx.Length - 2 -> (zeroScalePx[i] >>> 24) = (fullScalePx[i] >>> 24)
            |]
            |> Array.forall id

        check
            "inverted-hull MSAA geometry outline extrudes per-vertex EdgeScale without altering picking mask"
            (bgAlteredByHull.Length > 20 && pickUnchanged)

        // Colored Braille mode: emits only U+0020 or U+2801..U+28FF, preserves chromatic hues, and matches picking.
        let brailleScene =
            let baseM = model true 1.f false

            { baseM with
                Textures =
                    [|
                        textureImage 2 1 [| Rgba32(240uy, 70uy, 85uy, 255uy); Rgba32(60uy, 210uy, 245uy, 255uy) |]
                    |]
                Materials =
                    [|
                        { baseM.Materials[0] with
                            Texture = 0
                            Diffuse = Vector4.One
                        }
                    |]
                Vertices =
                    baseM.Vertices
                    |> Array.mapi (fun idx v ->
                        { v with
                            UV =
                                Vector2(
                                    (if v.Position.X < 0.f then 0.05f else 0.95f),
                                    (if idx % 2 = 0 then 0.2f else 0.8f)
                                )
                        })
            }

        use fullR = new StageRenderer.Renderer(brailleScene)

        use brailleR = new StageRenderer.Renderer(brailleScene)

        use fullCells = fullR.RenderFrame(state, 40, 20)

        use brailleCells =
            brailleR.RenderFrame(
                { state with
                    Mode = AvatarRenderMode.Cell CellDisplay.Braille
                },
                40,
                20
            )

        let fw = words fullCells
        let bw = words brailleCells
        let mutable occupiedBraille = 0
        let mutable warmCount = 0
        let mutable coolCount = 0
        let mutable validRepertoire = true
        let mutable pickingMatches = true

        for cell in 0 .. (40 * 20) - 1 do
            let o = cell * 5
            let cp = bw[o]
            let fg = bw[o + 1]
            let mat = bw[o + 3]

            if cp <> 32u && (cp < 0x2801u || cp > 0x28ffu) then
                validRepertoire <- false

            if mat <> fw[o + 3] || bw[o + 4] <> fw[o + 4] then
                pickingMatches <- false

            if cp >= 0x2801u && cp <= 0x28ffu then
                occupiedBraille <- occupiedBraille + 1
                let r = int ((fg >>> 16) &&& 255u)
                let b = int (fg &&& 255u)

                if r > b + 40 then
                    warmCount <- warmCount + 1
                elif b > r + 40 then
                    coolCount <- coolCount + 1

        check
            "colored Braille mode emits admitted U+2801..U+28FF glyphs with preserved hues and picking"
            (validRepertoire
             && pickingMatches
             && occupiedBraille > 20
             && warmCount > 5
             && coolCount > 5)

        // 5. Studio additive sphere-map (.spa, SphereMode = 2) fusion preserves luster even at authoredBlend = 0.
        let spaFingerprint = String.replicate 64 "9"

        let renderSpa sphereMode =
            let baseM = model true 1.f false

            let spaModel =
                { baseM with
                    Name = "spa-test"
                    SourceSha256 = Some spaFingerprint
                    Textures =
                        [|
                            textureImage 1 1 [| Rgba32(25uy, 30uy, 40uy, 255uy) |]
                            textureImage 1 1 [| Rgba32(120uy, 235uy, 250uy, 255uy) |]
                        |]
                    Materials =
                        [|
                            { baseM.Materials[0] with
                                Texture = 0
                                Diffuse = Vector4.One
                                SphereTexture = if sphereMode = 0 then -1 else 1
                                SphereMode = sphereMode
                            }
                        |]
                }

            let spaProfile = IO.Path.Combine(tempRoot, "spa-profile.json")

            IO.File.WriteAllText(
                spaProfile,
                MaterialJson.text (
                    MaterialJson.objectValue
                        [
                            "model", box ("spa-test")
                            "modelSha256", box (spaFingerprint)
                            "lighting",
                            box (
                                (MaterialJson.objectValue
                                    [
                                        "direction", box ([| -0.35f; 0.45f; -0.82f |])
                                        "key", box (1.0f)
                                        "fill", box (0.2f)
                                        "rim", box (0.f)
                                        "shadow", box (0.f)
                                        "exposure", box (1.f)
                                    ])
                            )
                            "materials",
                            box (
                                [|
                                    (MaterialJson.objectValue
                                        [
                                            "index", box (0)
                                            "name", box (spaModel.Materials[0].Name)
                                            "role", box ("generic")
                                            "roughness", box (0.9f)
                                            "authoredBlend", box (0.f)
                                        ])
                                |]
                            )
                        ]
                )
            )

            use r = new StageRenderer.Renderer(spaModel, materialProfile = spaProfile)
            use px = r.RenderPixels(state, 320, 192)
            px.Words[(96 * 320 + 160) * 2]

        let noSpaWord = renderSpa 0
        let withSpaWord = renderSpa 2

        check
            "Studio mode preserves PMX .spa additive sphere-map luster at zero authoredBlend"
            (rgbSum withSpaWord > rgbSum noSpaWord + 80)

        // 6. Anime see-through bangs (brow_bleed) transmits occluded eyebrows without altering unoccluded eyebrows.
        let bleedFingerprint = String.replicate 64 "8"

        let renderBrowBleed browZ seeThrough =
            let quad z =
                [|
                    for x, y in [ -0.8f, 0.2f; -0.8f, 1.8f; 0.8f, 1.8f; 0.8f, 0.2f ] ->
                        {
                            Position = Vector3(x, y, z)
                            Normal = -Vector3.UnitZ
                            UV = Vector2.Zero
                            Bones = [| 0 |]
                            Weights = [| 1.f |]
                            Sdef = None
                            EdgeScale = 1.f
                        }
                |]

            let bangVerts = quad -0.35f
            let browVerts = quad browZ

            let mkMat name color first =
                {
                    Name = name
                    Diffuse = color
                    Texture = -1
                    Specular = Vector3.Zero
                    Shininess = 0.f
                    Ambient = Vector3.Zero
                    SphereTexture = -1
                    SphereMode = 0
                    ToonTexture = -1
                    First = first
                    Count = 6
                    DoubleSided = false
                    EdgeEnabled = false
                    EdgeSize = 0.f
                    EdgeColor = Vector4.Zero
                }

            let bleedModel =
                {
                    Name = "bleed-test"
                    SourceSha256 = Some bleedFingerprint
                    Vertices = Array.append bangVerts browVerts
                    Indices = [| 0; 1; 2; 0; 2; 3; 4; 5; 6; 4; 6; 7 |]
                    Textures = [||]
                    Materials =
                        [|
                            mkMat "bang" (Vector4(0.06f, 0.08f, 0.12f, 1.f)) 0
                            mkMat "brow" (Vector4(0.95f, 0.25f, 0.30f, 1.f)) 6
                        |]
                    Bones = [| Bone.simple "root" Vector3.Zero -1 |]
                    Morphs = [||]
                    RigidBodies = [||]
                    Joints = [||]
                    Height = 2.f
                }

            let bleedProfile = IO.Path.Combine(tempRoot, "bleed-profile.json")

            IO.File.WriteAllText(
                bleedProfile,
                MaterialJson.text (
                    MaterialJson.objectValue
                        [
                            "model", box ("bleed-test")
                            "modelSha256", box (bleedFingerprint)
                            "lighting",
                            box (
                                (MaterialJson.objectValue
                                    [
                                        "direction", box ([| -0.35f; 0.45f; -0.82f |])
                                        "key", box (1.1f)
                                        "fill", box (0.3f)
                                        "rim", box (0.f)
                                        "shadow", box (0.f)
                                        "exposure", box (1.f)
                                    ])
                            )
                            "materials",
                            box (
                                [|
                                    box (
                                        MaterialJson.objectValue
                                            [
                                                "index", box (0)
                                                "name", box ("bang")
                                                "role", box ("hair")
                                                "hairSpecular", box (0.f)
                                                "authoredBlend", box (0.f)
                                            ]
                                    )
                                    box (
                                        MaterialJson.objectValue
                                            [
                                                "index", box (1)
                                                "name", box ("brow")
                                                "role", box ("generic")
                                                "seeThrough", box (seeThrough)
                                                "authoredBlend", box (0.5f)
                                            ]
                                    )
                                |]
                            )
                        ]
                )
            )

            use r = new StageRenderer.Renderer(bleedModel, materialProfile = bleedProfile)
            use px = r.RenderPixels(state, 320, 192)
            px.Words[(96 * 320 + 160) * 2]

        let occludedOff = renderBrowBleed -0.10f 0.f
        let occludedOn = renderBrowBleed -0.10f 0.45f
        let unoccludedOff = renderBrowBleed -0.55f 0.f
        let unoccludedOn = renderBrowBleed -0.55f 0.45f

        check
            "see-through bangs transmits occluded eyebrows while leaving unoccluded eyebrows unchanged"
            (channel 0 occludedOn > channel 0 occludedOff + 35
             && unoccludedOn = unoccludedOff)

        // 7. AQ1: Studio cast shadows on a PMX Toon material blend toward the Toon bottom-row shadow color instead of black.
        let aq1Fingerprint = String.replicate 64 "7"
        let aq1Profile = IO.Path.Combine(tempRoot, "aq1-profile.json")

        let renderToonShadow shadowColorOpt shadow =
            let baseScene = receiverScene true false false

            let textures, toonIdx =
                match shadowColorOpt with
                | Some bottom -> [| textureImage 1 2 [| Rgba32(255uy, 255uy, 255uy, 255uy); bottom |] |], 0
                | None -> [||], -1

            let scene =
                { baseScene with
                    Name = "aq1-toon-shadow"
                    SourceSha256 = Some aq1Fingerprint
                    Textures = textures
                    Materials =
                        [|
                            baseScene.Materials[0]
                            { baseScene.Materials[1] with
                                Diffuse = Vector4(0.95f, 0.95f, 0.95f, 1.f)
                                ToonTexture = toonIdx
                            }
                        |]
                }

            IO.File.WriteAllText(
                aq1Profile,
                MaterialJson.text (
                    MaterialJson.objectValue
                        [
                            "model", box (scene.Name)
                            "modelSha256", box (aq1Fingerprint)
                            "lighting",
                            box (
                                (MaterialJson.objectValue
                                    [
                                        "direction", box ([| -0.35f; 0.45f; -0.82f |])
                                        "key", box (1.2f)
                                        "fill", box (0.05f)
                                        "rim", box (0.f)
                                        "shadow", box (shadow)
                                        "exposure", box (1.f)
                                    ])
                            )
                            "materials",
                            box (
                                [|
                                    box (
                                        MaterialJson.objectValue
                                            [
                                                "index", box (0)
                                                "name", box (scene.Materials[0].Name)
                                                "role", box ("generic")
                                                "authoredBlend", box (0.f)
                                            ]
                                    )
                                    box (
                                        MaterialJson.objectValue
                                            [
                                                "index", box (1)
                                                "name", box (scene.Materials[1].Name)
                                                "role", box ("generic")
                                                "roughness", box (0.95f)
                                                "reflectance", box (0.f)
                                                "authoredBlend", box (0.f)
                                            ]
                                    )
                                |]
                            )
                        ]
                )
            )

            use r = new StageRenderer.Renderer(scene, materialProfile = aq1Profile)
            use px = r.RenderPixels(state, 320, 192)
            px.Words.ToArray()

        let noToonUnshadowed = renderToonShadow None 0.f
        let noToonShadowed = renderToonShadow None 1.f
        let blueToonShadowed = renderToonShadow (Some(Rgba32(30uy, 90uy, 250uy, 255uy))) 1.f

        let deepShadowIndices =
            [|
                for i in 0..2 .. noToonUnshadowed.Length - 2 do
                    if
                        (noToonUnshadowed[i] >>> 24) = 2u
                        && rgbSum noToonUnshadowed[i] - rgbSum noToonShadowed[i] > 180
                    then
                        yield i
            |]

        let blueMean =
            deepShadowIndices
            |> Array.averageBy (fun i -> float (channel 16 blueToonShadowed[i] - channel 0 blueToonShadowed[i]))

        let blackMean =
            deepShadowIndices
            |> Array.averageBy (fun i -> float (channel 16 noToonShadowed[i]))

        let blueValMean =
            deepShadowIndices
            |> Array.averageBy (fun i -> float (channel 16 blueToonShadowed[i]))

        check
            "Studio PMX Toon cast shadows blend toward the authored bottom-row hue instead of black"
            (deepShadowIndices.Length > 40 && blueMean > 60. && blueValMean > blackMean + 50.)

        // 8. AQ5: GPU graphics output area-filters smoothly at non-integer ratios and supports mixed-axis scaling.
        do
            let baseM = model true 1.f false

            let gradientModel =
                let gradPixels =
                    Array.init 256 (fun x ->
                        let v = byte x
                        Rgba32(v, v, v, 255uy))

                { baseM with
                    Vertices =
                        [|
                            for x, y, u in [ -2.f, -1.f, 0.f; -2.f, 3.f, 0.f; 2.f, 3.f, 1.f; 2.f, -1.f, 1.f ] ->
                                { baseM.Vertices[0] with
                                    Position = Vector3(x, y, 0.f)
                                    UV = Vector2(u, 0.5f)
                                }
                        |]
                    Indices = [| 0; 1; 2; 0; 2; 3 |]
                    Textures = [| textureImage 256 1 gradPixels |]
                    Materials =
                        [|
                            { baseM.Materials[0] with
                                Count = 6
                                Texture = 0
                                Diffuse = Vector4.One
                            }
                        |]
                }

            use r = new StageRenderer.Renderer(gradientModel)

            let renderGraphics cols rows cw ch =
                let mutable captured = 0, 0, Array.empty<uint32>

                let encode =
                    fun (w: int) (h: int) (samples: uint32 array) ->
                        captured <- w, h, samples[0 .. w * h * 2 - 1]
                        struct (Buffers.ArrayPool<byte>.Shared.Rent 4, 4)

                use _frame = r.RenderGraphicsFrame(state, cols, rows, cw, ch, encode)
                captured

            // 80x24 grid at 10x20 cell pixels -> 800x480 from 1280x768 (1.6x non-integer downsampling ratio).
            let gw, gh, gSamples = renderGraphics 80 24 10 20
            let midRow = gh / 2

            let diffs =
                [|
                    for x in gw / 4 .. (gw * 3 / 4) - 1 do
                        let a = gSamples[(midRow * gw + x) * 2]
                        let b = gSamples[(midRow * gw + x + 1) * 2]

                        if (a >>> 24) = 1u && (b >>> 24) = 1u then
                            yield abs (channel 0 b - channel 0 a)
                |]

            let maxStep = if diffs.Length > 0 then Array.max diffs else 999

            // Mixed-axis: 16x16 grid (128x256, scale 3 -> 384x768) to 32x12 cell pixels -> 512x192 (upscale X, downscale Y).
            let mw, mh, mSamples = renderGraphics 16 16 32 12

            let mixedCovered =
                [|
                    for i in 0..2 .. mSamples.Length - 2 do
                        if (mSamples[i] >>> 24) = 1u && channel 0 mSamples[i] > 30 then
                            yield i
                |]

            check
                "GPU graphics area filter preserves smooth non-integer gradients and handles mixed-axis scaling"
                (gw = 800
                 && gh = 480
                 && diffs.Length > 100
                 && maxStep <= 2
                 && mw = 512
                 && mh = 192
                 && mixedCovered.Length > 100)
    finally
        IO.Directory.Delete(tempRoot, true)

checkAnimeAndPipelineExtensions ()
