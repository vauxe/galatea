namespace Galatea.Avatar

open System
open System.Collections.Generic
open System.Numerics

/// Borrowed until the owning evaluator runs again. Upload before the next evaluation.
[<NoComparison>]
type Pose =
    {
        Matrices: Matrix4x4 array
        mutable HeadTransform: Matrix4x4
        MorphWeights: float32 array
    }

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

    let private fromTo (a: Vector3) (b: Vector3) =
        let cross = Vector3.Cross(a, b)
        let dot = Vector3.Dot(a, b)

        if cross.LengthSquared() > 1e-14f then
            Quaternion.CreateFromAxisAngle(Vector3.Normalize cross, atan2 (cross.Length()) dot)
        elif dot < 0.f then
            let other = if abs a.X < 0.9f then Vector3.UnitX else Vector3.UnitY
            Quaternion(Vector3.Normalize(Vector3.Cross(a, other)), 0.f)
        else
            Quaternion.Identity

    /// One render worker owns this evaluator and its reusable scratch arrays.
    type Evaluator internal (rig: RuntimeRig, ?motion: SecondaryMotion.Source, ?vmd: Vmd.Clip) =
        let bones = rig.Bones
        let morphs = rig.Morphs

        let h = rig.Bindings.Humanoid
        let e = rig.Bindings.Expressions
        let chest = if h.UpperChest >= 0 then h.UpperChest else h.Chest

        // Project onto the torso plane so forward reach does not flatten the measured rest angle.
        let armRoll side upper lower =
            if upper < 0 || lower < 0 then
                0.f
            else
                let direction a b fallback =
                    if a < 0 || b < 0 then
                        fallback
                    else
                        let v = bones[b].Position - bones[a].Position

                        if v.LengthSquared() < 1e-8f then
                            fallback
                        else
                            Vector3.Normalize v

                let up = direction h.Hips h.Neck Vector3.UnitY
                let lateral = direction h.RightUpperArm h.LeftUpperArm Vector3.UnitX
                let across = lateral - up * Vector3.Dot(lateral, up)
                let arm = bones[lower].Position - bones[upper].Position
                let outward = side * Vector3.Dot(arm, across) / max 1e-6f (across.Length())
                let angle = atan2 (-Vector3.Dot(arm, up)) outward
                let degree = MathF.PI / 180.f

                if outward > 1e-5f && abs angle < 20.f * degree then
                    side * (angle - 38.f * degree)
                else
                    0.f

        let leftRoll = armRoll 1.f h.LeftUpperArm h.LeftLowerArm
        let rightRoll = armRoll -1.f h.RightUpperArm h.RightLowerArm
        let defaults = morphs |> Array.map _.DefaultWeight

        let rotations = Array.create bones.Length Quaternion.Identity
        let translations = Array.zeroCreate<Vector3> bones.Length
        let locals = Array.create bones.Length Matrix4x4.Identity
        let world = Array.create bones.Length Matrix4x4.Identity
        let steps = rig.Bindings.Constraints
        let constrained = steps.Length > 0

        let localRotations =
            Array.zeroCreate<Quaternion>(if constrained then bones.Length else 0)

        let worldRotations = Array.zeroCreate<Quaternion> localRotations.Length

        let skin =
            Array.create (BindLayout.count bones.Length rig.BindLayout) Matrix4x4.Identity

        let weights = Array.zeroCreate<float32> morphs.Length
        let scratchWeights = Array.zeroCreate<float32> morphs.Length
        let mutable lastVmdLoop = -1
        let mutable dampingTime: float option = None
        let mutable smoothedGaze = Vector2.Zero
        let expressionWeights = Array.zeroCreate<float32> morphs.Length
        let expressionTargets = Array.zeroCreate<float32> morphs.Length

        let hasGroupMorphs = morphs |> Array.exists (fun m -> (Morph.groups m).Length > 0)

        let hasBoneMorphs = morphs |> Array.exists (fun m -> (Morph.bones m).Length > 0)

        let hasGrantsOrIk =
            bones
            |> Array.exists (fun b ->
                b.Ik.IsSome
                || (b.RotationSource >= 0 && b.RotationWeight <> 0.f)
                || (b.TranslationSource >= 0 && b.TranslationWeight <> 0.f))

        let result =
            {
                Matrices = skin
                HeadTransform = Matrix4x4.Identity
                MorphWeights = weights
            }

        let order =
            let visited = Array.zeroCreate<byte> bones.Length
            let indices = ResizeArray<int>()

            let pending = Stack<int>()

            for i = 0 to bones.Length - 1 do
                let mutable bone = i

                while bone <> -1 do
                    if bone < 0 || bone >= bones.Length || visited[bone] = 1uy then
                        invalidArg "model" "Invalid bone hierarchy."

                    if visited[bone] = 2uy then
                        bone <- -1
                    else
                        pending.Push bone
                        visited[bone] <- 1uy
                        bone <- bones[bone].Parent

                while pending.Count > 0 do
                    let parentFirst = pending.Pop()
                    visited[parentFirst] <- 2uy
                    indices.Add parentFirst

            indices.ToArray()

        // PMX 2.0 deformation order: (AfterPhysics, DeformLayer, topological order) so grants after IK read solved IK rotations.
        let topoRank = Array.zeroCreate<int> bones.Length
        do order |> Array.iteri (fun rank boneIdx -> topoRank[boneIdx] <- rank)

        let deformOrder =
            [| 0 .. bones.Length - 1 |]
            |> Array.sortBy (fun i ->
                let b = bones[i]
                (if b.AfterPhysics then 1 else 0), b.DeformLayer, topoRank[i])

        // Minimal topological slices per IK bone: chainSlice updates only links..target inside CCD loops;
        // subtreeSlice syncs downstream child bones once after CCD converges.
        let ikSlices =
            Array.init bones.Length (fun i ->
                match bones[i].Ik with
                | None -> [||], [||]
                | Some chain when chain.Target < 0 || chain.Target >= bones.Length -> [||], [||]
                | Some chain ->
                    let inChain = System.Collections.Generic.HashSet<int>()
                    inChain.Add chain.Target |> ignore

                    for link in chain.Links do
                        if link.Bone >= 0 && link.Bone < bones.Length then
                            inChain.Add link.Bone |> ignore

                    let minRank = inChain |> Seq.map (fun b -> topoRank[b]) |> Seq.min

                    for seed in Seq.toArray inChain do
                        let mutable p = bones[seed].Parent

                        while p >= 0 && p < bones.Length && topoRank[p] >= minRank do
                            inChain.Add p |> ignore
                            p <- bones[p].Parent

                    let chainSlice = order |> Array.filter inChain.Contains
                    let inSubtree = System.Collections.Generic.HashSet<int>(inChain)

                    for b in order do
                        let p = bones[b].Parent

                        if p >= 0 && inSubtree.Contains p then
                            inSubtree.Add b |> ignore

                    let postSlice =
                        order
                        |> Array.filter (fun b -> inSubtree.Contains b && not (inChain.Contains b))

                    chainSlice, postSlice)

        let offsets =
            bones
            |> Array.map (fun b ->
                b.Position
                - (if b.Parent < 0 then
                       Vector3.Zero
                   else
                       bones[b.Parent].Position))

        let applyExpressionRules () =
            let rules = rig.Bindings.ExpressionRules
            let mutable blink = 1.f
            let mutable look = 1.f
            let mutable mouth = 1.f

            let isBlink i =
                i = e.Blink || i = e.BlinkLeft || i = e.BlinkRight

            let isLook i =
                i = e.LookUp || i = e.LookDown || i = e.LookLeft || i = e.LookRight

            let isMouth i =
                i = e.MouthA || i = e.MouthI || i = e.MouthU || i = e.MouthE || i = e.MouthO

            let attenuate factor w mode =
                match mode with
                | ExpressionOverride.None -> factor
                | ExpressionOverride.Block -> 0.f
                | ExpressionOverride.Blend -> max 0.f (factor - w)

            for rule in rules do
                let i = rule.MorphIndex

                let w =
                    if rule.IsBinary then
                        if weights[i] > 0.5f then 1.f else 0.f
                    else
                        Math.Clamp(weights[i], 0.f, 1.f)

                weights[i] <- w

                if w > 0.f then
                    if not (isBlink i) then
                        blink <- attenuate blink w rule.OverrideBlink

                    if not (isLook i) then
                        look <- attenuate look w rule.OverrideLookAt

                    if not (isMouth i) then
                        mouth <- attenuate mouth w rule.OverrideMouth

            for rule in rules do
                let i = rule.MorphIndex

                let factor =
                    if isBlink i then blink
                    elif isLook i then look
                    elif isMouth i then mouth
                    else 1.f

                if factor < 1.f then
                    weights[i] <- if rule.IsBinary then 0.f else weights[i] * factor

            look

        let expandGroupMorphs () =
            if hasGroupMorphs then
                Array.Copy(weights, scratchWeights, weights.Length)
                let mutable pass = 0
                let mutable anyPropagated = true

                while pass < 6 && anyPropagated do
                    anyPropagated <- false

                    for m in 0 .. morphs.Length - 1 do
                        let w = scratchWeights[m]

                        if w <> 0.f && (Morph.groups morphs[m]).Length > 0 then
                            scratchWeights[m] <- 0.f

                            for struct (target, factor) in (Morph.groups morphs[m]) do
                                if target >= 0 && target < weights.Length && target <> m then
                                    let prev = weights[target]
                                    let next = Math.Clamp(prev + w * factor, 0.f, 2.f)
                                    weights[target] <- next
                                    let applied = next - prev

                                    if applied <> 0.f && (Morph.groups morphs[target]).Length > 0 then
                                        scratchWeights[target] <- scratchWeights[target] + applied
                                        anyPropagated <- true

                    pass <- pass + 1

        let updateWorldFk i =
            let parent = bones[i].Parent

            let local =
                match rig.BindLayout with
                | BindLayout.TranslationOnly ->
                    if constrained then
                        localRotations[i] <- rotations[i]

                    Matrix4x4.CreateFromQuaternion(rotations[i])
                    * Matrix4x4.CreateTranslation(offsets[i] + translations[i])
                | BindLayout.Affine bind ->
                    if rotations[i] = Quaternion.Identity && translations[i] = Vector3.Zero then
                        if constrained then
                            localRotations[i] <- bind.LocalRotation[i]

                        bind.RestLocal[i]
                    else
                        // Hamilton products reverse row-matrix order. In rows this is L * P * delta * P^-1.
                        let p =
                            if parent < 0 then
                                Quaternion.Identity
                            else
                                bind.RestWorldRotation[parent]

                        let q =
                            Quaternion.Normalize(Quaternion.Conjugate(p) * rotations[i] * bind.RestWorldRotation[i])

                        if constrained then
                            localRotations[i] <- q

                        let translation =
                            if parent >= 0 && translations[i] <> Vector3.Zero then
                                Vector3.TransformNormal(translations[i], bind.InverseRestWorld[parent])
                            else
                                translations[i]

                        Matrix4x4.CreateScale(bind.LocalScale[i])
                        * Matrix4x4.CreateFromQuaternion(q)
                        * Matrix4x4.CreateTranslation(bind.LocalTranslation[i] + translation)

            locals[i] <- local
            world[i] <- if parent < 0 then local else local * world[parent]

        let restRotation i =
            match rig.BindLayout with
            | BindLayout.TranslationOnly -> Quaternion.Identity
            | BindLayout.Affine bind -> bind.LocalRotation[i]

        let parentRotation parent =
            if parent < 0 then
                Quaternion.Identity
            else
                worldRotations[parent]

        let applyConstraints () =
            for step in steps do
                match step with
                | ConstraintStep.UpdateWorld i ->
                    let p = bones[i].Parent
                    world[i] <- if p < 0 then locals[i] else locals[i] * world[p]
                    worldRotations[i] <- Quaternion.Normalize(parentRotation p * localRotations[i])
                | ConstraintStep.Apply c ->
                    let src, dst = c.Source, c.Destination
                    let rest = restRotation dst

                    let target =
                        match c.Kind with
                        | ConstraintKind.Rotation ->
                            rest * (Quaternion.Conjugate(restRotation src) * localRotations[src])
                        | ConstraintKind.Roll axis ->
                            // VRMC converts the local delta via parent space. Projecting
                            // its vector part removes swing. The axis sign cancels, and
                            // the source quaternion already contains the Z reflection.
                            let inParent = localRotations[src] * Quaternion.Conjugate(restRotation src)
                            let delta = Quaternion.Conjugate(rest) * inParent * rest
                            let projection = Vector3.Dot(axis, Vector3(delta.X, delta.Y, delta.Z))
                            let twist = Quaternion(axis * projection, delta.W)

                            if twist.LengthSquared() < 1e-12f then
                                rest
                            else
                                rest * Quaternion.Normalize twist
                        | ConstraintKind.Aim axis ->
                            let p = bones[dst].Parent
                            let parent = parentRotation p

                            let origin =
                                if p < 0 then
                                    locals[dst].Translation
                                else
                                    Vector3.Transform(locals[dst].Translation, world[p])

                            let toSource = world[src].Translation - origin

                            if toSource.LengthSquared() < 1e-12f then
                                rest
                            else
                                let posed = parent * rest
                                let aim = fromTo (Vector3.Transform(axis, posed)) (Vector3.Normalize toSource)
                                Quaternion.Conjugate(parent) * aim * posed

                    let q =
                        Quaternion.Normalize(Quaternion.Slerp(rest, Quaternion.Normalize target, c.Weight))

                    localRotations[dst] <- q
                    let rotation = Matrix4x4.CreateFromQuaternion q

                    let mutable local =
                        match rig.BindLayout with
                        | BindLayout.TranslationOnly -> rotation
                        | BindLayout.Affine bind -> Matrix4x4.CreateScale(bind.LocalScale[dst]) * rotation

                    local.Translation <- locals[dst].Translation
                    locals[dst] <- local

        let updateSliceFk (slice: int array) =
            for idx = 0 to slice.Length - 1 do
                updateWorldFk slice[idx]

        let updateForwardKinematics () =
            for idx = 0 to order.Length - 1 do
                updateWorldFk order[idx]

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
            if chain.Target >= 0 && chain.Target < bones.Length then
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
                            && knee.Bone < bones.Length
                            && hip.Bone >= 0
                            && hip.Bone < bones.Length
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
                                    && link.Bone < bones.Length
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
                                                    let p = bones[link.Bone].Parent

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

        let palette = Skinning.Palette rig

        let secondary =
            motion
            |> Option.map (fun source -> SecondaryMotion.Solver(rig, source, order, palette))

        let ranges = rig.Bindings.Ranges

        let mapped range input fallback =
            match range with
            | None -> fallback
            | Some r ->
                let fraction = Math.Clamp(input * (180.f / MathF.PI) / r.InputMaxValue, -1.f, 1.f)
                fraction * r.OutputScale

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

            let alpha =
                match dampingTime with
                | Some previous when t = previous -> 0.f
                | Some previous when t > previous && t - previous <= 0.5 -> 1.f - exp (-float32(t - previous) / 0.20f)
                | _ -> 1.f

            dampingTime <- Some t
            smoothedGaze <- Vector2.Lerp(smoothedGaze, state.Gaze, alpha)
            let state = { state with Gaze = smoothedGaze }
            let elapsed = float32 (t - state.ActionStart)
            let oscillate frequency phase = float32 (sin (t * frequency + phase))
            let speaking = t < state.SpeakingUntil

            let gesture = SceneState.actionWeight state
            let wave = if state.Action = Action.Wave then gesture else 0.f
            let nod = if state.Action = Action.Nod then gesture else 0.f
            let dance = if state.Action = Action.Dance then 1.f else 0.f
            let presenceElapsed = AvatarPresence.elapsed state
            let ease = SceneState.smoothStep
            let wakeEnd = float32 AvatarPresence.wakeSettlesAfter

            let sleep =
                if
                    vmdDrivesBones
                    || (state.Presence = AvatarPresence.Sleeping
                        && (speaking || wave + nod + dance > 0.f))
                then
                    0.f
                else
                    AvatarPresence.sleepWeight state

            let awake = 1.f - sleep
            let fatigue = Math.Clamp(state.Fatigue, 0.f, 1.f) * awake

            let wakeBurst =
                if
                    not vmdDrivesBones
                    && state.Presence = AvatarPresence.Awake
                    && state.PresenceFrom > 0.05f
                    && presenceElapsed < 1.35f
                then
                    state.PresenceFrom
                else
                    0.f

            let wakePulse start peak finish =
                wakeBurst
                * ease ((presenceElapsed - start) / (peak - start))
                * ease ((finish - presenceElapsed) / (finish - peak))

            Array.Fill(rotations, Quaternion.Identity)
            Array.Clear translations
            Array.Copy(defaults, weights, weights.Length)

            let bone i x y z =
                if i >= 0 then
                    rotations[i] <- Quaternion.CreateFromYawPitchRoll(y, x, z)

            if not vmdDrivesBones then
                let breath phase =
                    let rate = 1. / (1. + 0.15 * float fatigue)

                    (1.f + 0.35f * fatigue)
                    * (0.76f * oscillate (1.65 * rate) phase
                       + 0.24f * oscillate (3.3 * rate) (2. * phase - 0.55))

                let sleepBreath phase = oscillate 1.21 phase
                let sway = oscillate 0.48 0.4
                let sleepSway = oscillate 0.31 1.1
                let inhale = wakePulse 0.f 0.23f 0.45f
                let welcomeTilt = wakePulse 0.14f 0.52f wakeEnd
                let microGazeX = 0.009f * oscillate 1.37 0.2 + 0.005f * oscillate 3.11 1.1
                let microGazeY = 0.007f * oscillate 1.13 0.8 + 0.004f * oscillate 2.73 2.0
                let danceTurn = dance * oscillate 2.8 0.
                let danceFollow = dance * oscillate 2.8 0.3
                let wristWave = wave * sin (elapsed * 8.f)

                let blend a b = a * awake + b * sleep

                let shoulder side phase =
                    side
                    * (blend (0.016f * breath phase) (-0.026f + 0.026f * sleepBreath phase)
                       + 0.025f * inhale)

                bone h.LeftShoulder (blend 0.f 0.025f) 0.f (shoulder -1.f -0.17)
                bone h.RightShoulder (blend 0.f 0.032f) 0.f (shoulder 1.f -0.32)

                bone
                    h.LeftUpperArm
                    (blend (0.025f + 0.025f * oscillate 0.8 0.) 0.06f)
                    (blend (0.018f * breath -0.26) 0.035f)
                    (blend (-0.76f + 0.04f * sway) -0.81f + 0.18f * danceTurn + leftRoll)

                bone
                    h.RightUpperArm
                    (blend (0.015f + 0.02f * oscillate 0.8 0.5) 0.045f - 0.12f * wave)
                    (blend (-0.016f * breath -0.4) -0.024f - 0.18f * wave)
                    (blend (0.8f + 0.03f * sway) 0.82f - 0.92f * wave - 0.35f * danceTurn + rightRoll)

                bone h.LeftLowerArm (blend (-0.12f - 0.018f * breath -0.35) -0.20f) 0.f -0.08f

                bone
                    h.RightLowerArm
                    (blend (-0.09f - 0.015f * breath -0.48) -0.17f - 0.32f * wave)
                    (-0.22f * wave)
                    (0.08f - 1.12f * wave)

                bone h.LeftHand (blend (0.012f * breath -0.48) 0.025f) 0.f (blend (-0.012f * sway) -0.02f)

                bone
                    h.RightHand
                    (blend (-0.012f * breath -0.61) 0.022f)
                    (0.32f * wristWave)
                    (blend (0.014f * sway) 0.018f + 0.18f * wristWave)

                bone h.Hips 0.f (-0.016f * sway * awake - 0.05f * danceTurn) (-0.009f * sway * awake)

                bone
                    h.Spine
                    (blend (0.022f * breath 0.) (0.056f - 0.024f * sleepBreath 0.) - 0.034f * inhale)
                    (blend (0.022f * sway) (0.006f * sleepSway) + 0.12f * danceTurn)
                    (blend (0.014f * sway) (0.008f * sleepSway) + 0.06f * danceTurn)

                bone
                    chest
                    (blend (0.013f * breath -0.14) (0.039f - 0.018f * sleepBreath -0.16)
                     - 0.025f * inhale)
                    (-0.006f * sway * awake + 0.04f * danceFollow)
                    (blend (0.009f * sway) (0.005f * sleepSway) + 0.03f * danceFollow)

                let headSleep =
                    if wakeBurst > 0.f then
                        wakeBurst * (1.f - ease ((presenceElapsed - 0.1f) / 0.95f))
                    else
                        sleep

                let headBlend a b = a * (1.f - headSleep) + b * headSleep

                bone
                    h.Neck
                    (headBlend (0.012f * oscillate 0.9 0. - state.Gaze.Y * 0.1f) (0.10f + 0.014f * sleepBreath -0.4)
                     + 0.12f * nod * sin (elapsed * 7.f))
                    (headBlend (state.Gaze.X * 0.14f + 0.008f * sway) 0.016f)
                    (headBlend (-0.009f * sway) -0.044f - 0.014f * welcomeTilt)

                bone
                    h.Head
                    (headBlend (-0.009f * breath -0.25) (0.13f + 0.009f * sleepBreath -0.6))
                    (headBlend (state.Gaze.X * 0.08f) -0.018f)
                    (headBlend (0.014f * sway) -0.071f + 0.035f * wave - 0.027f * welcomeTilt)

                let gaze i =
                    let pitch = -state.Gaze.Y * 0.09f - microGazeY
                    let yaw = state.Gaze.X * 0.1f + microGazeX

                    let vertical =
                        if pitch < 0.f then
                            ranges.VerticalUp
                        else
                            ranges.VerticalDown

                    let horizontal =
                        if (i = h.LeftEye) = (yaw > 0.f) then
                            ranges.HorizontalInner
                        else
                            ranges.HorizontalOuter

                    let angle range input =
                        match range with
                        | None -> input
                        | Some _ -> mapped range input 0.f * (MathF.PI / 180.f)

                    bone i (angle vertical pitch * awake) (angle horizontal yaw * awake) 0.f

                match rig.Bindings.Gaze with
                | GazeMode.Bone when h.BothEyes >= 0 -> gaze h.BothEyes
                | GazeMode.Bone ->
                    gaze h.LeftEye
                    gaze h.RightEye
                | GazeMode.Expression -> ()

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

            let idleBlink = max primaryBlink doubleBlink

            let lidSleep =
                if wakeBurst > 0.f then
                    wakeBurst * (1.f - ease ((presenceElapsed - 0.18f) / 0.52f))
                else
                    sleep

            let lidBase = max lidSleep (0.28f * fatigue)

            let blink =
                max (lidBase + (1.f - lidBase) * idleBlink) (0.72f * wakePulse 0.88f 0.95f 1.06f)

            if e.Blink >= 0 then
                morph e.Blink blink
            else
                morph e.BlinkLeft blink
                morph e.BlinkRight blink

            if rig.Bindings.Gaze = GazeMode.Expression && not vmdDrivesBones then
                let gaze = state.Gaze * awake
                let x = mapped ranges.HorizontalOuter (gaze.X * 0.1f) gaze.X

                let y =
                    mapped
                        (if gaze.Y > 0.f then
                             ranges.VerticalUp
                         else
                             ranges.VerticalDown)
                        (gaze.Y * 0.09f)
                        gaze.Y

                morph e.LookLeft (-x)
                morph e.LookRight x
                morph e.LookUp y
                morph e.LookDown (-y)

            let wakeWarmth =
                if state.Expression = Expression.Neutral then
                    0.18f * wakePulse 0.22f 0.64f wakeEnd
                else
                    0.f

            // The MMD "笑い" morph closes the eyes. Use "にこり" for procedural smiles.
            let grin =
                if state.Expression = Expression.Happy then
                    0.75f
                else
                    max wakeWarmth (0.4f * nod)

            Array.Clear expressionTargets

            let target i weight =
                if i >= 0 then
                    expressionTargets[i] <- weight

            target e.Happy grin

            match state.Expression with
            | Expression.Neutral -> target e.Relaxed (0.25f * sleep + (if e.Happy < 0 then wakeWarmth else 0.f))
            | Expression.Happy -> target e.HappyMouth 0.35f
            | Expression.Surprise ->
                target e.Surprise 0.8f
                target e.MouthO 0.45f
            | Expression.Shy ->
                target e.Sad 0.5f
                target e.Relaxed 0.3f
                target e.Shy 0.75f
                target e.ShyMouth 0.2f
            | Expression.Troubled ->
                target e.Sad 0.65f
                target e.Relaxed 0.15f

            for i = 0 to expressionWeights.Length - 1 do
                expressionWeights[i] <-
                    if alpha = 1.f then
                        expressionTargets[i]
                    else
                        expressionWeights[i] + (expressionTargets[i] - expressionWeights[i]) * alpha
                // Troubled must never inherit a lingering blush from Shy.
                if i = e.Shy && state.Expression = Expression.Troubled then
                    expressionWeights[i] <- 0.f

                let eyelid =
                    if i = e.Surprise || (i = e.Relaxed && state.Expression <> Expression.Neutral) then
                        1.f - blink
                    else
                        1.f

                let mouth = i = e.HappyMouth || i = e.MouthO || i = e.ShyMouth

                if not (mouth && speaking) then
                    morph i (expressionWeights[i] * eyelid)

            if speaking then
                let envA = max 0.f (oscillate 11.7 0.0)
                let envI = max 0.f (oscillate 7.9 1.3)
                let envU = max 0.f (oscillate 5.3 2.4)
                let envE = max 0.f (oscillate 9.1 0.7)
                morph e.MouthA (0.08f + 0.40f * envA)
                morph e.MouthI (0.18f * envI)
                morph e.MouthU (0.14f * envU)
                morph e.MouthE (0.12f * envE)

            if rig.Bindings.ExpressionRules.Length > 0 then
                let look = applyExpressionRules ()

                if look < 1.f && not vmdDrivesBones && rig.Bindings.Gaze = GazeMode.Bone then
                    let damp i =
                        if i >= 0 then
                            rotations[i] <- Quaternion.Slerp(Quaternion.Identity, rotations[i], look)

                    if h.BothEyes >= 0 then
                        damp h.BothEyes
                    else
                        damp h.LeftEye
                        damp h.RightEye

            expandGroupMorphs ()

            if hasBoneMorphs then
                for m in 0 .. morphs.Length - 1 do
                    let w = weights[m]

                    if w > 0.f && (Morph.bones morphs[m]).Length > 0 then
                        for bo in (Morph.bones morphs[m]) do
                            translations[bo.Bone] <- translations[bo.Bone] + bo.Translation * w

                            let scaledRot = scaleRotation bo.Rotation w
                            rotations[bo.Bone] <- Quaternion.Normalize(rotations[bo.Bone] * scaledRot)

            updateForwardKinematics ()

            if hasGrantsOrIk then
                for idx = 0 to deformOrder.Length - 1 do
                    let i = deformOrder[idx]
                    let b = bones[i]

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

            if constrained then
                applyConstraints ()

            struct (locals, world, skin)

        new(model: Model, ?motion: SecondaryMotion.Source, ?vmd: Vmd.Clip) =
            Evaluator(RuntimeRig.ofModel model, ?motion = motion, ?vmd = vmd)

        member _.Reset() =
            dampingTime <- None
            Array.Clear expressionWeights
            smoothedGaze <- Vector2.Zero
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
                result.HeadTransform <- solver.HeadTransform
                result
            | _ ->
                evaluatePrimary state |> ignore
                result.HeadTransform <- palette.Evaluate(world, skin)
                result
