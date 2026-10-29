namespace Galatea.Avatar

open System
open System.Numerics

/// Borrowed until the owning evaluator runs again. Upload before the next evaluation.
type Pose =
    { Matrices: Matrix4x4 array
      MorphWeights: float32 array }

module Animator =
    /// One render worker owns this evaluator and its reusable scratch arrays.
    type Evaluator(model: Model, ?motion: SecondaryMotion.Profile) =
        let boneIndex name =
            model.Bones
            |> Array.tryFindIndex (fun b -> b.Name = name)
            |> Option.defaultValue -1

        let morphIndex name =
            model.Morphs
            |> Array.tryFindIndex (fun m -> m.Name = name)
            |> Option.defaultValue -1

        let leftArm = boneIndex "左腕"
        let rightArm = boneIndex "右腕"
        let leftElbow = boneIndex "左ひじ"
        let rightElbow = boneIndex "右ひじ"
        let rightWrist = boneIndex "右手首"
        let upperBody = boneIndex "上半身"
        let neck = boneIndex "首"
        let head = boneIndex "頭"
        let eyes = boneIndex "両目"
        let blinkMorph = morphIndex "まばたき"
        let smileMorph = morphIndex "笑い"
        let grinMorph = morphIndex "にこり"
        let surpriseMorph = morphIndex "びっくり"
        let mouthOMorph = morphIndex "お"
        let troubledMorph = morphIndex "困る"
        let calmMorph = morphIndex "なごみ"
        let shyMouthMorph = morphIndex "ω"
        let mouthAMorph = morphIndex "あ"
        let mouthIMorph = morphIndex "い"

        let rotations = Array.create model.Bones.Length Quaternion.Identity
        let world = Array.create model.Bones.Length Matrix4x4.Identity
        let skin = Array.create model.Bones.Length Matrix4x4.Identity
        let weights = Array.zeroCreate<float32> model.Morphs.Length

        let result =
            { Matrices = skin
              MorphWeights = weights }

        let order =
            let visited = Array.zeroCreate<byte> model.Bones.Length
            let indices = ResizeArray<int>()

            let rec visit i =
                if i < 0 || i >= model.Bones.Length || visited[i] = 1uy then
                    invalidArg "model" "Invalid bone hierarchy."

                if visited[i] = 0uy then
                    visited[i] <- 1uy

                    if model.Bones[i].Parent <> -1 then
                        visit model.Bones[i].Parent

                    visited[i] <- 2uy
                    indices.Add i

            for i in 0 .. model.Bones.Length - 1 do
                visit i

            indices.ToArray()

        let offsets =
            model.Bones
            |> Array.map (fun b ->
                b.Position
                - (if b.Parent < 0 then
                       Vector3.Zero
                   else
                       model.Bones[b.Parent].Position))

        let inverseBind =
            model.Bones |> Array.map (fun b -> Matrix4x4.CreateTranslation(-b.Position))

        let primary (state: SceneState) =
            let t = state.Time
            let elapsed = float32 (t - state.ActionStart)
            let oscillate frequency phase = float32 (sin (t * frequency + phase))

            let envelope duration =
                Math.Clamp(elapsed / 0.35f, 0.f, 1.f)
                * Math.Clamp((duration - elapsed) / 0.5f, 0.f, 1.f)

            let wave = if state.Action = Action.Wave then envelope 3.8f else 0.f
            let nod = if state.Action = Action.Nod then envelope 2.5f else 0.f
            let dance = if state.Action = Action.Dance then 1.f else 0.f
            Array.Fill(rotations, Quaternion.Identity)
            Array.Clear weights

            let bone i x y z =
                if i >= 0 then
                    rotations[i] <- Quaternion.CreateFromYawPitchRoll(y, x, z)
            // The authored A-pose becomes a relaxed stance. Only articulated bones move.
            bone leftArm (0.03f * oscillate 0.8 0.) 0.f (-0.78f + 0.18f * dance * oscillate 2.8 0.)
            bone rightArm (-0.18f * wave) (-0.1f * wave) (0.78f - 1.05f * wave - 0.35f * dance * oscillate 2.8 0.)
            bone leftElbow -0.08f 0.f -0.08f
            bone rightElbow (-0.08f - 0.2f * wave) 0.f (0.08f - 1.55f * wave)
            bone rightWrist 0.f (0.35f * wave * sin (elapsed * 8.f)) (0.2f * wave * sin (elapsed * 8.f))

            bone
                upperBody
                (0.012f * oscillate 1.8 0.)
                (0.12f * dance * oscillate 2.8 0.)
                (0.06f * dance * oscillate 2.8 0.)

            bone
                neck
                (0.012f * oscillate 0.9 0. + 0.12f * nod * sin (elapsed * 7.f)
                 - state.Gaze.Y * 0.1f)
                (state.Gaze.X * 0.14f)
                0.f

            bone head 0.f (state.Gaze.X * 0.08f) (0.035f * wave)
            bone eyes (-state.Gaze.Y * 0.09f) (state.Gaze.X * 0.1f) 0.f

            for i in 0 .. model.Bones.Length - 1 do
                let b = model.Bones[i]

                if b.RotationSource >= 0 && b.RotationSource < rotations.Length then
                    rotations[i] <-
                        rotations[i]
                        * Quaternion.Slerp(Quaternion.Identity, rotations[b.RotationSource], b.RotationWeight)

            for i in order do
                let local =
                    Matrix4x4.CreateFromQuaternion(rotations[i])
                    * Matrix4x4.CreateTranslation(offsets[i])

                let parent = model.Bones[i].Parent
                world[i] <- if parent < 0 then local else local * world[parent]
                skin[i] <- inverseBind[i] * world[i]

            let morph i weight =
                if i >= 0 && weight > 0.f then
                    weights[i] <- weights[i] + weight

            let blinkPhase = float32 (t % 4.7)

            let blink =
                if blinkPhase > 4.42f then
                    max 0.f (1.f - abs (blinkPhase - 4.56f) / 0.14f)
                else
                    0.f

            morph blinkMorph blink

            let speaking = t < state.SpeakingUntil

            match state.Expression with
            | Expression.Neutral -> ()
            | Expression.Happy ->
                morph smileMorph (0.65f * (1.f - blink))
                morph grinMorph 0.75f
            | Expression.Surprise ->
                morph surpriseMorph (0.8f * (1.f - blink))

                if not speaking then
                    morph mouthOMorph 0.45f
            | Expression.Shy ->
                morph troubledMorph 0.5f
                morph calmMorph (0.3f * (1.f - blink))

                if not speaking then
                    morph shyMouthMorph 0.2f

            if speaking then
                morph mouthAMorph (0.1f + 0.42f * abs (oscillate 13. 0.))
                morph mouthIMorph (0.15f * abs (oscillate 8. 0.))

            result

        let secondary =
            motion
            |> Option.map (fun profile -> SecondaryMotion.Solver(model, profile, order))

        member _.Reset() =
            secondary |> Option.iter (fun solver -> solver.Reset())

        member _.Evaluate(state: SceneState) =
            match secondary with
            | None -> primary state
            | Some solver ->
                solver.Evaluate(state, fun input -> (primary input).Matrices)
                result
