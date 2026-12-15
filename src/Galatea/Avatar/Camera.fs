namespace Galatea.Avatar

open System
open System.Numerics

module Camera =
    let private cotHalf degrees =
        1.f / tan (degrees * (MathF.PI / 360.f))

    let private fullProjection = cotHalf 34.f
    let private upperProjection = cotHalf 27.f
    let private closeProjection = cotHalf 24.f
    let private originalPortraitProjection = 3.14f

    let projectionY =
        function
        | Composition.Full -> fullProjection
        | Composition.UpperBody -> upperProjection
        | Composition.Close -> closeProjection

    /// A fixed rest-pose landmark prevents camera shake from blinking and speech.
    let faceAnchor (model: Model) =
        match PortraitRig.tryFind model with
        | Some rig -> model.Bones[rig.Head].Position
        | None ->
            let mutable low = Vector3(Single.PositiveInfinity)
            let mutable high = Vector3(Single.NegativeInfinity)

            for vertex in model.Vertices do
                low <- Vector3.Min(low, vertex.Position)
                high <- Vector3.Max(high, vertex.Position)

            let center = (low + high) * 0.5f
            Vector3(center.X, low.Y + (high.Y - low.Y) * 0.885f, center.Z)

    /// Stable neutral-pose bounds avoid camera pumping during animation.
    let fullBounds model =
        let struct (low, high) = Scene.positionBounds model Scene.initial

        [|
            for x in [ low.X; high.X ] do
                for y in [ low.Y; high.Y ] do
                    for z in [ low.Z; high.Z ] -> Vector3(x, y, z)
        |]

    let private baseFraming face height (bounds: Vector3 array) (state: SceneState) width rows pixelAspect =
        let projection = projectionY state.Composition
        // Preserve the original portrait's projected height at the target plane.
        let portraitDistance fraction =
            height * fraction * (projection / originalPortraitProjection) / state.Zoom

        match state.Composition with
        | Composition.Full ->
            let target = (bounds[0] + bounds[bounds.Length - 1]) * 0.5f
            let cy, sy, cp, sp = cos state.Yaw, sin state.Yaw, cos state.Pitch, sin state.Pitch
            // Fit both axes with a 5% margin on each edge, including perspective depth.
            let halfHeight = 0.9f / projection
            let halfWidth = halfHeight * float32 width * pixelAspect / float32 rows

            let distance =
                bounds
                |> Array.map (fun point ->
                    let v = point - target
                    let x, z = cy * v.X + sy * v.Z, -sy * v.X + cy * v.Z
                    let y, depth = cp * v.Y - sp * z, sp * v.Y + cp * z
                    max (max (abs x / halfWidth) (abs y / halfHeight)) 0.2f - depth)
                |> Array.max

            target, distance / state.Zoom
        | Composition.UpperBody -> face, portraitDistance 0.50f
        | Composition.Close -> face, portraitDistance 0.40f

    let targetAndDistance face height bounds state width rows pixelAspect =
        let target, distance = baseFraming face height bounds state width rows pixelAspect
        target + state.Pan, distance

    /// Move camera and orbit target together in the current screen plane.
    /// Geometry at target depth follows the pointer by the requested cell delta.
    let pan face height bounds columns rows deltaColumns deltaRows (state: SceneState) =
        let _, distance = targetAndDistance face height bounds state columns rows 0.5f

        let unitsPerRow =
            2.f * distance / (float32 (max 1 rows) * projectionY state.Composition)

        let cy, sy, cp, sp = cos state.Yaw, sin state.Yaw, cos state.Pitch, sin state.Pitch
        let right = Vector3(cy, 0.f, sy)
        let up = Vector3(sp * sy, cp, -sp * cy)

        { state with
            Pan =
                state.Pan - right * (float32 deltaColumns * 0.5f * unitsPerRow)
                + up * (float32 deltaRows * unitsPerRow)
        }
