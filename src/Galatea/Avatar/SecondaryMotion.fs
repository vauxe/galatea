namespace Galatea.Avatar

open System
open System.Numerics
open System.Text.Json
open System.Collections.Generic
open Galatea

module internal ProfileJson =
    open ResultWorkflow

    let property (name: string) (element: JsonElement) =
        match element.TryGetProperty name with
        | true, value -> Some value
        | false, _ -> None

    let required fieldKind name element =
        property name element |> ofOption ("Missing " + fieldKind + " field: " + name)

    let fields fieldKind objectError allowed (element: JsonElement) =
        result {
            do! check (element.ValueKind = JsonValueKind.Object) objectError

            for field in element.EnumerateObject() do
                do! check (List.contains field.Name allowed) ("Unknown " + fieldKind + " field: " + field.Name)
        }

    let scalar name value =
        StrictJson.trySingle value |> ofOption ("Expected a number for " + name + ".")

    let vector name shapeError (element: JsonElement) =
        result {
            do! check (element.ValueKind = JsonValueKind.Array && element.GetArrayLength() = 3) shapeError
            let! x = scalar name element[0]
            let! y = scalar name element[1]
            let! z = scalar name element[2]
            return Vector3(x, y, z)
        }

    let between minimum maximum value =
        Single.IsFinite value && value >= minimum && value <= maximum

