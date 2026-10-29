namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Text.Json
open System.Collections.Generic

/// Explicit bone springs for secondary motion; independent of lighting and material names.
module SecondaryMotion =
    type Spring =
        { Bone: int
          Tip: Vector3
          Stiffness: float32
          Damping: float32
          Gravity: Vector3
          Radius: float32
          MaxAngle: float32 }

    type Collider =
        { Bone: int
          Start: Vector3
          End: Vector3
          Radius: float32 }

    type Profile =
        { Springs: Spring array
          Colliders: Collider array }

    let private finite (v: Vector3) =
        Single.IsFinite v.X && Single.IsFinite v.Y && Single.IsFinite v.Z

    let validate (model: Model) (profile: Profile) =
        if not (Single.IsFinite model.Height) || model.Height <= 0.f then
            invalidArg "motion" "Secondary motion requires positive finite model height."

        if profile.Springs.Length > 64 || profile.Colliders.Length > 32 then
            invalidArg "motion" "Secondary motion permits at most 64 springs and 32 capsules."

        let seen = HashSet<int>()

        let bone i =
            if i < 0 || i >= model.Bones.Length then
                invalidArg "motion" "Invalid secondary-motion bone."

        for s in profile.Springs do
            bone s.Bone

            if not (seen.Add s.Bone) || model.Bones[s.Bone].RotationSource >= 0 then
                invalidArg "motion" "Spring bones must be unique and cannot inherit another bone's rotation."

            if
                not (finite s.Tip && finite s.Gravity)
                || s.Tip.Length() < model.Height * 0.0001f
                || s.Tip.Length() > model.Height
                || s.Gravity.Length() > model.Height * 20.f
                || not (Single.IsFinite s.Stiffness && s.Stiffness >= 0.f && s.Stiffness <= 400.f)
                || not (Single.IsFinite s.Damping && s.Damping >= 0.f && s.Damping <= 50.f)
                || not (Single.IsFinite s.Radius && s.Radius >= 0.f && s.Radius <= model.Height * 0.2f)
                || not (Single.IsFinite s.MaxAngle && s.MaxAngle > 0.f && s.MaxAngle <= 1.2f)
            then
                invalidArg "motion" "Invalid spring length, force, radius, damping, or angular limit."

        for c in profile.Colliders do
            bone c.Bone

            if
                not (finite c.Start && finite c.End)
                || c.Start.Length() > model.Height
                || c.End.Length() > model.Height
                || not (Single.IsFinite c.Radius && c.Radius > 0.f && c.Radius <= model.Height * 0.5f)
            then
                invalidArg "motion" "Invalid secondary-motion capsule."

            let mutable parent = c.Bone
            let mutable depth = 0

            while parent <> -1 do
                bone parent
                depth <- depth + 1

                if depth > model.Bones.Length then
                    invalidArg "motion" "Invalid collision bone hierarchy."

                if seen.Contains parent then
                    invalidArg "motion" "Collision capsules must attach to non-simulated bones."

                parent <- model.Bones[parent].Parent

        profile

    let load (model: Model) path =
        use stream = File.OpenRead path

        if stream.Length > 128L * 1024L then
            invalidArg "motion" "Motion profiles cannot exceed 128 KiB."

        use document = JsonDocument.Parse stream

        let fields allowed (element: JsonElement) =
            if element.ValueKind <> JsonValueKind.Object then
                invalidArg "motion" "Motion entries must be objects."

            let seen = HashSet<string>()

            for p in element.EnumerateObject() do
                if not (List.contains p.Name allowed) || not (seen.Add p.Name) then
                    invalidArg "motion" ("Unknown or duplicate motion field: " + p.Name)

        let root = document.RootElement
        fields [ "version"; "modelSha256"; "springs"; "colliders" ] root

        if root.GetProperty("version").GetInt32() <> 1 then
            invalidArg "motion" "Unsupported motion profile version."

        let digest =
            root.GetProperty("modelSha256").GetString()
            |> Option.ofObj
            |> Option.defaultValue ""

        if
            digest.Length <> 64
            || not (digest |> Seq.forall Uri.IsHexDigit)
            || model.SourceSha256 <> Some(digest.ToUpperInvariant())
        then
            invalidArg "motion" "The motion profile targets different PMX bytes."

        let binding (e: JsonElement) =
            let i = e.GetProperty("bone").GetInt32()

            if
                i < 0
                || i >= model.Bones.Length
                || e.GetProperty("name").GetString() <> model.Bones[i].Name
            then
                invalidArg "motion" "The indexed motion bone does not match the model."

            i

        let vector name (e: JsonElement) =
            let a =
                e.GetProperty(name: string).EnumerateArray()
                |> Seq.map _.GetSingle()
                |> Seq.toArray

            if a.Length <> 3 then
                invalidArg "motion" "Motion vectors require three components."

            Vector3(a[0], a[1], a[2])

        let number name (e: JsonElement) = e.GetProperty(name: string).GetSingle()

        let array name maximum =
            let a = root.GetProperty(name: string)

            if a.ValueKind <> JsonValueKind.Array || a.GetArrayLength() > maximum then
                invalidArg "motion" "Invalid motion array or entry limit."

            a.EnumerateArray() |> Seq.toArray

        let springs =
            array "springs" 64
            |> Array.map (fun e ->
                fields
                    [ "bone"
                      "name"
                      "tip"
                      "stiffness"
                      "damping"
                      "gravity"
                      "radius"
                      "maxAngle" ]
                    e

                { Bone = binding e
                  Tip = vector "tip" e
                  Stiffness = number "stiffness" e
                  Damping = number "damping" e
                  Gravity = vector "gravity" e
                  Radius = number "radius" e
                  MaxAngle = number "maxAngle" e })

        let colliders =
            array "colliders" 32
            |> Array.map (fun e ->
                fields [ "bone"; "name"; "start"; "end"; "radius" ] e

                { Bone = binding e
                  Start = vector "start" e
                  End = vector "end" e
                  Radius = number "radius" e })

        validate
            model
            { Springs = springs
              Colliders = colliders }

    let private direction fallback (v: Vector3) =
        if v.LengthSquared() > 1e-12f then
            Vector3.Normalize v
        else
            fallback

    let private rotation (a: Vector3) (b: Vector3) =
        let dot = Math.Clamp(Vector3.Dot(a, b), -1.f, 1.f)

        if dot < -0.9999f then
            let axis = if abs a.Y < 0.9f then Vector3.UnitY else Vector3.UnitX
            Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(a, axis)), MathF.PI)
        else
            Quaternion.Normalize(Quaternion(Vector3.Cross(a, b), 1.f + dot))

    /// One animator owns the solver. Time is in seconds; all lengths use model units.
    type Solver(model: Model, profile: Profile, order: int array) =
        let profile = validate model profile
        let springs = profile.Springs
        let byBone = Array.create model.Bones.Length -1
        let tips = Array.zeroCreate<Vector3> springs.Length
        let previous = Array.zeroCreate<Vector3> springs.Length
        let baseWorld = Array.zeroCreate<Matrix4x4> model.Bones.Length
        let world = Array.zeroCreate<Matrix4x4> model.Bones.Length

        let capsules =
            Array.zeroCreate<Vector3 * Vector3 * float32> profile.Colliders.Length

        let mutable tick: float option = None
        let mutable lastTime = 0.
        let step = 1. / 120.
        do springs |> Array.iteri (fun i s -> byBone[s.Bone] <- i)

        let constrain (spring: Spring) root rest candidate =
            let length = spring.Tip.Length()
            let axis = direction -Vector3.UnitY (rest - root)
            let vector = direction axis (candidate - root)
            let cosine = Math.Clamp(Vector3.Dot(axis, vector), -1.f, 1.f)

            let limited =
                if cosine >= cos spring.MaxAngle then
                    vector
                else
                    let reference = if abs axis.Y < 0.9f then Vector3.UnitY else Vector3.UnitX

                    let tangent =
                        direction (Vector3.Normalize(Vector3.Cross(axis, reference))) (vector - axis * cosine)

                    axis * cos spring.MaxAngle + tangent * sin spring.MaxAngle

            root + limited * length

        let apply (skin: Matrix4x4 array) initialize simulate =
            for i in 0 .. model.Bones.Length - 1 do
                baseWorld[i] <- Matrix4x4.CreateTranslation(model.Bones[i].Position) * skin[i]

            for i in 0 .. profile.Colliders.Length - 1 do
                let c = profile.Colliders[i]

                capsules[i] <-
                    Vector3.Transform(c.Start, baseWorld[c.Bone]), Vector3.Transform(c.End, baseWorld[c.Bone]), c.Radius

            for bone in order do
                let parent = model.Bones[bone].Parent

                let posed =
                    if parent < 0 then
                        baseWorld[bone]
                    else
                        let ok, inverse = Matrix4x4.Invert(baseWorld[parent])

                        if not ok then
                            invalidOp "Secondary motion requires invertible bone transforms."

                        baseWorld[bone] * inverse * world[parent]

                let i = byBone[bone]
                world[bone] <- posed

                if i >= 0 then
                    let s = springs[i]
                    let root = posed.Translation
                    let rest = Vector3.Transform(s.Tip, posed)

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

                    let mutable point = constrain s root rest candidate
                    // Alternating length/cone and capsule projections bound collision work.
                    for _ in 1..6 do
                        for a, b, radius in capsules do
                            let segment = b - a

                            let t =
                                Math.Clamp(
                                    Vector3.Dot(point - a, segment) / max 1e-12f (segment.LengthSquared()),
                                    0.f,
                                    1.f
                                )

                            let center = a + segment * t
                            let offset = point - center
                            let separation = radius + s.Radius

                            if offset.LengthSquared() < separation * separation then
                                point <-
                                    center + direction (direction Vector3.UnitZ (rest - center)) offset * separation

                        point <- constrain s root rest point

                    if not (finite point) then
                        invalidOp "Secondary motion produced a non-finite tip."

                    if initialize then
                        tips[i] <- point
                        previous[i] <- point
                    elif simulate then
                        previous[i] <- tips[i]
                        tips[i] <- point

                    let delta =
                        rotation (direction -Vector3.UnitY (rest - root)) (direction -Vector3.UnitY (point - root))

                    world[bone] <-
                        posed
                        * Matrix4x4.CreateTranslation(-root)
                        * Matrix4x4.CreateFromQuaternion(delta)
                        * Matrix4x4.CreateTranslation(root)

                skin[bone] <- Matrix4x4.CreateTranslation(-model.Bones[bone].Position) * world[bone]

        member _.Reset() = tick <- None

        member _.Evaluate(state: SceneState, primary: SceneState -> Matrix4x4 array) =
            if not (Double.IsFinite state.Time) then
                invalidArg "state" "Secondary-motion time must be finite."

            match tick with
            | None ->
                apply (primary state) true false
                tick <- Some state.Time
            | Some _ when state.Time < lastTime || state.Time - lastTime > 0.25 ->
                apply (primary state) true false
                tick <- Some state.Time
            | Some previousTick ->
                let count = min 30 (int (floor ((state.Time - previousTick + 1e-9) / step)))

                for i in 1..count do
                    let time = previousTick + float i * step
                    apply (primary { state with Time = time }) false true

                tick <- Some(previousTick + float count * step)
                apply (primary state) false false

            lastTime <- state.Time
