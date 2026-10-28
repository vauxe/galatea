// Run after building avatar-native and the Debug App. Requires a hardware GPU.
#r "../../src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll"

open System
open System.Numerics
open Galatea.Avatar

let check name condition =
    if not condition then
        failwith name

    printfn "PASS: %s" name

let model doubleSided alpha reverse =
    let vertex x y =
        { Position = Vector3(x, y, 0.f)
          Normal = -Vector3.UnitZ
          UV = Vector2.Zero
          Bones = [| 0 |]
          Weights = [| 1.f |] }

    { Name = "clockwise PMX triangle"
      Vertices = [| vertex -1.f 0.f; vertex 0.f 2.f; vertex 1.f 0.f |]
      Indices = if reverse then [| 2; 1; 0 |] else [| 0; 1; 2 |]
      Textures = [||]
      Materials =
        [| { Name = "surface"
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
             EdgeColor = Vector4.Zero } |]
      Bones =
        [| { Name = "root"
             Position = Vector3.Zero
             Parent = -1
             RotationSource = -1
             RotationWeight = 0.f } |]
      Morphs = [||]
      Height = 2.f }

let state = Scene.fullView Scene.initial

let render model =
    use renderer = new StageRenderer.Renderer(model)
    use frame = renderer.RenderFrame(state, 80, 24)
    frame.Words.ToArray()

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
                Vertices = reversed.Vertices |> Array.map (fun v -> { v with Normal = -v.Normal }) }

    check (sprintf "double-sided back lighting reverses the normal, alpha %g" alpha) (front = flipped)

let receiverScene doubleSided reverse hidden =
    let source = model doubleSided 1.f reverse

    let receiver =
        [| for x, y in [ -3.f, -2.f; -3.f, 4.f; 3.f, 4.f; 3.f, -2.f ] ->
               { source.Vertices[0] with
                   Position = Vector3(x, y, 1.f) } |]

    { source with
        Vertices = Array.append source.Vertices receiver
        Indices = Array.append source.Indices [| 3; 4; 5; 3; 5; 6 |]
        Materials =
            [| { source.Materials[0] with
                   Count = if hidden then 0 else 3 }
               { source.Materials[0] with
                   First = 3
                   Count = 6
                   DoubleSided = false } |]
        Height = 6.f }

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

    let rejected =
        try
            use frame = bounded.RenderFrame(state, 512, 512)
            false
        with :? InvalidOperationException as error ->
            error.Message.Contains("512 MiB", StringComparison.Ordinal)

    check "frame budget rejects excessive targets before allocation" rejected

checkBudget ()

let checkHistory () =
    use renderer = new StageRenderer.Renderer(model true 1.f false)
    use first = renderer.RenderFrame(state, 80, 24)
    use repeated = renderer.RenderFrame(state, 80, 24)
    check "unchanged input retains identical characters and colors" (first.Words.ToArray() = repeated.Words.ToArray())
    renderer.Reset()
    use reset = renderer.RenderFrame(state, 80, 24)
    check "history reset reproduces the independent fit" (first.Words.ToArray() = reset.Words.ToArray())
    use changed = renderer.RenderFrame({ state with Yaw = state.Yaw + 0.5f }, 80, 24)
    check "camera changes replace historical output" (first.Words.ToArray() <> changed.Words.ToArray())

checkHistory ()