/// Explicit and authored bone springs for secondary motion; independent of lighting and material names.
module SecondaryMotion =
    open ResultWorkflow
    open SpringMath

    [<NoComparison>]
    type Spring =
        {
            Bone: int
            Tip: Vector3
            Stiffness: float32
            Damping: float32
            Gravity: Vector3
            Radius: float32
            MaxAngle: float32
        }

    [<NoComparison>]
    type Collider =
        {
            Bone: int
            Start: Vector3
            End: Vector3
            Radius: float32
        }

    [<NoComparison>]
    type Profile =
        {
            Springs: Spring array
            Colliders: Collider array
            ExplicitJson: bool
        }

    [<NoComparison>]
    type Source =
        | Acceleration of Profile
        | Vrm of SpringRig

        member this.HasSprings =
            match this with
            | Acceleration profile -> profile.Springs.Length > 0
            | Vrm rig -> rig.Chains.Length > 0

    let private boneOrAncestorMatches (bones: Bone array) predicate start =
        let mutable bone = start
        let mutable remaining = bones.Length
        let mutable found = false

        while bone >= 0 && bone < bones.Length && remaining > 0 && not found do
            found <- predicate bone
            bone <- bones[bone].Parent
            remaining <- remaining - 1

        found

    let private isAncestor (bones: Bone array) ancestor candidate =
        boneOrAncestorMatches bones ((=) ancestor) bones[candidate].Parent

    let private finite (v: Vector3) =
        Single.IsFinite v.X && Single.IsFinite v.Y && Single.IsFinite v.Z

    let private tryValidateLimits maxSprings maxColliders allowChains (bones: Bone array) height (profile: Profile) =
        result {
            if not (Single.IsFinite height) || height <= 0.f then
                return! Error "Secondary motion requires positive finite model height."

            if profile.Springs.Length > maxSprings || profile.Colliders.Length > maxColliders then
                return! Error($"Secondary motion permits at most {maxSprings} springs and {maxColliders} capsules.")

            let seen = HashSet<int>()

            let bone i =
                check (i >= 0 && i < bones.Length) "Invalid secondary-motion bone."

            let maxAngleLimit = if allowChains then 1.55f else 1.2f

            for s in profile.Springs do
                do! bone s.Bone

                if not (seen.Add s.Bone) || (not allowChains && bones[s.Bone].RotationSource >= 0) then
                    return! Error "Spring bones must be unique and cannot inherit another bone's rotation."

                if
                    not (finite s.Tip && finite s.Gravity)
                    || s.Tip.Length() < height * 0.0001f
                    || s.Tip.Length() > height
                    || s.Gravity.Length() > height * 20.f
                    || not (ProfileJson.between 0.f 400.f s.Stiffness)
                    || not (ProfileJson.between 0.f 50.f s.Damping)
                    || not (Single.IsFinite s.Radius && s.Radius >= 0.f && s.Radius <= height * 0.2f)
                    || not (Single.IsFinite s.MaxAngle && s.MaxAngle > 0.f && s.MaxAngle <= maxAngleLimit)
                then
                    return! Error "Invalid spring length, force, radius, damping, or angular limit."

            for c in profile.Colliders do
                do! bone c.Bone

                if
                    not (finite c.Start && finite c.End)
                    || c.Start.Length() > height
                    || c.End.Length() > height
                    || not (Single.IsFinite c.Radius && c.Radius > 0.f && c.Radius <= height * 0.5f)
                then
                    return! Error "Invalid secondary-motion capsule."

                let mutable parent = c.Bone
                let mutable depth = 0

                while parent <> -1 do
                    do! bone parent
                    depth <- depth + 1

                    if depth > bones.Length then
                        return! Error "Invalid collision bone hierarchy."

                    if seen.Contains parent then
                        return! Error "Collision capsules must attach to non-simulated bones."

                    parent <- bones[parent].Parent

            return profile
        }

    let private validateLimits maxSprings maxColliders allowChains bones height profile =
        tryValidateLimits maxSprings maxColliders allowChains bones height profile
        |> Result.defaultWith (invalidArg "motion")

    let validate (model: Model) (profile: Profile) =
        validateLimits 64 32 false model.Bones model.Height profile

    /// Converts authored PMX rigid bodies and spring joints into a bounded spring-and-capsule profile.
    let private tryFromPmx (model: Model) =
        if
            model.RigidBodies.Length = 0
            || not (Single.IsFinite model.Height)
            || model.Height <= 0.f
        then
            Ok
                {
                    Springs = [||]
                    Colliders = [||]
                    ExplicitJson = false
                }
        else
            let h = model.Height

            // Build joint lookup keyed by target rigid body B, preferring vertical parent/anchor joints over lateral skirt cross-joints.
            let jointByBody = Dictionary<int, RigidJoint>()
            let jointIsVertical = Dictionary<int, bool>()

            for j in model.Joints do
                if j.BodyB >= 0 && j.BodyB < model.RigidBodies.Length then
                    let rbB = model.RigidBodies[j.BodyB]

                    let isVert =
                        if j.BodyA >= 0 && j.BodyA < model.RigidBodies.Length then
                            let rbA = model.RigidBodies[j.BodyA]
                            rbA.Mode = 0uy || boneOrAncestorMatches model.Bones ((=) rbA.Bone) rbB.Bone
                        else
                            false

                    let shouldTake =
                        match jointIsVertical.TryGetValue j.BodyB with
                        | false, _ -> true
                        | true, prevVert -> isVert && not prevVert

                    if shouldTake then
                        jointByBody[j.BodyB] <- j
                        jointIsVertical[j.BodyB] <- isVert

            // First child lookup to infer bone tip vector and maximum rest-pose vertical drop per bone subtree.
            let firstChild = Array.create model.Bones.Length -1

            let lowestDescendantY =
                Array.init model.Bones.Length (fun i -> model.Bones[i].Position.Y)

            for i in 0 .. model.Bones.Length - 1 do
                let p = model.Bones[i].Parent

                if p >= 0 && p < model.Bones.Length && firstChild[p] = -1 then
                    firstChild[p] <- i

                let y = model.Bones[i].Position.Y
                let mutable anc = p
                let mutable steps = 0

                while anc >= 0 && anc < model.Bones.Length && steps <= model.Bones.Length do
                    if y < lowestDescendantY[anc] then
                        lowestDescendantY[anc] <- y

                    anc <- model.Bones[anc].Parent
                    steps <- steps + 1

            let springs = ResizeArray<Spring>()
            let addedSpringBones = HashSet<int>()

            for bodyIdx in 0 .. model.RigidBodies.Length - 1 do
                let rb = model.RigidBodies[bodyIdx]

                if
                    springs.Count < 256
                    && (rb.Mode = 1uy || rb.Mode = 2uy)
                    && rb.Bone >= 0
                    && rb.Bone < model.Bones.Length
                    && model.Bones[rb.Bone].RotationSource < 0
                    && System.Numerics.BitOperations.PopCount(uint32 rb.CollisionMask) >= 2
                then
                    let jointOpt =
                        match jointByBody.TryGetValue bodyIdx with
                        | true, j -> Some j
                        | _ -> None

                    let jointSpan =
                        match jointOpt with
                        | Some j ->
                            max
                                (abs (j.RotationMax.X - j.RotationMin.X))
                                (max (abs (j.RotationMax.Y - j.RotationMin.Y)) (abs (j.RotationMax.Z - j.RotationMin.Z)))
                            * 0.5f
                        | None -> 0.45f

                    let kAvgOpt =
                        jointOpt
                        |> Option.map (fun j ->
                            (abs j.SpringRotation.X + abs j.SpringRotation.Y + abs j.SpringRotation.Z) / 3.f)

                    let isSpringChainLink =
                        match kAvgOpt with
                        | Some kAvg ->
                            Single.IsFinite jointSpan
                            && jointSpan > 0.f
                            && Single.IsFinite kAvg
                            && kAvg > 0.5f
                        | None -> false

                    // Skip rigid mounting brackets whose 6DOF rotation limits are locked (< ~3 degrees without active spring chain).
                    if
                        (not (Single.IsFinite jointSpan) || jointSpan >= 0.05f || isSpringChainLink)
                        && addedSpringBones.Add rb.Bone
                    then
                        let b = model.Bones[rb.Bone]

                        let rawTip =
                            if b.TailBone >= 0 && b.TailBone < model.Bones.Length then
                                model.Bones[b.TailBone].Position - b.Position
                            elif b.TailOffset.LengthSquared() > 1e-6f then
                                b.TailOffset
                            elif firstChild[rb.Bone] >= 0 then
                                model.Bones[firstChild[rb.Bone]].Position - b.Position
                            elif finite rb.Position && (rb.Position - b.Position).LengthSquared() > 1e-5f then
                                (rb.Position - b.Position) * 2.f
                            else
                                Vector3(0.f, -h * 0.05f, 0.f)

                        let tipLen = Math.Clamp(rawTip.Length(), h * 0.01f, h * 0.45f)

                        let tipDir =
                            if rawTip.LengthSquared() > 1e-8f then
                                Vector3.Normalize rawTip
                            else
                                -Vector3.UnitY

                        let radius =
                            let r =
                                match rb.Shape with
                                | 0uy
                                | 2uy -> rb.Size.X
                                | _ -> min rb.Size.X (min rb.Size.Y rb.Size.Z)

                            if Single.IsFinite r then
                                Math.Clamp(r, h * 0.004f, h * 0.12f)
                            else
                                h * 0.015f

                        let subtreeDrop = b.Position.Y - lowestDescendantY[rb.Bone]
                        let alreadyDraped = tipDir.Y <= -0.35f || subtreeDrop > h * 0.12f

                        let stiffness, maxAngle, gravityMag =
                            match jointOpt with
                            | Some j ->
                                let kAvg =
                                    (abs j.SpringRotation.X + abs j.SpringRotation.Y + abs j.SpringRotation.Z) / 3.f

                                if Single.IsFinite kAvg && kAvg > 0.1f then
                                    if Single.IsFinite jointSpan && jointSpan < 0.05f then
                                        // PmxEditor curved-hair chain links use tiny non-zero limit markers with per-link rotational springs.
                                        let k = Math.Clamp(kAvg * 0.85f, 4.f, 48.f)
                                        let g = if alreadyDraped then k * tipLen * 0.015f else h * 2.8f
                                        k, 0.28f, g
                                    else
                                        let k = Math.Clamp(kAvg * 1.6f, 18.f, 240.f)

                                        let lim =
                                            if Single.IsFinite jointSpan then
                                                Math.Clamp(jointSpan, 0.08f, 1.15f)
                                            else
                                                0.45f

                                        let g = if alreadyDraped then k * tipLen * 0.018f else h * 2.6f
                                        k, lim, g
                                elif abs tipDir.Y < 0.55f then
                                    // Horizontal T-pose hair/ribbon joints with zero spring stiffness hang freely under gravity.
                                    let lim =
                                        if Single.IsFinite jointSpan then
                                            Math.Clamp(jointSpan, 0.08f, 1.48f)
                                        else
                                            1.25f

                                    1.8f, lim, h * 4.8f
                                else
                                    // Already-draped A-line garments and vertical strands retain sculpted rest flare under gentle link-scaled gravity.
                                    let lim =
                                        if Single.IsFinite jointSpan then
                                            Math.Clamp(jointSpan, 0.08f, 1.15f)
                                        else
                                            0.45f

                                    let k = 32.f
                                    k, lim, k * tipLen * 0.018f
                            | None ->
                                let k = 18.f
                                k, 0.45f, (if alreadyDraped then k * tipLen * 0.018f else h * 2.6f)

                        let damping =
                            let d =
                                if Single.IsFinite rb.AngularDamping && Single.IsFinite rb.LinearDamping then
                                    7.f + (rb.AngularDamping + rb.LinearDamping) * 7.f
                                else
                                    12.f

                            Math.Clamp(d, 5.f, 36.f)

                        springs.Add
                            {
                                Bone = rb.Bone
                                Tip = tipDir * tipLen
                                Stiffness = stiffness
                                Damping = damping
                                Gravity = Vector3(0.f, -gravityMag, 0.f)
                                Radius = radius
                                MaxAngle = maxAngle
                            }

            let colliders = ResizeArray<Collider>()
            let excludedGroups = Array.zeroCreate<uint16> model.Bones.Length

            for child in model.RigidBodies do
                if
                    (child.Mode = 1uy || child.Mode = 2uy)
                    && child.Bone >= 0
                    && child.Bone < model.Bones.Length
                then
                    let groups = ~~~child.CollisionMask

                    boneOrAncestorMatches
                        model.Bones
                        (fun bone ->
                            let known = excludedGroups[bone]
                            excludedGroups[bone] <- known ||| groups
                            known &&& groups = groups)
                        model.Bones[child.Bone].Parent
                    |> ignore

            for rb in model.RigidBodies do
                // Exclude group-specific planar Bullet guard walls and internal hair-root anchor bodies masked out by their own child chains.
                let isMaskedHairAnchor =
                    rb.Mode = 0uy
                    && rb.Bone >= 0
                    && rb.Bone < model.Bones.Length
                    && rb.Group < 16uy
                    && (excludedGroups[rb.Bone] &&& (1us <<< int rb.Group)) <> 0us

                let isNonSimulatedCollider =
                    rb.Mode = 0uy
                    || ((rb.Mode = 1uy || rb.Mode = 2uy) && not (addedSpringBones.Contains rb.Bone))

                if
                    isNonSimulatedCollider
                    && not isMaskedHairAnchor
                    && rb.Bone >= 0
                    && rb.Bone < model.Bones.Length
                    && not (boneOrAncestorMatches model.Bones addedSpringBones.Contains rb.Bone)
                    && System.Numerics.BitOperations.PopCount(uint32 rb.CollisionMask) >= 8
                    && finite rb.Position
                    && finite rb.Rotation
                    && finite rb.Size
                then
                    let bPos = model.Bones[rb.Bone].Position
                    let center = rb.Position - bPos

                    if center.Length() <= h * 0.75f then
                        let rot =
                            Quaternion.CreateFromYawPitchRoll(rb.Rotation.Y, rb.Rotation.X, rb.Rotation.Z)

                        let radius, localAxis, halfSpan =
                            match rb.Shape with
                            | 0uy -> rb.Size.X, Vector3.UnitY, 0.f
                            | 2uy -> rb.Size.X, Vector3.UnitY, rb.Size.Y * 0.5f
                            | _ ->
                                let r = min rb.Size.X (min rb.Size.Y rb.Size.Z)

                                if rb.Size.X >= rb.Size.Y && rb.Size.X >= rb.Size.Z then
                                    r, Vector3.UnitX, max 0.f (rb.Size.X - r)
                                elif rb.Size.Y >= rb.Size.Z then
                                    r, Vector3.UnitY, max 0.f (rb.Size.Y - r)
                                else
                                    r, Vector3.UnitZ, max 0.f (rb.Size.Z - r)

                        if
                            Single.IsFinite radius
                            && radius > h * 0.003f
                            && radius <= h * 0.14f
                            && halfSpan <= h * 0.20f
                        then
                            let axis = Vector3.Transform(localAxis, rot) * halfSpan
                            let p0, p1 = center - axis, center + axis

                            if p0.Length() <= h * 0.90f && p1.Length() <= h * 0.90f then
                                colliders.Add
                                    {
                                        Bone = rb.Bone
                                        Start = p0
                                        End = p1
                                        Radius = radius
                                    }

            let selectedColliders =
                colliders
                |> Seq.sortByDescending (fun c -> c.Radius * (1.f + (c.End - c.Start).Length()))
                |> Seq.truncate 96
                |> Seq.toArray

            tryValidateLimits
                256
                96
                true
                model.Bones
                model.Height
                {
                    Springs = springs.ToArray()
                    Colliders = selectedColliders
                    ExplicitJson = false
                }

    [<Struct; NoComparison>]
    type private Segment =
        {
            Joint: SpringJoint
            Axis: Vector3
            Length: float32
        }

    let private validLimit limit =
        let angle a = a >= 0.f && a <= MathF.PI
        let unitRotation (q: Quaternion) = abs (q.LengthSquared() - 1.f) < 1e-4f

        match limit with
        | SpringLimit.Free -> true
        | SpringLimit.Cone(a, q)
        | SpringLimit.Hinge(a, q) -> angle a && unitRotation q
        | SpringLimit.Spherical(p, y, q) -> angle p && y >= 0.f && y <= MathF.PI / 2.f && unitRotation q

    // Validate independently of the animator's parent-first traversal. A caller can
    // also construct a Vrm source directly, so the solver uses this same planner.
    let private tryPlanVerlet layout (bones: Bone array) (rig: SpringRig) =
        result {
            let validNode node = node >= 0 && node < bones.Length

            for group in rig.ColliderGroups do
                for c in group do
                    do!
                        check
                            (validNode c.Node
                             && boundedVector c.Offset
                             && boundedVector c.Tail
                             && nonnegative c.Radius)
                            "Invalid VRM spring collider."

            let claimed = Array.zeroCreate<bool> bones.Length
            let segments = Array.create bones.Length ValueNone
            let owner = Array.create bones.Length -1
            let groups = Array.zeroCreate<SpringCollider array array> rig.Chains.Length
            let mutable budget = 1000000L

            for i in 0 .. rig.Chains.Length - 1 do
                let chain = rig.Chains[i]
                let joints = chain.Joints
                do! check (joints.Length >= 2) "A VRM spring chain requires at least two joints."

                for joint in joints do
                    do!
                        check
                            (validNode joint.Node
                             && nonnegative joint.HitRadius
                             && nonnegative joint.Stiffness
                             && ProfileJson.between 0.f 1.f joint.DragForce
                             && bounded joint.GravityPower
                             && boundedVector joint.GravityDir
                             && validLimit joint.Limit)
                            "Invalid VRM spring joint."

                for j in 0 .. joints.Length - 2 do
                    let joint = joints[j]
                    let node = joint.Node
                    do! check (not claimed[node]) "VRM spring driver bones must be unique."
                    claimed[node] <- true

                    let child = bones[joints[j + 1].Node]
                    let delta = child.Position - bones[node].Position
                    do! check (child.Parent = node && boundedVector delta) "Invalid VRM spring segment."
                    let length = delta.Length()

                    if length > 0.f then
                        owner[node] <- i

                        segments[node] <-
                            ValueSome
                                {
                                    Joint = joint
                                    Axis =
                                        match layout with
                                        | BindLayout.TranslationOnly -> delta / length
                                        | BindLayout.Affine bind ->
                                            Vector3.TransformNormal(delta, bind.InverseRestWorld[node])
                                            |> Vector3.Normalize
                                    Length = length
                                }

                let indices = Array.distinct chain.ColliderGroups

                for index in indices do
                    do! check (index >= 0 && index < rig.ColliderGroups.Length) "Invalid VRM collider group."
                    budget <- budget - int64 rig.ColliderGroups[index].Length * int64 (joints.Length - 1)
                    do! check (budget >= 0L) "Too many VRM spring collision tests."

                groups[i] <- indices |> Array.map (fun index -> rig.ColliderGroups[index])

            return segments, owner, groups
        }

    let private tryFromModel (model: Model) =
        let rig = model.Rig.Springs

        if rig.Chains.Length > 0 || rig.ColliderGroups.Length > 0 then
            tryPlanVerlet model.BindLayout model.Bones rig |> Result.map (fun _ -> Vrm rig)
        else
            tryFromPmx model |> Result.map Acceleration

    let fromModel model =
        tryFromModel model |> Result.defaultWith (invalidArg "motion")

    let private readProfile (model: Model) path =
        result {
            let! json =
                BoundedIO.tryReadUtf8File (128 * 1024) "Motion profile" path
                |> Result.mapError _.Message

            let! root = StrictJson.parseObject "Motion profile" json

            let fields = ProfileJson.fields "motion" "Motion entries must be objects."
            let required = ProfileJson.required "motion"

            do! fields [ "modelSha256"; "springs"; "colliders" ] root
            let! digest = required "modelSha256" root
            let digest = StrictJson.text digest |> Option.defaultValue ""

            do!
                check
                    (digest.Length = 64
                     && Seq.forall Uri.IsHexDigit digest
                     && model.SourceSha256 = Some(digest.ToUpperInvariant()))
                    "The motion profile targets different model bytes."

            let binding entry =
                result {
                    let! bone = required "bone" entry
                    let! index = StrictJson.tryInt32 bone |> ofOption "Motion bone requires an integer."
                    let! name = required "name" entry

                    do!
                        check
                            (index >= 0
                             && index < model.Bones.Length
                             && StrictJson.text name = Some model.Bones[index].Name)
                            "The indexed motion bone does not match the model."

                    return index
                }

            let vector name entry =
                required name entry
                |> Result.bind (ProfileJson.vector name "Motion vectors require three components.")

            let number name entry =
                required name entry |> Result.bind (ProfileJson.scalar name)

            let entries name maximum read =
                result {
                    let! values = required name root

                    do!
                        check
                            (values.ValueKind = JsonValueKind.Array && values.GetArrayLength() <= maximum)
                            "Invalid motion array or entry limit."

                    let! entries = values.EnumerateArray() |> List.ofSeq |> traverse read
                    return List.toArray entries
                }

            let spring entry =
                result {
                    do!
                        fields
                            [
                                "bone"
                                "name"
                                "tip"
                                "stiffness"
                                "damping"
                                "gravity"
                                "radius"
                                "maxAngle"
                            ]
                            entry

                    let! bone = binding entry
                    let! tip = vector "tip" entry
                    let! stiffness = number "stiffness" entry
                    let! damping = number "damping" entry
                    let! gravity = vector "gravity" entry
                    let! radius = number "radius" entry
                    let! maxAngle = number "maxAngle" entry

                    return
                        {
                            Bone = bone
                            Tip = tip
                            Stiffness = stiffness
                            Damping = damping
                            Gravity = gravity
                            Radius = radius
                            MaxAngle = maxAngle
                        }
                }

            let collider entry =
                result {
                    do! fields [ "bone"; "name"; "start"; "end"; "radius" ] entry
                    let! bone = binding entry
                    let! start = vector "start" entry
                    let! finish = vector "end" entry
                    let! radius = number "radius" entry

                    return
                        {
                            Bone = bone
                            Start = start
                            End = finish
                            Radius = radius
                        }
                }

            let! springs = entries "springs" 64 spring
            let! colliders = entries "colliders" 32 collider

            return!
                tryValidateLimits
                    64
                    32
                    false
                    model.Bones
                    model.Height
                    {
                        Springs = springs
                        Colliders = colliders
                        ExplicitJson = true
                    }
        }

    let tryLoad model path =
        if path = "authored" then
            tryFromModel model
        else
            try
                readProfile model path |> Result.map Acceleration
            with :? ArgumentException as failure ->
                Error failure.Message

    let load model path =
        tryLoad model path |> Result.defaultWith (invalidArg "motion")

    let private rotation (a: Vector3) (b: Vector3) =
        let dot = Math.Clamp(Vector3.Dot(a, b), -1.f, 1.f)

        if dot < -0.9999f then
            let axis = if abs a.Y < 0.9f then Vector3.UnitY else Vector3.UnitX
            Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(a, axis)), MathF.PI)
        else
            Quaternion.Normalize(Quaternion(Vector3.Cross(a, b), 1.f + dot))

    /// Closest parameter pair (s in [minS, 1], t in [0, 1]) between segment P(s)=p0+s*(p1-p0) and Q(t)=q0+t*(q1-q0).
    let private closestSegmentParams minS (p0: Vector3) (p1: Vector3) (q0: Vector3) (q1: Vector3) =
        let d1 = p1 - p0
        let d2 = q1 - q0
        let r = p0 - q0
        let a = d1.LengthSquared()
        let e = d2.LengthSquared()
        let f = Vector3.Dot(d2, r)

        if a <= 1e-12f && e <= 1e-12f then
            struct (1.f, 0.f)
        elif a <= 1e-12f then
            struct (1.f, Math.Clamp(f / e, 0.f, 1.f))
        else
            let c = Vector3.Dot(d1, r)

            if e <= 1e-12f then
                struct (Math.Clamp(-c / a, minS, 1.f), 0.f)
            else
                let b = Vector3.Dot(d1, d2)
                let denom = a * e - b * b

                let mutable s =
                    if denom > 1e-12f then
                        Math.Clamp((b * f - c * e) / denom, minS, 1.f)
                    else
                        1.f

                let mutable t = (b * s + f) / e

                if t < 0.f then
                    t <- 0.f
                    s <- Math.Clamp(-c / a, minS, 1.f)
                elif t > 1.f then
                    t <- 1.f
                    s <- Math.Clamp((b - c) / a, minS, 1.f)

                struct (s, t)

    let inline private poseBone (local: Matrix4x4) (world: Matrix4x4 array) parent =
        if parent < 0 then local else local * world[parent]

    let inline private poseSpring (posed: Matrix4x4) (root: Vector3) rest point =
        let restDir = direction -Vector3.UnitY (rest - root)
        let delta = rotation restDir (direction restDir (point - root))

        posed
        * Matrix4x4.CreateTranslation(-root)
        * Matrix4x4.CreateFromQuaternion(delta)
        * Matrix4x4.CreateTranslation(root)

    let private acceleration
        (bones: Bone array)
        height
        (rigidBodies: RigidBody array)
        (joints: RigidJoint array)
        profile
        (order: int array)
        (step: float)
        =
        let profile = validateLimits 256 96 true bones height profile
        let springs = profile.Springs
        let byBone = Array.create bones.Length -1
        let tips = Array.zeroCreate<Vector3> springs.Length
        let previous = Array.zeroCreate<Vector3> springs.Length
        let world = Array.zeroCreate<Matrix4x4> bones.Length

        let capCount = profile.Colliders.Length
        let capA = Array.zeroCreate<Vector3> capCount
        let capB = Array.zeroCreate<Vector3> capCount
        let capMid = Array.zeroCreate<Vector3> capCount
        let capRadius = Array.init capCount (fun ci -> profile.Colliders[ci].Radius)
        let capBoundRadius = Array.zeroCreate<float32> capCount
        let springLengths = springs |> Array.map (fun s -> s.Tip.Length())
        let springCosMax = springs |> Array.map (fun s -> cos s.MaxAngle)
        let springSinMax = springs |> Array.map (fun s -> sin s.MaxAngle)

        let springGroupAndMask =
            if profile.ExplicitJson then
                Array.create springs.Length (struct (0xFFFFus, 0xFFFFus))
            else
                springs
                |> Array.map (fun s ->
                    match
                        rigidBodies
                        |> Array.tryFind (fun rb -> rb.Bone = s.Bone && (rb.Mode = 1uy || rb.Mode = 2uy))
                    with
                    | Some rb when rb.Group < 16uy -> struct (1us <<< int rb.Group, rb.CollisionMask)
                    | _ -> struct (0xFFFFus, 0xFFFFus))

        let colliderGroupAndMask =
            if profile.ExplicitJson then
                Array.create capCount (struct (0xFFFFus, 0xFFFFus))
            else
                profile.Colliders
                |> Array.map (fun c ->
                    let mid = (c.Start + c.End) * 0.5f
                    let bPos = bones[c.Bone].Position
                    let mutable best: RigidBody option = None
                    let mutable bestDist = Single.PositiveInfinity

                    for rb in rigidBodies do
                        if rb.Bone = c.Bone && rb.Group < 16uy then
                            let d = ((rb.Position - bPos) - mid).LengthSquared()

                            if d < bestDist then
                                bestDist <- d
                                best <- Some rb

                    match best with
                    | Some rb -> struct (1us <<< int rb.Group, rb.CollisionMask)
                    | None -> struct (0xFFFFus, 0xFFFFus))

        springs |> Array.iteri (fun i s -> byBone[s.Bone] <- i)

        let roots = Array.zeroCreate<Vector3> springs.Length
        let rests = Array.zeroCreate<Vector3> springs.Length

        let crossPairs =
            if profile.ExplicitJson then
                [||]
            else
                let seenPairs = HashSet<uint64>()
                let pairs = ResizeArray<struct (int * int)>()

                for j in joints do
                    if
                        pairs.Count < 256
                        && j.BodyA >= 0
                        && j.BodyA < rigidBodies.Length
                        && j.BodyB >= 0
                        && j.BodyB < rigidBodies.Length
                    then
                        let bA = rigidBodies[j.BodyA].Bone
                        let bB = rigidBodies[j.BodyB].Bone

                        if bA >= 0 && bA < byBone.Length && bB >= 0 && bB < byBone.Length then
                            let iA = byBone[bA]
                            let iB = byBone[bB]

                            if
                                iA >= 0
                                && iB >= 0
                                && iA <> iB
                                && not (isAncestor bones bA bB)
                                && not (isAncestor bones bB bA)
                            then
                                let lo = min iA iB
                                let hi = max iA iB
                                let key = (uint64 lo <<< 32) ||| uint64 hi

                                if seenPairs.Add key then
                                    pairs.Add(struct (lo, hi))

                pairs.ToArray()

        let crossRestDist = Array.zeroCreate<float32> crossPairs.Length

        let constrainIdx idx root rest candidate =
            let length = springLengths[idx]
            let cosMax = springCosMax[idx]
            let axis = direction -Vector3.UnitY (rest - root)
            let vector = direction axis (candidate - root)
            let cosine = Math.Clamp(Vector3.Dot(axis, vector), -1.f, 1.f)

            let limited =
                if cosine >= cosMax then
                    vector
                else
                    let reference = if abs axis.Y < 0.9f then Vector3.UnitY else Vector3.UnitX

                    let tangent =
                        direction (Vector3.Normalize(Vector3.Cross(axis, reference))) (vector - axis * cosine)

                    axis * cosMax + tangent * springSinMax[idx]

            root + limited * length

        let apply (localTransforms: Matrix4x4 array) (primaryWorld: Matrix4x4 array) initialize simulate =
            for i = 0 to capCount - 1 do
                let c = profile.Colliders[i]
                let a = Vector3.Transform(c.Start, primaryWorld[c.Bone])
                let b = Vector3.Transform(c.End, primaryWorld[c.Bone])
                capA[i] <- a
                capB[i] <- b
                capMid[i] <- (a + b) * 0.5f
                capBoundRadius[i] <- capRadius[i] + (b - a).Length() * 0.5f

            for idx = 0 to order.Length - 1 do
                let bone = order[idx]
                let posed = poseBone localTransforms[bone] world bones[bone].Parent

                let i = byBone[bone]
                world[bone] <- posed

                if i >= 0 then
                    let s = springs[i]
                    let root = posed.Translation
                    let rest = Vector3.Transform(s.Tip, posed)
                    roots[i] <- root
                    rests[i] <- rest

                    let candidate =
                        if initialize then
                            rest
                        elif simulate then
                            let dt = float32 step

                            tips[i]
                            + (tips[i] - previous[i]) * exp (-s.Damping * dt)
                            + (s.Gravity + (rest - tips[i]) * s.Stiffness) * (dt * dt)
                        else
                            tips[i]

                    let mutable point = constrainIdx i root rest candidate
                    let struct (sBit, sMask) = springGroupAndMask[i]
                    let springHalfReach = springLengths[i] * 0.5f + s.Radius
                    let mutable springMid = (root + point) * 0.5f
                    let mutable pass = 0
                    let mutable hitAny = capCount > 0

                    // Alternating length/cone and segment-to-capsule projections; early-out immediately when contact-free.
                    while pass < 6 && hitAny do
                        hitAny <- false

                        for ci = 0 to capCount - 1 do
                            let struct (cBit, cMask) = colliderGroupAndMask[ci]

                            if (sMask &&& cBit) <> 0us && (cMask &&& sBit) <> 0us then
                                let maxReach = springHalfReach + capBoundRadius[ci]

                                if Vector3.DistanceSquared(springMid, capMid[ci]) < maxReach * maxReach then
                                    let a = capA[ci]
                                    let b = capB[ci]
                                    let separation = capRadius[ci] + s.Radius
                                    let struct (segS, capT) = closestSegmentParams 0.35f root point a b
                                    let segPoint = root + (point - root) * segS
                                    let capPoint = a + (b - a) * capT
                                    let offset = segPoint - capPoint
                                    let distSq = offset.LengthSquared()

                                    if distSq < separation * separation then
                                        let dist = sqrt (max 0.f distSq)
                                        let pushDir = direction (direction Vector3.UnitZ (rest - capPoint)) offset
                                        let penetration = (separation - dist) / max 0.35f segS
                                        point <- point + pushDir * penetration
                                        springMid <- (root + point) * 0.5f
                                        hitAny <- true

                        if hitAny then
                            point <- constrainIdx i root rest point
                            springMid <- (root + point) * 0.5f

                        pass <- pass + 1

                    if not (finite point) then
                        invalidOp "Secondary motion produced a non-finite tip."

                    if initialize then
                        tips[i] <- point
                        previous[i] <- point
                    elif simulate then
                        previous[i] <- tips[i]
                        tips[i] <- point

                    world[bone] <- poseSpring posed root rest point

            // Horizontal skirt/cloth cross-joints (横ジョイント): couple sibling pleat tips with PBD distance bounds.
            if crossPairs.Length > 0 then
                if initialize then
                    for k = 0 to crossPairs.Length - 1 do
                        let struct (iA, iB) = crossPairs[k]
                        crossRestDist[k] <- Vector3.Distance(tips[iA], tips[iB])
                elif simulate then
                    let mutable anyCrossMoved = false

                    for _ = 1 to 2 do
                        for k = 0 to crossPairs.Length - 1 do
                            let d0 = crossRestDist[k]

                            if d0 > 1e-4f then
                                let struct (iA, iB) = crossPairs[k]
                                let diff = tips[iB] - tips[iA]
                                let dist = diff.Length()
                                let target = Math.Clamp(dist, d0 * 0.82f, d0 * 1.10f)

                                if abs (dist - target) > 1e-5f then
                                    let corr = direction Vector3.UnitX diff * ((dist - target) * 0.38f)
                                    tips[iA] <- constrainIdx iA roots[iA] rests[iA] (tips[iA] + corr)
                                    tips[iB] <- constrainIdx iB roots[iB] rests[iB] (tips[iB] - corr)
                                    anyCrossMoved <- true

                    if anyCrossMoved then
                        for idx = 0 to order.Length - 1 do
                            let bone = order[idx]
                            let posed = poseBone localTransforms[bone] world bones[bone].Parent

                            let i = byBone[bone]
                            world[bone] <- posed

                            if i >= 0 then
                                let s = springs[i]
                                let root = posed.Translation
                                let rest = Vector3.Transform(s.Tip, posed)
                                let point = constrainIdx i root rest tips[i]
                                tips[i] <- point

                                world[bone] <- poseSpring posed root rest point

            world

        apply

    [<NoComparison>]
    type private VerletChain =
        {
            Center: int option
            Nodes: int array
            Groups: SpringCollider array array
        }

    let private chainOrder (hierarchyDeps: SortedSet<int> array) (colliderDeps: SortedSet<int> array) =
        let count = hierarchyDeps.Length
        let dependents = Array.init count (fun _ -> ResizeArray<int>())
        let ready = SortedSet<int>()
        let remaining = SortedSet<int>()
        let minimum (indices: SortedSet<int>) = indices.Min

        let isReady i =
            hierarchyDeps[i].Count = 0 && colliderDeps[i].Count = 0

        for i = 0 to count - 1 do
            remaining.Add i |> ignore

            if isReady i then
                ready.Add i |> ignore

            for parent in hierarchyDeps[i] do
                dependents[parent].Add i

            for driver in colliderDeps[i] do
                if not (hierarchyDeps[i].Contains driver) then
                    dependents[driver].Add i

        // Follow skeletal parents first. They form a DAG, so every cycle must
        // include a chain blocked only by colliders. Only those edges may yield.
        let breakCycle () =
            let path = ResizeArray<int>()
            let seen = HashSet<int>()
            let mutable i = minimum remaining

            while seen.Add i do
                path.Add i

                i <-
                    minimum (
                        if hierarchyDeps[i].Count > 0 then
                            hierarchyDeps[i]
                        else
                            colliderDeps[i]
                    )

            let mutable first = count

            for j = path.IndexOf i to path.Count - 1 do
                let candidate = path[j]

                if hierarchyDeps[candidate].Count = 0 then
                    first <- min first candidate

            if first = count then
                invalidOp "Cycle in VRM spring hierarchy."

            first

        Array.init count (fun _ ->
            let i = if ready.Count > 0 then minimum ready else breakCycle ()
            remaining.Remove i |> ignore
            ready.Remove i |> ignore

            for child in dependents[i] do
                hierarchyDeps[child].Remove i |> ignore
                colliderDeps[child].Remove i |> ignore

                if isReady child && remaining.Contains child then
                    ready.Add child |> ignore

            i)

    let private planVerlet layout (bones: Bone array) (rig: SpringRig) (order: int array) =
        let segments, owner, groups =
            tryPlanVerlet layout bones rig |> Result.defaultWith (invalidArg "motion")

        let hierarchyDeps = Array.init rig.Chains.Length (fun _ -> SortedSet<int>())
        let colliderDeps = Array.init rig.Chains.Length (fun _ -> SortedSet<int>())
        let nodes = Array.init rig.Chains.Length (fun _ -> ResizeArray<int>())

        // A passive bone inherits the nearest driven ancestor's owner. Its transform
        // is refreshed in that same chain, before any dependent collider is sampled.
        for node in order do
            let parent = bones[node].Parent
            let above = if parent < 0 then -1 else owner[parent]

            if owner[node] < 0 then
                owner[node] <- above
            elif above >= 0 && above <> owner[node] then
                hierarchyDeps[owner[node]].Add above |> ignore

            if owner[node] >= 0 then
                nodes[owner[node]].Add node

        let plans =
            rig.Chains
            |> Array.mapi (fun i chain ->
                for group in groups[i] do
                    for collider in group do
                        let driver = owner[collider.Node]

                        if driver >= 0 && driver <> i then
                            colliderDeps[i].Add driver |> ignore

                {
                    Center = chain.Center |> Option.filter (fun c -> isAncestor bones c chain.Joints[0].Node)
                    Nodes = nodes[i].ToArray()
                    Groups = groups[i]
                })

        segments, chainOrder hierarchyDeps colliderDeps |> Array.map (fun i -> plans[i])

    // Limit space has +Y along the unbent segment. Remove inherited scale
    // from the other two axes before measuring angles.
    let private limitFrame (segment: Segment) (posed: Matrix4x4) (axis: Vector3) =
        match segment.Joint.Limit with
        | SpringLimit.Free -> Matrix4x4.Identity
        | SpringLimit.Cone(_, q)
        | SpringLimit.Hinge(_, q)
        | SpringLimit.Spherical(_, _, q) ->
            let align =
                if segment.Axis.Y < -0.9999f then
                    Quaternion(1.f, 0.f, 0.f, 0.f)
                else
                    rotation Vector3.UnitY segment.Axis

            let right = Vector3.TransformNormal(Vector3.Transform(Vector3.UnitX, align), posed)
            let z = Vector3.Normalize(Vector3.Cross(right, axis))
            let x = Vector3.Cross(axis, z)

            Matrix4x4.CreateFromQuaternion(q)
            * Matrix4x4(x.X, x.Y, x.Z, 0.f, axis.X, axis.Y, axis.Z, 0.f, z.X, z.Y, z.Z, 0.f, 0.f, 0.f, 0.f, 1.f)

    let private constrainLimit limit frame (v: Vector3) =
        let d = Vector3.TransformNormal(v, Matrix4x4.Transpose frame)
        let pitch = if d.Y < 0.f && d.Z = 0.f then -MathF.PI else atan2 d.Z d.Y

        let spherical p y =
            Vector3(sin y, cos y * cos p, cos y * sin p)

        let limited =
            match limit with
            | SpringLimit.Free -> d
            | SpringLimit.Cone(angle, _) ->
                if d.Y >= cos angle then
                    d
                else
                    let tangent = direction (-Vector3.UnitZ) (Vector3(d.X, 0.f, d.Z))
                    Vector3.UnitY * cos angle + tangent * sin angle
            | SpringLimit.Hinge(angle, _) -> spherical (Math.Clamp(pitch, -angle, angle)) 0.f
            | SpringLimit.Spherical(p, y, _) ->
                let yaw = asin (Math.Clamp(d.X, -1.f, 1.f))
                spherical (Math.Clamp(pitch, -p, p)) (Math.Clamp(yaw, -y, y))

        Vector3.TransformNormal(limited, frame)

    let private collide
        (world: Matrix4x4 array)
        (groups: SpringCollider array array)
        (segment: Segment)
        (head: Vector3)
        (axis: Vector3)
        (candidate: Vector3)
        =
        let frame = limitFrame segment world[segment.Joint.Node] axis

        let project point =
            let unit = direction axis (point - head)

            let constrained =
                match segment.Joint.Limit with
                | SpringLimit.Free -> unit
                | SpringLimit.Cone _
                | SpringLimit.Hinge _
                | SpringLimit.Spherical _ -> constrainLimit segment.Joint.Limit frame unit

            head + constrained * segment.Length

        let mutable point = project candidate
        let mutable hit = groups.Length > 0
        let mutable pass = 0

        while hit && pass < 3 do
            hit <- false
            pass <- pass + 1

            for group in groups do
                for collider in group do
                    let transform = world[collider.Node]
                    let start = Vector3.Transform(collider.Offset, transform)

                    let closest =
                        if collider.IsCapsule then
                            let span = Vector3.Transform(collider.Tail, transform) - start
                            let lengthSq = span.LengthSquared()

                            if lengthSq > 1e-12f then
                                start + span * Math.Clamp(Vector3.Dot(point - start, span) / lengthSq, 0.f, 1.f)
                            else
                                start
                        else
                            start

                    let offset = point - closest
                    let radius = collider.Radius + segment.Joint.HitRadius

                    if offset.LengthSquared() < radius * radius then
                        let fallback = if abs axis.Y < 0.9f then Vector3.UnitY else Vector3.UnitX
                        point <- project (closest + direction fallback offset * radius)
                        hit <- true

        point

    let private verlet layout (bones: Bone array) rig order (dt: float32) =
        let segments, chains = planVerlet layout bones rig order
        let tips = Array.zeroCreate<Vector3> bones.Length
        let previous = Array.zeroCreate<Vector3> bones.Length
        let world = Array.zeroCreate<Matrix4x4> bones.Length

        let apply (locals: Matrix4x4 array) (primaryWorld: Matrix4x4 array) initialize simulate =
            // Animator has already run parent-first FK for this exact fixed step.
            // Each chain owns its passive descendants and visits them parent-first.
            Array.Copy(primaryWorld, world, world.Length)

            for chain in chains do
                let mutable center = Matrix4x4.Identity
                let mutable inverse = Matrix4x4.Identity

                match chain.Center with
                | Some node ->
                    center <- world[node]

                    if not (Matrix4x4.Invert(center, &inverse)) then
                        invalidOp "Invalid VRM spring center transform."
                | None -> ()

                for node in chain.Nodes do
                    let local =
                        match layout with
                        | BindLayout.Affine bind when segments[node].IsSome -> bind.RestLocal[node]
                        | BindLayout.Affine _
                        | BindLayout.TranslationOnly -> locals[node]

                    let posed = poseBone local world bones[node].Parent
                    world[node] <- posed

                    match segments[node] with
                    | ValueNone -> ()
                    | ValueSome segment ->
                        let joint = segment.Joint
                        let head = posed.Translation
                        let axis = Vector3.Normalize(Vector3.TransformNormal(segment.Axis, posed))
                        let rest = head + axis * segment.Length

                        let point =
                            if initialize then
                                let tip = Vector3.Transform(rest, inverse)
                                tips[node] <- tip
                                previous[node] <- tip
                                rest
                            elif simulate then
                                // Transport both samples with the center. Forces and contacts
                                // can then be evaluated directly in world space.
                                let inertia = (tips[node] - previous[node]) * (1.f - joint.DragForce)
                                let stiff = axis * (dt * joint.Stiffness)
                                let gravity = joint.GravityDir * (dt * joint.GravityPower)
                                let next = Vector3.Transform(tips[node] + inertia, center) + stiff + gravity
                                let point = collide world chain.Groups segment head axis next
                                previous[node] <- tips[node]
                                tips[node] <- Vector3.Transform(point, inverse)
                                point
                            else
                                Vector3.Transform(tips[node], center)

                        if not (finite point && finite tips[node]) then
                            invalidOp "VRM secondary motion produced a non-finite tip."

                        if not initialize then
                            world[node] <- poseSpring posed head rest point

            world

        apply

    /// One animator owns the solver. Time is in seconds; all lengths use model units.
    type Solver internal (rig: RuntimeRig, source: Source, order: int array, palette: Skinning.Palette) =
        let step, apply =
            match source with
            | Acceleration profile ->
                let step = 1. / 120.
                step, acceleration rig.Bones rig.Height rig.RigidBodies rig.Joints profile order step
            | Vrm springs ->
                let step = 1. / 60.
                step, verlet rig.BindLayout rig.Bones springs order (float32 step)

        let mutable headTransform = Matrix4x4.Identity
        let maxSteps = int (0.25 / step)
        let mutable tick: float option = None
        let mutable lastTime = 0.

        new(model: Model, source: Source, order: int array) =
            let rig = RuntimeRig.ofModel model
            Solver(rig, source, order, Skinning.Palette rig)

        member internal _.HeadTransform = headTransform
        member _.HasSprings = source.HasSprings
        member _.Reset() = tick <- None

        member _.Evaluate
            (state: SceneState, primary: SceneState -> struct (Matrix4x4 array * Matrix4x4 array * Matrix4x4 array))
            =
            if not (Double.IsFinite state.Time) then
                invalidArg "state" "Secondary-motion time must be finite."

            if not source.HasSprings then
                primary state |> ignore
            else
                let mutable finalWorld = Array.empty
                let mutable output = Array.empty

                let runStep s init sim =
                    let struct (locals, baseWorld, skin) = primary s
                    finalWorld <- apply locals baseWorld init sim
                    output <- skin

                match tick with
                | None ->
                    runStep state true false
                    tick <- Some state.Time
                | Some _ when state.Time < lastTime || state.Time - lastTime > 0.25 ->
                    runStep state true false
                    tick <- Some state.Time
                | Some previousTick ->
                    let count = min maxSteps (int (floor ((state.Time - previousTick + 1e-9) / step)))

                    for i = 1 to count do
                        let time = previousTick + float i * step
                        runStep { state with Time = time } false true

                    let nextTick = previousTick + float count * step
                    tick <- Some nextTick

                    if count = 0 || abs (state.Time - nextTick) > 1e-7 then
                        runStep state false false

                headTransform <- palette.Evaluate(finalWorld, output)
                lastTime <- state.Time
