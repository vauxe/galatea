namespace Galatea.Avatar

open System
open System.Collections.Generic
open System.Numerics
open System.Threading.Tasks

module Scene =
    let initial =
        { Time = 0.
          Yaw = 0.f
          Pitch = 0.f
          Zoom = 1.f
          Pan = Vector3.Zero
          Composition = Composition.UpperBody
          Action = Action.Idle
          ActionStart = 0.
          Expression = Expression.Neutral
          SpeakingUntil = 0.
          Gaze = Vector2.Zero
          Light = 0
          Mode = AvatarRenderMode.Full }

    let resetView (state: SceneState) =
        { state with
            Yaw = initial.Yaw
            Pitch = initial.Pitch
            Zoom = initial.Zoom
            Pan = Vector3.Zero
            Composition = initial.Composition }

    let fullView (state: SceneState) =
        { state with
            Composition = Composition.Full
            Zoom = 1.f
            Pan = Vector3.Zero }

    /// Compute camera bounds from posed positions; interactive deformation runs on the GPU.
    let positions (model: Model) (state: SceneState) =
        let pose = Animator.Evaluator(model).Evaluate state
        let skin, weights = pose.Matrices, pose.MorphWeights
        let positions = model.Vertices |> Array.map (fun v -> v.Position)

        for m in 0 .. model.Morphs.Length - 1 do
            if weights[m] > 0.f then
                for i, delta in model.Morphs[m].Offsets do
                    positions[i] <- positions[i] + delta * weights[m]

        let skinning = Skinning.Evaluator(skin)

        for i in 0 .. positions.Length - 1 do
            positions[i] <- skinning.Position(model.Vertices[i], positions[i])

        positions

    /// Compute min/max posed AABB directly without allocating an intermediate full-mesh Vector3 array.
    let internal positionBounds (model: Model) (state: SceneState) =
        let pose = Animator.Evaluator(model).Evaluate state
        let skin, weights = pose.Matrices, pose.MorphWeights
        let n = model.Vertices.Length
        let mutable anyMorph = false

        for m in 0 .. model.Morphs.Length - 1 do
            if weights[m] > 0.f && model.Morphs[m].Offsets.Length > 0 then
                anyMorph <- true

        let morphMap =
            if not anyMorph then
                ValueNone
            else
                let d = Dictionary<int, Vector3>(1024)

                for m in 0 .. model.Morphs.Length - 1 do
                    let w = weights[m]

                    if w > 0.f then
                        for i, delta in model.Morphs[m].Offsets do
                            match d.TryGetValue i with
                            | true, cur -> d[i] <- cur + delta * w
                            | _ -> d[i] <- model.Vertices[i].Position + delta * w

                ValueSome d

        if n < 4096 then
            let skinning = Skinning.Evaluator(skin)
            let mutable low = Vector3(Single.PositiveInfinity)
            let mutable high = Vector3(Single.NegativeInfinity)

            for i in 0 .. n - 1 do
                let v = model.Vertices[i]

                let basePos =
                    match morphMap with
                    | ValueSome map ->
                        match map.TryGetValue i with
                        | true, mp -> mp
                        | _ -> v.Position
                    | ValueNone -> v.Position

                let p = skinning.Position(v, basePos)
                low <- Vector3.Min(low, p)
                high <- Vector3.Max(high, p)

            struct (low, high)
        else
            let chunkSize = 8192
            let chunks = (n + chunkSize - 1) / chunkSize
            let lows = Array.create chunks (Vector3(Single.PositiveInfinity))
            let highs = Array.create chunks (Vector3(Single.NegativeInfinity))

            Parallel.For(
                0,
                chunks,
                fun c ->
                    let chunkSkinning = Skinning.Evaluator(skin)
                    let startIdx = c * chunkSize
                    let endIdx = min n (startIdx + chunkSize) - 1
                    let mutable lo = Vector3(Single.PositiveInfinity)
                    let mutable hi = Vector3(Single.NegativeInfinity)

                    match morphMap with
                    | ValueNone ->
                        for i = startIdx to endIdx do
                            let v = model.Vertices[i]
                            let p = chunkSkinning.Position(v, v.Position)
                            lo <- Vector3.Min(lo, p)
                            hi <- Vector3.Max(hi, p)
                    | ValueSome map ->
                        for i = startIdx to endIdx do
                            let v = model.Vertices[i]

                            let basePos =
                                match map.TryGetValue i with
                                | true, mp -> mp
                                | _ -> v.Position

                            let p = chunkSkinning.Position(v, basePos)
                            lo <- Vector3.Min(lo, p)
                            hi <- Vector3.Max(hi, p)

                    lows[c] <- lo
                    highs[c] <- hi
            )
            |> ignore

            let mutable low = lows[0]
            let mutable high = highs[0]

            for c = 1 to chunks - 1 do
                low <- Vector3.Min(low, lows[c])
                high <- Vector3.Max(high, highs[c])

            struct (low, high)
