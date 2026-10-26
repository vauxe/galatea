namespace Galatea.Avatar

open System.Numerics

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
          Light = 0 }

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

        for i in 0 .. positions.Length - 1 do
            let v = model.Vertices[i]
            let p = positions[i]
            let mutable result = Vector3.Zero

            for j in 0 .. v.Bones.Length - 1 do
                let matrix = skin[v.Bones[j]]
                result <- result + Vector3.Transform(p, matrix) * v.Weights[j]

            positions[i] <- result

        positions
