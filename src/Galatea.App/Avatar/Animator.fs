namespace Galatea.Avatar

open System
open System.Numerics

/// Borrowed until the owning evaluator runs again. Upload before the next evaluation.
type Pose =
    { Matrices: Matrix4x4 array
      MorphWeights: float32 array }

module Animator =
    let private clampEuler (lo: Vector3) (hi: Vector3) (q: Quaternion) =
        // Extract XYZ Euler angles, clamp per axis, and reconstruct quaternion.
        let sinP = Math.Clamp(2.f * (q.W * q.X - q.Y * q.Z), -1.f, 1.f)
        let pitch = asin sinP
        let cosP = cos pitch

        let yaw, roll =
            if abs cosP > 1e-4f then
                atan2 (2.f * (q.W * q.Y + q.Z * q.X)) (1.f - 2.f * (q.X * q.X + q.Y * q.Y)),
                atan2 (2.f * (q.W * q.Z + q.X * q.Y)) (1.f - 2.f * (q.X * q.X + q.Z * q.Z))
            else
                atan2 (-2.f * (q.W * q.Y - q.Z * q.X)) (1.f - 2.f * (q.Y * q.Y + q.Z * q.Z)), 0.f

        let cx = Math.Clamp(pitch, lo.X, hi.X)
        let cy = Math.Clamp(yaw, lo.Y, hi.Y)
        let cz = Math.Clamp(roll, lo.Z, hi.Z)
        Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(cy, cx, cz))

    /// Scale a unit rotation by an arbitrary signed weight (supports |weight| > 1 for PMX twist/counter-link rigs).
    let private scaleRotation (q: Quaternion) (weight: float32) =
        let q = if q.W < 0.f then Quaternion(-q.X, -q.Y, -q.Z, -q.W) else q
        let vecLen = sqrt (q.X * q.X + q.Y * q.Y + q.Z * q.Z)

        if vecLen < 1e-6f || abs weight < 1e-6f then
            Quaternion.Identity
        else
            let halfAngle = atan2 vecLen (max 0.f q.W) * weight
            let axis = Vector3(q.X, q.Y, q.Z) / vecLen
            Quaternion.Normalize(Quaternion(axis * sin halfAngle, cos halfAngle))

    /// One render worker owns this evaluator and its reusable scratch arrays.
    type Evaluator(model: Model, ?motion: SecondaryMotion.Profile, ?vmd: Vmd.Clip) =
        let boneIndex name =
            model.Bones
            |> Array.tryFindIndex (fun b -> b.Name = name)
            |> Option.defaultValue -1

        let morphIndex name =
            model.Morphs
            |> Array.tryFindIndex (fun m -> m.Name = name)
            |> Option.defaultValue -1

        let leftShoulder = boneIndex "左肩"
        let rightShoulder = boneIndex "右肩"
        let leftArm = boneIndex "左腕"
        let rightArm = boneIndex "右腕"
        let leftElbow = boneIndex "左ひじ"
        let rightElbow = boneIndex "右ひじ"
        let rightWrist = boneIndex "右手首"
        let lowerBody = boneIndex "下半身"
        let upperBody = boneIndex "上半身"
        let upperBody2 = boneIndex "上半身2"
        let neck = boneIndex "首"
        let head = boneIndex "頭"
        let eyes = boneIndex "両目"
        let blinkMorph = morphIndex "まばたき"
        let smileMorph = morphIndex "笑い"
        let grinMorph = morphIndex "にこり"
        let happyMouthMorph = morphIndex "わらい口"
        let surpriseMorph = morphIndex "びっくり"
        let mouthOMorph = morphIndex "お"
        let troubledMorph = morphIndex "困る"
        let calmMorph = morphIndex "なごみ"
        let blushMorph = morphIndex "照れ"
        let shyMouthMorph = morphIndex "ω"
        let mouthAMorph = morphIndex "あ"
        let mouthIMorph = morphIndex "い"
        let mouthUMorph = morphIndex "う"
        let mouthEMorph = morphIndex "え"

        let rotations = Array.create model.Bones.Length Quaternion.Identity
        let translations = Array.zeroCreate<Vector3> model.Bones.Length
        let locals = Array.create model.Bones.Length Matrix4x4.Identity
        let world = Array.create model.Bones.Length Matrix4x4.Identity
        let skin = Array.create model.Bones.Length Matrix4x4.Identity
        let weights = Array.zeroCreate<float32> model.Morphs.Length
        let scratchWeights = Array.zeroCreate<float32> model.Morphs.Length
        let mutable lastVmdLoop = -1

        let hasGroupMorphs =
            model.Morphs |> Array.exists (fun m -> m.GroupOffsets.Length > 0)

        let hasBoneMorphs = model.Morphs |> Array.exists (fun m -> m.BoneOffsets.Length > 0)

        let hasGrantsOrIk =
            model.Bones
            |> Array.exists (fun b ->
                b.Ik.IsSome
                || (b.RotationSource >= 0 && b.RotationWeight <> 0.f)
                || (b.TranslationSource >= 0 && b.TranslationWeight <> 0.f))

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

        // PMX 2.0 deformation order: (AfterPhysics, DeformLayer, topological order) so grants after IK read solved IK rotations.
        let topoRank = Array.zeroCreate<int> model.Bones.Length
        do order |> Array.iteri (fun rank boneIdx -> topoRank[boneIdx] <- rank)

        let deformOrder =
            [| 0 .. model.Bones.Length - 1 |]
            |> Array.sortBy (fun i ->
                let b = model.Bones[i]
                (if b.AfterPhysics then 1 else 0), b.DeformLayer, topoRank[i])

        // Minimal topological slices per IK bone: chainSlice updates only links..target inside CCD loops;
        // subtreeSlice syncs downstream child bones once after CCD converges.
        let ikSlices =
            Array.init model.Bones.Length (fun i ->
                match model.Bones[i].Ik with
                | None -> [||], [||]
                | Some chain when chain.Target < 0 || chain.Target >= model.Bones.Length -> [||], [||]
                | Some chain ->
                    let inChain = System.Collections.Generic.HashSet<int>()
                    inChain.Add chain.Target |> ignore

                    for link in chain.Links do
                        if link.Bone >= 0 && link.Bone < model.Bones.Length then
                            inChain.Add link.Bone |> ignore

                    let minRank = inChain |> Seq.map (fun b -> topoRank[b]) |> Seq.min

                    for seed in Seq.toArray inChain do
                        let mutable p = model.Bones[seed].Parent

                        while p >= 0 && p < model.Bones.Length && topoRank[p] >= minRank do
                            inChain.Add p |> ignore
                            p <- model.Bones[p].Parent

                    let chainSlice = order |> Array.filter inChain.Contains
                    let inSubtree = System.Collections.Generic.HashSet<int>(inChain)

                    for b in order do
                        let p = model.Bones[b].Parent

                        if p >= 0 && inSubtree.Contains p then
                            inSubtree.Add b |> ignore

                    let postSlice =
                        order
                        |> Array.filter (fun b -> inSubtree.Contains b && not (inChain.Contains b))

                    chainSlice, postSlice)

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

        let expandGroupMorphs () =
            if hasGroupMorphs then
                Array.Copy(weights, scratchWeights, weights.Length)
                let mutable pass = 0
                let mutable anyPropagated = true

                while pass < 6 && anyPropagated do
                    anyPropagated <- false

                    for m in 0 .. model.Morphs.Length - 1 do
                        let w = scratchWeights[m]

                        if w <> 0.f && model.Morphs[m].GroupOffsets.Length > 0 then
                            scratchWeights[m] <- 0.f

                            for target, factor in model.Morphs[m].GroupOffsets do
                                if target >= 0 && target < weights.Length && target <> m then
                                    let prev = weights[target]
                                    let next = Math.Clamp(prev + w * factor, 0.f, 2.f)
                                    weights[target] <- next
                                    let applied = next - prev

                                    if applied <> 0.f && model.Morphs[target].GroupOffsets.Length > 0 then
                                        scratchWeights[target] <- scratchWeights[target] + applied
                                        anyPropagated <- true

                    pass <- pass + 1

        let updateWorldFk i =
            let local =
                Matrix4x4.CreateFromQuaternion(rotations[i])
                * Matrix4x4.CreateTranslation(offsets[i] + translations[i])

            locals[i] <- local
            let parent = model.Bones[i].Parent
            world[i] <- if parent < 0 then local else local * world[parent]

        let updateSliceFk (slice: int array) =
            for idx = 0 to slice.Length - 1 do
                updateWorldFk slice[idx]

        let updateForwardKinematics () =
            for idx = 0 to order.Length - 1 do
                updateWorldFk order[idx]

        let updateSkinMatrices () =
            for i = 0 to skin.Length - 1 do
                skin[i] <- inverseBind[i] * world[i]

        let limitAxisAngles (link: IkLink) angle =
            let midpoint = link.MinimumAngle + link.MaximumAngle

            let axes =
                if midpoint = Vector3.Zero then
                    link.MaximumAngle
                else
                    midpoint

            if abs axes.X >= abs axes.Y && abs axes.X >= abs axes.Z then
                Vector3(MathF.CopySign(angle, axes.X), 0.f, 0.f)
            elif abs axes.Y >= abs axes.Z then
                Vector3(0.f, MathF.CopySign(angle, axes.Y), 0.f)
            else
                Vector3(0.f, 0.f, MathF.CopySign(angle, axes.Z))

        let solveSingleIk ikBone (chain: IkChain) =
            if chain.Target >= 0 && chain.Target < model.Bones.Length then
                let chainSlice, postSlice = ikSlices[ikBone]
                let goal = world[ikBone].Translation
                let initialEffector = world[chain.Target].Translation

                if chainSlice.Length > 0 && Vector3.DistanceSquared(goal, initialEffector) > 1e-7f then
                    let mutable preBent = false
                    // Analytical law-of-cosines pre-bend for 2-link limbs (standard PMX leg/arm IK) eliminates collinear slow convergence.
                    if chain.Links.Length = 2 && chain.Links[0].HasLimits then
                        let knee = chain.Links[0]
                        let hip = chain.Links[1]

                        if
                            knee.Bone >= 0
                            && knee.Bone < model.Bones.Length
                            && hip.Bone >= 0
                            && hip.Bone < model.Bones.Length
                        then
                            let a = (world[knee.Bone].Translation - world[hip.Bone].Translation).Length()
                            let b = (initialEffector - world[knee.Bone].Translation).Length()
                            let c = (goal - world[hip.Bone].Translation).Length()

                            if a > 1e-4f && b > 1e-4f then
                                let cosBeta = Math.Clamp((c * c - a * a - b * b) / (2.f * a * b), -1.f, 1.f)
                                let beta = acos cosBeta
                                let axisAngles = limitAxisAngles knee beta

                                rotations[knee.Bone] <-
                                    clampEuler
                                        knee.MinimumAngle
                                        knee.MaximumAngle
                                        (Quaternion.CreateFromYawPitchRoll(axisAngles.Y, axisAngles.X, axisAngles.Z))

                                updateSliceFk chainSlice
                                preBent <- true

                    let mutable iter = 1
                    let mutable converged = false

                    while iter <= chain.LoopCount && not converged do
                        if Vector3.DistanceSquared(world[chain.Target].Translation, goal) <= 1e-7f then
                            converged <- true
                        else
                            for linkIdx in 0 .. chain.Links.Length - 1 do
                                let link = chain.Links[linkIdx]

                                if
                                    not (preBent && iter <= 3 && linkIdx = 0)
                                    && link.Bone >= 0
                                    && link.Bone < model.Bones.Length
                                then
                                    let effector = world[chain.Target].Translation
                                    let jointPos = world[link.Bone].Translation
                                    let toEffector = effector - jointPos
                                    let toGoal = goal - jointPos
                                    let lenE = toEffector.Length()
                                    let lenG = toGoal.Length()

                                    if lenE > 1e-5f && lenG > 1e-5f then
                                        let dirE = toEffector / lenE
                                        let dirG = toGoal / lenG
                                        let cosAngle = Math.Clamp(Vector3.Dot(dirE, dirG), -1.f, 1.f)

                                        if cosAngle < 0.99995f then
                                            let angle = min chain.LimitAngle (acos cosAngle)
                                            let worldAxis = Vector3.Cross(dirE, dirG)

                                            if worldAxis.LengthSquared() > 1e-10f then
                                                let parentRot =
                                                    let p = model.Bones[link.Bone].Parent

                                                    if p < 0 then
                                                        Quaternion.Identity
                                                    else
                                                        Quaternion.Normalize(
                                                            Quaternion.CreateFromRotationMatrix world[p]
                                                        )

                                                let localAxis =
                                                    Vector3.Normalize(
                                                        Vector3.Transform(
                                                            Vector3.Normalize worldAxis,
                                                            Quaternion.Conjugate parentRot
                                                        )
                                                    )

                                                let delta = Quaternion.CreateFromAxisAngle(localAxis, angle)
                                                let mutable nextRot = Quaternion.Normalize(delta * rotations[link.Bone])

                                                if link.HasLimits then
                                                    nextRot <- clampEuler link.MinimumAngle link.MaximumAngle nextRot

                                                rotations[link.Bone] <- nextRot
                                                updateSliceFk chainSlice
                                        elif link.HasLimits && lenE - lenG > 1e-3f && not (preBent && linkIdx = 0) then
                                            // A smaller seed can leave the parent inside the CCD alignment threshold.
                                            let step = limitAxisAngles link (min chain.LimitAngle 0.04f)
                                            let nudge = Quaternion.CreateFromYawPitchRoll(step.Y, step.X, step.Z)

                                            rotations[link.Bone] <-
                                                clampEuler
                                                    link.MinimumAngle
                                                    link.MaximumAngle
                                                    (Quaternion.Normalize(nudge * rotations[link.Bone]))

                                            updateSliceFk chainSlice

                            iter <- iter + 1

                    updateSliceFk postSlice

        let secondary =
            motion
            |> Option.map (fun profile -> SecondaryMotion.Solver(model, profile, order))

        let needsPrimarySkin =
            match secondary with
            | Some solver when solver.HasSprings -> false
            | _ -> true

        let vmdDrivesBones =
            match vmd with
            | Some clip -> clip.BoneTracks.Length > 0
            | None -> false

        let vmdMorphSet =
            match vmd with
            | Some clip -> clip.MorphTracks |> Array.map _.Morph |> set
            | None -> Set.empty

        let evaluatePrimary (state: SceneState) =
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
            Array.Clear translations
            Array.Clear weights

            let bone i x y z =
                if i >= 0 then
                    rotations[i] <- Quaternion.CreateFromYawPitchRoll(y, x, z)

            if not vmdDrivesBones then
                // Multi-harmonic natural breathing and subtle weight shift on articulated torso/head bones.
                let breath = 0.68f * oscillate 1.65 0. + 0.32f * oscillate 3.3 -0.55
                let sway = oscillate 0.72 0.4
                let microGazeX = 0.009f * oscillate 1.37 0.2 + 0.005f * oscillate 3.11 1.1
                let microGazeY = 0.007f * oscillate 1.13 0.8 + 0.004f * oscillate 2.73 2.0

                bone leftShoulder 0.f 0.f (-0.012f * breath)
                bone rightShoulder 0.f 0.f (0.012f * breath)
                // The authored A-pose becomes a relaxed stance. Only articulated bones move.
                bone leftArm (0.03f * oscillate 0.8 0.) (0.015f * breath) (-0.78f + 0.18f * dance * oscillate 2.8 0.)

                bone
                    rightArm
                    (-0.12f * wave + 0.02f * oscillate 0.8 0.5)
                    (-0.18f * wave - 0.015f * breath)
                    (0.78f - 0.92f * wave - 0.35f * dance * oscillate 2.8 0.)

                bone leftElbow (-0.08f - 0.015f * breath) 0.f -0.08f
                bone rightElbow (-0.08f - 0.015f * breath - 0.32f * wave) (-0.22f * wave) (0.08f - 1.12f * wave)
                bone rightWrist 0.f (0.32f * wave * sin (elapsed * 8.f)) (0.18f * wave * sin (elapsed * 8.f))

                bone lowerBody 0.f (-0.008f * sway - 0.05f * dance * oscillate 2.8 0.) (-0.006f * sway)

                bone
                    upperBody
                    (0.014f * breath)
                    (0.010f * sway + 0.12f * dance * oscillate 2.8 0.)
                    (0.008f * sway + 0.06f * dance * oscillate 2.8 0.)

                bone
                    upperBody2
                    (0.010f * breath)
                    (0.04f * dance * oscillate 2.8 0.3)
                    (0.006f * sway + 0.03f * dance * oscillate 2.8 0.3)

                bone
                    neck
                    (0.010f * oscillate 0.9 0. + 0.12f * nod * sin (elapsed * 7.f)
                     - state.Gaze.Y * 0.1f)
                    (state.Gaze.X * 0.14f + 0.006f * sway)
                    (-0.006f * sway)

                bone head (-0.006f * breath) (state.Gaze.X * 0.08f) (0.035f * wave + 0.010f * sway)

                bone eyes (-(state.Gaze.Y + microGazeY) * 0.09f) ((state.Gaze.X + microGazeX) * 0.1f) 0.f

            match vmd with
            | Some clip -> Vmd.evaluate clip t rotations translations weights
            | None -> ()

            let morph i weight =
                if i >= 0 && weight > 0.f && not (vmdMorphSet.Contains i) then
                    weights[i] <- weights[i] + weight

            // Asymmetric fast-close / smooth-open blink peaking at t % 4.7 = 4.56, with occasional double-blink.
            let cycle = int (floor (max 0. t / 4.7))
            let blinkPhase = float32 (t % 4.7)

            let primaryBlink =
                if blinkPhase > 4.46f && blinkPhase <= 4.56f then
                    let u = (blinkPhase - 4.46f) / 0.10f
                    u * u * (3.f - 2.f * u)
                elif blinkPhase > 4.56f && blinkPhase < 4.70f then
                    let u = 1.f - (blinkPhase - 4.56f) / 0.14f
                    max 0.f (u * u * (3.f - 2.f * u))
                else
                    0.f

            let doubleBlink =
                if cycle > 0 && cycle % 4 = 3 && blinkPhase > 0.12f && blinkPhase < 0.34f then
                    let u = 1.f - abs (blinkPhase - 0.22f) / 0.11f
                    max 0.f (u * u * (3.f - 2.f * u))
                else
                    0.f

            let blink =
                if state.Expression = Expression.Happy && smileMorph >= 0 then
                    0.f
                else
                    max primaryBlink doubleBlink

            morph blinkMorph blink

            let speaking = t < state.SpeakingUntil

            match state.Expression with
            | Expression.Neutral -> ()
            | Expression.Happy ->
                morph smileMorph 1.0f
                morph grinMorph 0.75f

                if not speaking then
                    morph happyMouthMorph 0.35f
            | Expression.Surprise ->
                morph surpriseMorph (0.8f * (1.f - blink))

                if not speaking then
                    morph mouthOMorph 0.45f
            | Expression.Shy ->
                morph troubledMorph 0.5f
                morph calmMorph (0.3f * (1.f - blink))
                morph blushMorph 0.75f

                if not speaking then
                    morph shyMouthMorph 0.2f

            if speaking then
                let envA = max 0.f (oscillate 11.7 0.0)
                let envI = max 0.f (oscillate 7.9 1.3)
                let envU = max 0.f (oscillate 5.3 2.4)
                let envE = max 0.f (oscillate 9.1 0.7)
                morph mouthAMorph (0.08f + 0.40f * envA)
                morph mouthIMorph (0.18f * envI)
                morph mouthUMorph (0.14f * envU)
                morph mouthEMorph (0.12f * envE)

            expandGroupMorphs ()

            if hasBoneMorphs then
                for m in 0 .. model.Morphs.Length - 1 do
                    let w = weights[m]

                    if w > 0.f && model.Morphs[m].BoneOffsets.Length > 0 then
                        for bo in model.Morphs[m].BoneOffsets do
                            translations[bo.Bone] <- translations[bo.Bone] + bo.Translation * w

                            let scaledRot = scaleRotation bo.Rotation w
                            rotations[bo.Bone] <- Quaternion.Normalize(rotations[bo.Bone] * scaledRot)

            updateForwardKinematics ()

            if hasGrantsOrIk then
                for idx = 0 to deformOrder.Length - 1 do
                    let i = deformOrder[idx]
                    let b = model.Bones[i]

                    if
                        b.RotationSource >= 0
                        && b.RotationSource < rotations.Length
                        && b.RotationWeight <> 0.f
                    then
                        let grantRot = scaleRotation rotations[b.RotationSource] b.RotationWeight
                        rotations[i] <- Quaternion.Normalize(rotations[i] * grantRot)

                    if
                        b.TranslationSource >= 0
                        && b.TranslationSource < translations.Length
                        && b.TranslationWeight <> 0.f
                    then
                        translations[i] <- translations[i] + translations[b.TranslationSource] * b.TranslationWeight

                    updateWorldFk i

                    match b.Ik with
                    | Some chain -> solveSingleIk i chain
                    | None -> ()

                updateForwardKinematics ()

            if needsPrimarySkin then
                updateSkinMatrices ()

            struct (locals, world, skin)

        member _.Reset() =
            secondary |> Option.iter (fun solver -> solver.Reset())

        member _.Evaluate(state: SceneState) =
            match secondary with
            | Some solver when solver.HasSprings ->
                match vmd with
                | Some clip when clip.MaxFrame > 0 ->
                    let duration = float clip.MaxFrame / 30.
                    let cycle = int (Math.Floor(max 0. state.Time / duration))

                    if lastVmdLoop >= 0 && cycle <> lastVmdLoop then
                        solver.Reset()

                    lastVmdLoop <- cycle
                | _ -> ()

                solver.Evaluate(state, evaluatePrimary)
                result
            | _ ->
                evaluatePrimary state |> ignore
                result
