namespace Galatea.Avatar

open System
open System.Numerics

module Camera =
    /// A fixed rest-pose landmark prevents camera shake from blinking and speech.
    let faceAnchor (model: Model) =
        match model.Bones |> Array.tryFind (fun bone -> bone.Name = "頭") with
        | Some head -> head.Position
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
        let positions = Scene.positions model Scene.initial
        let low = positions |> Array.reduce (fun a b -> Vector3.Min(a, b))
        let high = positions |> Array.reduce (fun a b -> Vector3.Max(a, b))

        [| for x in [ low.X; high.X ] do
               for y in [ low.Y; high.Y ] do
                   for z in [ low.Z; high.Z ] -> Vector3(x, y, z) |]

    let private baseFraming face height (bounds: Vector3 array) (state: SceneState) width rows pixelAspect =
        match state.Composition with
        | Composition.Full ->
            let target = (bounds[0] + bounds[bounds.Length - 1]) * 0.5f
            let cy, sy, cp, sp = cos state.Yaw, sin state.Yaw, cos state.Pitch, sin state.Pitch
            // Fit both axes with a 5% margin on each edge, including perspective depth.
            let halfWidth = float32 width * pixelAspect * 0.45f / (float32 rows * 1.57f)
            let halfHeight = 0.45f / 1.57f

            let distance =
                bounds
                |> Array.map (fun point ->
                    let v = point - target
                    let x, z = cy * v.X + sy * v.Z, -sy * v.X + cy * v.Z
                    let y, depth = cp * v.Y - sp * z, sp * v.Y + cp * z
                    max (max (abs x / halfWidth) (abs y / halfHeight)) 0.2f - depth)
                |> Array.max

            target, distance / state.Zoom
        | Composition.UpperBody -> face, height * 0.50f / state.Zoom
        | Composition.Close -> face, height * 0.40f / state.Zoom

    let targetAndDistance face height bounds state width rows pixelAspect =
        let target, distance = baseFraming face height bounds state width rows pixelAspect
        target + state.Pan, distance

    /// Move camera and orbit target together in the current screen plane.
    /// Geometry at target depth follows the pointer by the requested cell delta.
    let pan face height bounds columns rows deltaColumns deltaRows (state: SceneState) =
        let _, distance = targetAndDistance face height bounds state columns rows 0.5f
        let unitsPerRow = distance / (float32 (max 1 rows) * 1.57f)
        let cy, sy, cp, sp = cos state.Yaw, sin state.Yaw, cos state.Pitch, sin state.Pitch
        let right = Vector3(cy, 0.f, sy)
        let up = Vector3(sp * sy, cp, -sp * cy)

        { state with
            Pan =
                state.Pan - right * (float32 deltaColumns * 0.5f * unitsPerRow)
                + up * (float32 deltaRows * unitsPerRow) }

    let projection face height bounds (state: SceneState) width rows pixelAspect =
        let target, distance =
            targetAndDistance face height bounds state width rows pixelAspect

        let scale = float32 rows * 1.57f
        let cy, sy, cp, sp = cos state.Yaw, sin state.Yaw, cos state.Pitch, sin state.Pitch

        fun (point: Vector3) ->
            // Portraits orbit the face; full framing orbits the neutral body center.
            let v = point - target
            let x, z = cy * v.X + sy * v.Z, -sy * v.X + cy * v.Z
            let vz = sp * v.Y + cp * z + distance

            Vector3(
                float32 width * 0.5f + x * scale / (vz * pixelAspect),
                float32 rows * 0.5f - (cp * v.Y - sp * z) * scale / vz,
                vz
            )
