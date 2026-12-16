namespace Galatea.Avatar

open System
open System.Collections.Generic
open System.Numerics
open System.Security.Cryptography
open System.Text.Json
open Glb

module internal SpringMath =
    // Bound inputs in model units before adding radii, applying forces or squaring distances.
    let bounded (value: float32) = abs value <= 1e9f
    let nonnegative value = value >= 0.f && bounded value

    let boundedVector (v: Vector3) =
        bounded v.X && bounded v.Y && bounded v.Z

    let direction fallback (v: Vector3) =
        let largest = max (abs v.X) (max (abs v.Y) (abs v.Z))

        if largest > 0.f then
            Vector3.Normalize(v / largest)
        else
            fallback

module internal VrmModel =
    let private scale = 12.5f

    type private Version =
        | Legacy
        | Modern

    let private mirror version (v: Vector3) =
        match version with
        | Legacy -> Vector3(-v.X, v.Y, v.Z)
        | Modern -> Vector3(v.X, v.Y, -v.Z)

    let private position version v =
        let p = mirror version v * scale
        require (Single.IsFinite(p.LengthSquared())) "Invalid position."
        p

    let private vec2 v = Vector2(vector 2 v)
    let private vec3 v = Vector3(vector 3 v)
    let private vec4 v = Vector4(vector 4 v)

    let private xyz v =
        Vector3(floatProp "x" 0.f v, floatProp "y" 0.f v, floatProp "z" 0.f v)

    let private checkBind (expected: Vector3) (values: float32 array) =
        for i = 0 to 15 do
            let value =
                match i with
                | 12 -> expected.X
                | 13 -> expected.Y
                | 14 -> expected.Z
                | _ -> if i % 5 = 0 then 1.f else 0.f

            require
                (abs (values[i] - value) <= 1e-3f)
                "Unsupported bind rotation/scale or mismatched inverseBindMatrices."

    let private translation node =
        let matrix = prop "matrix" node

        if missing matrix then
            let rotation = optional vec4 "rotation" Vector4.UnitW node
            let s = optional vec3 "scale" Vector3.One node
            require (abs (rotation.Length() - 1.f) <= 1e-3f) "Invalid bind rotation."
            let r = Vector4.Normalize rotation

            require
                (max (max (abs r.X) (abs r.Y)) (abs r.Z) <= 1e-3f
                 && max (max (abs (s.X - 1.f)) (abs (s.Y - 1.f))) (abs (s.Z - 1.f)) <= 1e-3f)
                "Unsupported non-identity bind rotation or scale."

            optional vec3 "translation" Vector3.Zero node
        else
            for key in [ "rotation"; "translation"; "scale" ] do
                require (missing (prop key node)) "Cannot mix node matrix and TRS."

            let m = vector 16 matrix
            let t = Vector3(m[12], m[13], m[14])
            checkBind t m
            t

    let private quaternion v =
        let q = vec4 v
        require (abs (q.Length() - 1.f) <= 1e-3f) "Invalid rotation quaternion."
        Quaternion.Normalize(Quaternion(-q.X, -q.Y, q.Z, q.W))

    // glTF column-major storage becomes row-major here. Conjugating by the
    // uniform scale and Z reflection cancels the scale on the linear block.
    let private matrix (a: float32 array) =
        require (a[3] = 0.f && a[7] = 0.f && a[11] = 0.f && a[15] = 1.f) "Expected an affine matrix."

        Matrix4x4(
            a[0],
            a[1],
            -a[2],
            0.f,
            a[4],
            a[5],
            -a[6],
            0.f,
            -a[8],
            -a[9],
            a[10],
            0.f,
            scale * a[12],
            scale * a[13],
            -scale * a[14],
            1.f
        )

    let private inverse (m: Matrix4x4) =
        let ok, inv = Matrix4x4.Invert m

        let finite (a: Matrix4x4) =
            let mutable valid = true

            for i = 0 to 3 do
                for j = 0 to 3 do
                    valid <- valid && Single.IsFinite a[i, j]

            valid

        require (ok && finite m && finite inv) "Invalid or singular affine transform."
        inv

    let private localTransform node =
        let value = prop "matrix" node

        let t, r, s, local =
            if missing value then
                let t = position Modern (optional vec3 "translation" Vector3.Zero node)
                let r = optional quaternion "rotation" Quaternion.Identity node
                let s = optional vec3 "scale" Vector3.One node

                t,
                r,
                s,
                Matrix4x4.CreateScale(s)
                * Matrix4x4.CreateFromQuaternion(r)
                * Matrix4x4.CreateTranslation(t)
            else
                for key in [ "rotation"; "translation"; "scale" ] do
                    require (missing (prop key node)) "Cannot mix node matrix and TRS."

                let m = matrix (vector 16 value)
                let ok, s, q, t = Matrix4x4.Decompose m
                require (ok && abs (q.Length() - 1.f) < 1e-4f) "Invalid node matrix."
                let r = Quaternion.Normalize q
                let trs = Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r)

                for i = 0 to 2 do
                    for j = 0 to 2 do
                        require (abs (trs[i, j] - m[i, j]) <= 1e-5f * abs s[i]) "Sheared node matrix."

                t, r, s, m

        require (s.X <> 0.f && s.Y <> 0.f && s.Z <> 0.f) "Zero node scale."
        struct (t, r, s, local)

    let private skeleton version (doc: Document) (nodes: JsonElement array) (humanoid: Dictionary<string, int>) =

        let n = nodes.Length
        let parents = Array.create n -1

        let children =
            Array.init n (fun i ->
                array n "children" nodes[i]
                |> Array.map (fun child ->
                    let j = integer child
                    require (at parents j = -1) "Multiple parents for node."
                    parents[j] <- i
                    j))

        let order = ResizeArray<int>()

        for i = 0 to n - 1 do
            if parents[i] < 0 then
                order.Add i

        let mutable visited = 0

        while visited < order.Count do
            order.AddRange children[order[visited]]
            visited <- visited + 1

        require (visited = n) "Cycle in node hierarchy."

        let mutable jointBudget = 1000000

        let skins =
            array 10000 "skins" doc.Root
            |> Array.map (fun skin ->
                let joints = array n "joints" skin |> Array.map integer
                jointBudget <- jointBudget - joints.Length
                require (joints.Length > 0 && jointBudget >= 0) "Invalid skin joint count."

                for j in joints do
                    at nodes j |> ignore

                let ibm = prop "inverseBindMatrices" skin

                let binds =
                    if missing ibm then
                        None
                    else
                        let a = doc.Accessor (integer ibm) "MAT4"
                        require (a.Kind = 5126 && a.Count = joints.Length) "Mismatched inverseBindMatrices count."
                        Some a

                joints, binds)

        let bone i pos =
            Bone.simple (text "name" $"node{i}" nodes[i]) pos parents[i]

        let rigid = Array.init n id

        match version with
        | Legacy ->
            let world = Array.map translation nodes

            for i in order do
                if parents[i] >= 0 then
                    world[i] <- world[i] + world[parents[i]]

            let bones = world |> Array.mapi (fun i p -> bone i (position Legacy p))

            for joints, binds in skins do
                for i = 0 to joints.Length - 1 do
                    let p = world[joints[i]]

                    match binds with
                    | Some a -> checkBind (-p) (Array.init 16 (fun k -> a.Float(i, k)))
                    | None ->
                        require (p.Length() <= 1e-3f) "Identity inverse bind matrix requires a joint at the origin."

            bones, children, Array.map fst skins, rigid, BindLayout.TranslationOnly, [||]
        | Modern ->
            let t, r, s, local =
                Array.zeroCreate n, Array.zeroCreate n, Array.zeroCreate n, Array.zeroCreate n

            for i = 0 to n - 1 do
                let struct (translation, rotation, size, matrix) = localTransform nodes[i]
                t[i] <- translation
                r[i] <- rotation
                s[i] <- size
                local[i] <- matrix

            let world = Array.copy local
            let rotations = Array.copy r
            let mutable affine = false
            let negative = Array.zeroCreate<bool> n

            for i in order do
                let parent = parents[i]
                negative[i] <- s[i].X < 0.f || s[i].Y < 0.f || s[i].Z < 0.f

                if parent >= 0 then
                    world[i] <- local[i] * world[parent]
                    rotations[i] <- Quaternion.Normalize(rotations[parent] * r[i])
                    negative[i] <- negative[i] || negative[parent]

                let skinned = not (missing (prop "skin" nodes[i]))
                require (not (skinned && negative[i])) "Negative scale on skinned node."

                if
                    s[i] <> Vector3.One
                    || r[i].X <> 0.f
                    || r[i].Y <> 0.f
                    || r[i].Z <> 0.f
                    || (not skinned
                        && not (missing (prop "mesh" nodes[i]))
                        && world[i].Translation <> Vector3.Zero)
                then
                    affine <- true

            for index in humanoid.Values do
                require (not negative[index]) "Negative scale on humanoid."

            let bones = world |> Array.mapi (fun i m -> bone i m.Translation)
            let inverseWorld = Array.map inverse world
            let palette = ResizeArray<SkinSlot>()
            let lookup = Dictionary<SkinSlot, int>()

            let slot node ibm =
                let key = { Node = node; InverseBind = ibm }

                match lookup.TryGetValue key with
                | true, i -> i
                | false, _ ->
                    let i = palette.Count
                    require (i < 1000000) "Too many skin slots."
                    lookup.Add(key, i)
                    palette.Add key
                    i

            let indices =
                skins
                |> Array.map (fun (joints, binds) ->
                    joints
                    |> Array.mapi (fun i node ->
                        require (not negative[node]) "Negative scale on skin joint."

                        let ibm =
                            match binds with
                            | None -> Matrix4x4.Identity
                            | Some a ->
                                let m = matrix (Array.init 16 (fun k -> a.Float(i, k)))
                                require (m.GetDeterminant() > 0.f) "Reflected inverse bind matrix."
                                inverse m |> ignore
                                m

                        if ibm <> Matrix4x4.CreateTranslation(-bones[node].Position) then
                            affine <- true

                        slot node ibm))

            if not affine then
                bones, children, Array.map fst skins, rigid, BindLayout.TranslationOnly, negative
            else
                for i = 0 to n - 1 do
                    if not (missing (prop "mesh" nodes[i])) && missing (prop "skin" nodes[i]) then
                        rigid[i] <- slot i Matrix4x4.Identity

                let bind =
                    {
                        LocalTranslation = t
                        LocalRotation = r
                        LocalScale = s
                        RestLocal = local
                        RestWorld = world
                        InverseRestWorld = inverseWorld
                        RestWorldRotation = rotations
                        Palette = palette.ToArray()
                    }

                bones, children, indices, rigid, BindLayout.Affine bind, negative

    let private springs (bones: Bone array) (children: int array array) animation =
        let node i =
            at children i |> ignore
            i

        // VRM 0.x secondaryAnimation stores Unity vectors, unlike glTF node translations.
        let springVector (v: Vector3) = Vector3(-v.X, v.Y, -v.Z)

        let mutable budget = 1000000

        let colliders =
            array 10000 "colliderGroups" animation
            |> Array.map (fun group ->
                let bone = node (intProp "node" -1 group)

                let items = array 10000 "colliders" group
                budget <- budget - items.Length
                require (budget >= 0) "Too many spring colliders."

                items
                |> Array.map (fun c ->
                    let offset = scale * springVector (xyz (prop "offset" c))
                    require (SpringMath.boundedVector offset) "Invalid collider offset."
                    let radius = scale * floatProp "radius" 0.f c
                    require (SpringMath.nonnegative radius) "Invalid collider radius."

                    {
                        Node = bone
                        Offset = offset
                        Tail = offset
                        Radius = radius
                        IsCapsule = false
                    }))

        let chains = ResizeArray<SpringChain>()
        let claimed = Array.zeroCreate<bool> bones.Length

        for group in array 10000 "boneGroups" animation do
            let groups =
                array 10000 "colliderGroups" group
                |> Array.map (fun g ->
                    let index = integer g
                    at colliders index |> ignore
                    index)
                |> Array.distinct

            let center =
                match intProp "center" -1 group with
                | i when i >= 0 && i < bones.Length -> Some i
                | _ -> None

            let gravity = springVector (optional xyz "gravityDir" (-Vector3.UnitY) group)
            require (SpringMath.boundedVector gravity) "Invalid spring gravity direction."

            let joint =
                {
                    Node = 0
                    HitRadius = scale * floatProp "hitRadius" 0.f group
                    // Both terms contribute a distance per second in the Verlet step.
                    Stiffness = scale * floatProp "stiffiness" (floatProp "stiffness" 1.f group) group
                    GravityPower = scale * floatProp "gravityPower" 0.f group
                    GravityDir = SpringMath.direction Vector3.Zero gravity
                    DragForce = floatProp "dragForce" 0.4f group
                    Limit = SpringLimit.Free
                }

            require (SpringMath.nonnegative joint.HitRadius) "Invalid spring radius."
            require (SpringMath.nonnegative joint.Stiffness) "Invalid spring stiffness."
            require (SpringMath.bounded joint.GravityPower) "Invalid spring gravity."
            require (joint.DragForce >= 0.f && joint.DragForce <= 1.f) "Invalid spring drag."

            let roots = array 10000 "bones" group
            let pending = Stack<int>()

            for i = roots.Length - 1 downto 0 do
                pending.Push(node (integer roots[i]))

            while pending.Count > 0 do
                let mutable index = pending.Pop()
                let path = ResizeArray<SpringJoint>()

                // One rotation per bone. Continue along its first non-coincident child
                // and start sibling branches below the shared, already driven parent.
                while not claimed[index] && children[index].Length > 0 do
                    claimed[index] <- true
                    path.Add { joint with Node = index }
                    let branches = children[index]

                    let next =
                        branches
                        |> Array.tryFind (fun child -> bones[child].Position <> bones[index].Position)
                        |> Option.defaultValue branches[0]

                    for i = branches.Length - 1 downto 0 do
                        if branches[i] <> next then
                            pending.Push branches[i]

                    index <- next

                if path.Count > 0 then
                    path.Add { joint with Node = index }
                    budget <- budget - path.Count - groups.Length
                    require (budget >= 0 && chains.Count < 10000) "Too many spring joints or chains."

                    chains.Add
                        {
                            Center = center
                            ColliderGroups = groups
                            Joints = path.ToArray()
                        }

        {
            Chains = chains.ToArray()
            ColliderGroups = colliders
        }

    let private extension name value = prop name (prop "extensions" value)

    let private springLimit joint =
        let ext = extension "VRMC_springBone_limit" joint

        if missing ext then
            SpringLimit.Free
        else
            let limit = prop "limit" ext

            let angle name maximum shape =
                let a = floatProp name 0.f shape
                require (a >= 0.f) "Invalid spring limit angle."
                min a maximum

            let rotation = optional quaternion "rotation" Quaternion.Identity

            let cone, hinge, sphere =
                prop "cone" limit, prop "hinge" limit, prop "spherical" limit

            match missing cone, missing hinge, missing sphere with
            | false, true, true -> SpringLimit.Cone(angle "angle" MathF.PI cone, rotation cone)
            | true, false, true -> SpringLimit.Hinge(angle "angle" MathF.PI hinge, rotation hinge)
            | true, true, false ->
                SpringLimit.Spherical(
                    angle "pitch" MathF.PI sphere,
                    angle "yaw" (MathF.PI / 2.f) sphere,
                    rotation sphere
                )
            | _ -> invalid "Expected one VRMC_springBone_limit shape."

    let private modernSprings (bones: Bone array) (negative: bool array) extendedRequired animation =
        let node index =
            require (not (at negative index)) "Negative scale on spring node."
            index

        require (text "specVersion" "1.0" animation = "1.0") "Unsupported VRMC_springBone version."
        let mutable budget = 1000000

        let entries key value =
            let items = array 10000 key value
            budget <- budget - items.Length
            require (budget >= 0) "Too many spring entries."
            items

        let offset name shape =
            let v = position Modern (optional vec3 name Vector3.Zero shape)
            require (SpringMath.boundedVector v) "Invalid spring collider offset."
            v

        let colliders =
            entries "colliders" animation
            |> Array.map (fun c ->
                let index = node (intProp "node" -1 c)

                let readShape extended shape =
                    let sphere, capsule, plane =
                        prop "sphere" shape, prop "capsule" shape, prop "plane" shape

                    match missing sphere, missing capsule, missing plane with
                    | true, true, false when extended -> None
                    | true, false, true
                    | false, true, true ->
                        let isCapsule = missing sphere
                        let item = if isCapsule then capsule else sphere

                        if flag "inside" false item then
                            require extended "Inside requires extended collider."
                            None
                        else
                            let start = offset "offset" item
                            let radius = scale * floatProp "radius" 0.f item
                            require (SpringMath.nonnegative radius) "Invalid collider radius."

                            Some
                                {
                                    Node = index
                                    Offset = start
                                    Tail = if isCapsule then offset "tail" item else start
                                    Radius = radius
                                    IsCapsule = isCapsule
                                }
                    | _ -> invalid "Invalid spring collider shape."

                let ext = prop "shape" (extension "VRMC_springBone_extended_collider" c)
                let fallback = prop "shape" c

                let baseCollider =
                    if missing fallback && not (missing ext) then
                        None
                    else
                        readShape false fallback

                if missing ext then
                    baseCollider
                else
                    match readShape true ext with
                    | Some collider -> Some collider
                    | None ->
                        require (not extendedRequired) "Unsupported required inside or plane spring collider."
                        baseCollider)

        let groups =
            entries "colliderGroups" animation
            |> Array.map (fun group -> entries "colliders" group |> Array.choose (integer >> at colliders))

        let claimed = HashSet<int>()

        let chains =
            entries "springs" animation
            |> Array.choose (fun spring ->
                let items = entries "joints" spring

                let center = prop "center" spring
                let centerNode = if missing center then None else Some(node (integer center))

                if items.Length < 2 then
                    for item in items do
                        node (intProp "node" -1 item) |> ignore

                    None
                else
                    let indices = entries "colliderGroups" spring |> Array.map integer |> Array.distinct

                    for i in indices do
                        at groups i |> ignore

                    let joints =
                        items
                        |> Array.mapi (fun i item ->
                            let index = node (intProp "node" -1 item)
                            let tail = i = items.Length - 1
                            require (tail || claimed.Add index) "Repeated spring driver."
                            let gravity = mirror Modern (optional vec3 "gravityDir" (-Vector3.UnitY) item)

                            let joint =
                                {
                                    Node = index
                                    HitRadius = scale * floatProp "hitRadius" 0.f item
                                    Stiffness = scale * floatProp "stiffness" 1.f item
                                    GravityPower = scale * floatProp "gravityPower" 0.f item
                                    GravityDir = SpringMath.direction Vector3.Zero gravity
                                    DragForce = floatProp "dragForce" 0.5f item
                                    Limit = springLimit item
                                }

                            require
                                (SpringMath.nonnegative joint.HitRadius
                                 && SpringMath.nonnegative joint.Stiffness
                                 && SpringMath.nonnegative joint.GravityPower
                                 && SpringMath.boundedVector gravity
                                 && joint.DragForce >= 0.f
                                 && joint.DragForce <= 1.f)
                                "Invalid spring joint."

                            joint)

                    for i = 1 to joints.Length - 1 do
                        require (bones[joints[i].Node].Parent = joints[i - 1].Node) "Invalid spring hierarchy."

                    Some
                        {
                            Center = centerNode
                            ColliderGroups = indices
                            Joints = joints
                        })

        {
            Chains = chains
            ColliderGroups = groups
        }

    // Legacy Unity MToon vectors are sRGB. Native diffuse upload decodes sRGB,
    // whereas the authored shade uniform and outline shader consume linear RGB.
    let private gamma x =
        if x <= 0.0031308f then
            12.92f * x
        else
            1.055f * x ** (1.f / 2.4f) - 0.055f

    let private rgb convert (v: Vector4) =
        Vector3(convert v.X, convert v.Y, convert v.Z)

    let private textureTransform (fallback: Matrix3x2) info =
        let xform = extension "KHR_texture_transform" info
        require (intProp "texCoord" (intProp "texCoord" 0 info) xform = 0) "Only TEXCOORD_0 is supported."

        if missing xform then
            fallback
        else
            let offset = optional vec2 "offset" Vector2.Zero xform
            let size = optional vec2 "scale" Vector2.One xform

            Matrix3x2.CreateScale(size)
            * Matrix3x2.CreateRotation(-floatProp "rotation" 0.f xform)
            * Matrix3x2.CreateTranslation(offset)

    let private materials version (doc: Document) vrm (descriptions: JsonElement array) (matcapTargets: bool array) =
        let properties =
            if version = Legacy then
                array Model.maximumMaterials "materialProperties" vrm
            else
                [||]

        let count = max 1 (max descriptions.Length properties.Length)
        let budget = TextureBudget()
        let images = ResizeArray<TextureImage>()
        let decoded = Dictionary<int, int>()

        let image index =
            if index = -1 then
                -1
            else
                let source = intProp "source" -1 (at doc.Textures index)

                match decoded.TryGetValue source with
                | true, i -> i
                | false, _ ->
                    let i = images.Count
                    images.Add(doc.Image(budget, source))
                    decoded.Add(source, i)
                    i

        let uv = Array.create count Matrix3x2.Identity
        let maskUv = Array.create count Matrix3x2.Identity
        let maskSlots = Array.create count -1
        let retainAlpha = HashSet<int>()

        let parts =
            Array.init count (fun i ->
                let gltf =
                    if i < descriptions.Length then
                        descriptions[i]
                    else
                        JsonElement()

                let p =
                    if i < properties.Length then
                        properties[i]
                    else
                        JsonElement()

                let f, v, t =
                    prop "floatProperties" p, prop "vectorProperties" p, prop "textureProperties" p

                let pbr = prop "pbrMetallicRoughness" gltf
                let info = prop "baseColorTexture" pbr

                let toon =
                    if version = Modern then
                        extension "VRMC_materials_mtoon" gltf
                    else
                        JsonElement()

                require (text "specVersion" "1.0" toon = "1.0") "Unsupported VRMC_materials_mtoon version."
                let st = optional vec4 "_MainTex" (Vector4(0.f, 0.f, 1.f, 1.f)) v

                let unity =
                    Matrix3x2.CreateScale(st.Z, st.W)
                    * Matrix3x2.CreateTranslation(st.X, 1.f - st.W - st.Y)

                uv[i] <- textureTransform unity info

                let fallback = optional vec4 "baseColorFactor" Vector4.One pbr

                if version = Modern then
                    require (Vector4.Clamp(fallback, Vector4.Zero, Vector4.One) = fallback) "Invalid baseColorFactor."

                let color = optional vec4 "_Color" (Vector4(rgb gamma fallback, fallback.W)) v
                let cutoff = floatProp "_Cutoff" (floatProp "alphaCutoff" 0.5f gltf) f
                require (cutoff >= 0.f && cutoff <= 1.f) "Invalid alpha cutoff."

                let mode =
                    match text "alphaMode" "OPAQUE" gltf with
                    | "OPAQUE" -> 0.f
                    | "MASK" -> 1.f
                    | "BLEND" -> 2.f
                    | _ -> invalid "Unknown alphaMode."

                let alpha, queue =
                    match floatProp "_BlendMode" mode f with
                    | 0.f -> AlphaPolicy.Opaque, 2000
                    | 1.f -> AlphaPolicy.Mask cutoff, 2450
                    | 2.f when flag "transparentWithZWrite" false toon -> AlphaPolicy.BlendWithDepth, 2501
                    | 2.f -> AlphaPolicy.Blend, 3000
                    | 3.f -> AlphaPolicy.BlendWithDepth, 2501
                    | _ -> invalid "Unknown _BlendMode."

                let cull =
                    match floatProp "_CullMode" (if flag "doubleSided" false gltf then 0.f else 2.f) f with
                    | 0.f -> CullMode.None
                    | 1.f -> CullMode.Front
                    | 2.f -> CullMode.Back
                    | _ -> invalid "Unknown _CullMode."

                let texture = image (intProp "_MainTex" (intProp "index" -1 info) t)

                let mtoon, edge, sphere =
                    match version with
                    | Legacy ->
                        let width = floatProp "_OutlineWidth" 0.5f f
                        require (width >= 0.f) "Invalid outline width."

                        let outline =
                            match floatProp "_OutlineWidthMode" 0.f f with
                            | 0.f -> OutlineMode.None
                            | 1.f -> OutlineMode.World(width * 0.01f * scale)
                            | 2.f -> OutlineMode.Screen(width * 0.005f)
                            | _ -> invalid "Unknown _OutlineWidthMode."

                        let edge = optional vec4 "_OutlineColor" Vector4.UnitW v
                        let edgeRgb = rgb (fun x -> MToon.linear (Math.Clamp(x, 0.f, 1.f))) edge
                        let shift = floatProp "_ShadeShift" 0.f f
                        let toony = floatProp "_ShadeToony" 0.9f f
                        require (abs shift <= 1.f && toony >= 0.f && toony <= 1.f) "Invalid MToon transition."
                        let halfWidth = (1.f - shift) * (1.f - toony) * 0.5f
                        let renderQueue = intProp "renderQueue" -1 p
                        let sphere = image (intProp "_SphereAdd" -1 t)
                        maskSlots[i] <- intProp "_OutlineWidthTexture" -1 t
                        maskUv[i] <- uv[i]

                        let shadeTexture, shadeColor =
                            if text "shader" "" p = "VRM/MToon" then
                                image (intProp "_ShadeTexture" -1 t),
                                rgb MToon.linear (optional vec4 "_ShadeColor" Vector4.One v)
                            else
                                texture, rgb MToon.linear color

                        let mtoon =
                            {
                                AlphaPolicy = alpha
                                CullMode = cull
                                RenderQueue = if renderQueue = -1 then queue else renderQueue
                                UvTransform = MToon.identityUv
                                ShadeTexture = shadeTexture
                                ShadeColor = shadeColor
                                ShadeShift = -shift - halfWidth
                                ShadeToony = 1.f - halfWidth
                                MatcapFactor = if sphere < 0 then Vector3.Zero else Vector3.One
                                AuthoredCompositing = true
                                Outline = outline
                                OutlineLightingMixFactor =
                                    if floatProp "_OutlineColorMode" 0.f f = 1.f then
                                        1.f
                                    else
                                        0.f
                            }

                        mtoon, Vector4(edgeRgb, edge.W), sphere
                    | Modern ->
                        let offset = intProp "renderQueueOffsetNumber" 0 toon

                        let renderQueue =
                            match alpha with
                            | AlphaPolicy.BlendWithDepth -> queue + Math.Clamp(offset, 0, 9)
                            | AlphaPolicy.Blend -> queue + Math.Clamp(offset, -9, 9)
                            | AlphaPolicy.Mask _
                            | AlphaPolicy.Opaque
                            | AlphaPolicy.Inferred -> queue

                        let width = floatProp "outlineWidthFactor" 0.f toon
                        require (width >= 0.f && Single.IsFinite(width * scale)) "Invalid outline width."

                        let outline =
                            match text "outlineWidthMode" "none" toon with
                            | "none" -> OutlineMode.None
                            | "worldCoordinates" -> OutlineMode.World(width * scale)
                            | "screenCoordinates" -> OutlineMode.Screen width
                            | _ -> invalid "Unknown outlineWidthMode."

                        if outline <> OutlineMode.None then
                            let mask = prop "outlineWidthMultiplyTexture" toon
                            maskSlots[i] <- intProp "index" -1 mask
                            maskUv[i] <- textureTransform Matrix3x2.Identity mask

                        let factor = prop "matcapFactor" toon

                        let tint =
                            if missing factor then
                                Vector3.One
                            elif factor.ValueKind = JsonValueKind.Number then
                                Vector3(number factor)
                            else
                                vec3 factor

                        require (Vector3.Min(tint, Vector3.Zero) = Vector3.Zero) "Negative matcap factor."

                        let sphere =
                            if tint = Vector3.Zero && not matcapTargets[i] then
                                -1
                            else
                                image (intProp "index" -1 (prop "matcapTexture" toon))

                        let color3 name fallback =
                            Vector3.Clamp(optional vec3 name fallback toon, Vector3.Zero, Vector3.One)

                        let edge = Vector4(color3 "outlineColorFactor" Vector3.Zero, 1.f)
                        // Plain glTF uses the same linear albedo on both sides of the ramp.
                        let shadeTexture, shadeColor =
                            if missing toon then
                                texture, rgb id fallback
                            else
                                image (intProp "index" -1 (prop "shadeMultiplyTexture" toon)),
                                color3 "shadeColorFactor" Vector3.One

                        let shift = floatProp "shadingShiftFactor" 0.f toon
                        let toony = floatProp "shadingToonyFactor" 0.9f toon
                        let mix = floatProp "outlineLightingMixFactor" 1.f toon

                        require
                            (abs shift <= 1.f && toony >= 0.f && toony <= 1.f && mix >= 0.f && mix <= 1.f)
                            "Invalid MToon transition or outline lighting."

                        let mtoon =
                            {
                                AlphaPolicy = alpha
                                CullMode = cull
                                RenderQueue = renderQueue
                                UvTransform = MToon.identityUv
                                ShadeTexture = shadeTexture
                                ShadeColor = shadeColor
                                ShadeShift = shift
                                ShadeToony = toony
                                MatcapFactor = if sphere < 0 then Vector3.Zero else tint
                                AuthoredCompositing = true
                                Outline = outline
                                OutlineLightingMixFactor = mix
                            }

                        mtoon, edge, sphere

                if texture >= 0 && alpha <> AlphaPolicy.Opaque then
                    retainAlpha.Add texture |> ignore

                {
                    Name = text "name" (text "name" $"material{i}" gltf) p
                    Diffuse =
                        if alpha = AlphaPolicy.Opaque then
                            Vector4(rgb id color, 1.f)
                        else
                            color
                    Texture = texture
                    Specular = Vector3.Zero
                    Ambient = Vector3.Zero
                    Shininess = 0.f
                    SphereTexture = sphere
                    SphereMode = if sphere >= 0 then 2 else 0
                    ToonTexture = -1
                    First = 0
                    Count = 0
                    Surface = MaterialSurface.AuthoredMToon mtoon
                    DoubleSided = cull = CullMode.None
                    EdgeEnabled =
                        match mtoon.Outline with
                        | OutlineMode.World width
                        | OutlineMode.Screen width -> width > 0.f
                        | OutlineMode.Pmx
                        | OutlineMode.None -> false
                    EdgeSize = 1.f
                    EdgeColor = edge
                })

        let textures, parts =
            Model.prepareTextures budget retainAlpha.Contains (images.ToArray()) parts
        // Reuse the decode cache, but keep mask-only images out of the GPU texture array.
        let masks = Array.map image maskSlots
        parts, textures, uv, masks, maskUv, images

    let private sampleMask version (image: TextureImage) (uv: Vector2) =
        let coord u size =
            let p = (u - floor u) * float32 size - 0.5f
            let i = int (floor p)
            struct ((i + size) % size, (i + 1) % size, p - floor p)

        let struct (x, x1, tx) = coord uv.X image.Width
        let struct (y, y1, ty) = coord uv.Y image.Height

        let channel i j =
            let pixel = image[i, j]
            float32 (if version = Modern then pixel.G else pixel.R)

        let row j =
            (1.f - tx) * channel x j + tx * channel x1 j

        ((1.f - ty) * row y + ty * row y1) / 255.f

    // Group primitives per instance (and thus per skin), excluding only index range and material.
    let private signature (attributes: JsonElement) =
        attributes.EnumerateObject()
        |> Seq.map (fun a -> a.Name, integer a.Value)
        |> Seq.sortBy fst
        |> Seq.toList

    let private properties limit value =
        if missing value then
            [||]
        else
            let entries = ResizeArray<string * JsonElement>()

            for item in value.EnumerateObject() do
                require (entries.Count < limit) "Too many object entries."
                entries.Add(item.Name, item.Value)

            entries.ToArray()

    let private constraints (nodes: JsonElement array) (bones: Bone array) (negative: bool array) =
        let parse dst node =
            let extension = extension "VRMC_node_constraint" node

            if missing extension then
                None
            else
                require (text "specVersion" "1.0" extension = "1.0") "Unsupported VRMC_node_constraint version."
                require (not negative[dst]) "Negative scale on constraint destination."
                let constraintObject = prop "constraint" extension
                let rotation = prop "rotation" constraintObject
                let roll = prop "roll" constraintObject
                let aim = prop "aim" constraintObject

                let kind, item =
                    match missing rotation, missing roll, missing aim with
                    | false, true, true -> ConstraintKind.Rotation, rotation
                    | true, false, true ->
                        let axis =
                            match text "rollAxis" "" roll with
                            | "X" -> Vector3.UnitX
                            | "Y" -> Vector3.UnitY
                            | "Z" -> Vector3.UnitZ
                            | _ -> invalid "Invalid roll axis."

                        ConstraintKind.Roll axis, roll
                    | true, true, false ->
                        let axis =
                            match text "aimAxis" "" aim with
                            | "PositiveX" -> Vector3.UnitX
                            | "NegativeX" -> -Vector3.UnitX
                            | "PositiveY" -> Vector3.UnitY
                            | "NegativeY" -> -Vector3.UnitY
                            | "PositiveZ" -> -Vector3.UnitZ
                            | "NegativeZ" -> Vector3.UnitZ
                            | _ -> invalid "Invalid aim axis."

                        ConstraintKind.Aim axis, aim
                    | _ -> invalid "Expected exactly one node constraint."

                let source = intProp "source" -1 item
                let weight = floatProp "weight" 1.f item
                require (source >= 0 && source < nodes.Length && source <> dst) "Invalid constraint source."
                require (weight >= 0.f && weight <= 1.f) "Invalid constraint weight."

                match kind with
                | ConstraintKind.Aim _ -> require (not negative[source]) "Negative scale on aim source."
                | ConstraintKind.Rotation
                | ConstraintKind.Roll _ -> ()

                Some
                    {
                        Source = source
                        Destination = dst
                        Weight = weight
                        Kind = kind
                    }

        let rules = Array.mapi parse nodes

        if Array.forall Option.isNone rules then
            [||]
        else
            // Schedule local rotations and FK separately. An aim needs both world
            // positions, while copy/roll need only a local rotation. This refreshes
            // even unconstrained descendants exactly once, independent of chain depth.
            let n = nodes.Length
            let after = Array.init (2 * n) (fun _ -> ResizeArray<int>())
            let pending = Array.zeroCreate<int> after.Length

            let depend dst src =
                after[src].Add dst
                pending[dst] <- pending[dst] + 1

            for i = 0 to n - 1 do
                let p = bones[i].Parent
                depend (n + i) i

                if p >= 0 then
                    depend (n + i) (n + p)

                match rules[i] with
                | None -> ()
                | Some c ->
                    match c.Kind with
                    | ConstraintKind.Rotation
                    | ConstraintKind.Roll _ -> depend i c.Source
                    | ConstraintKind.Aim _ ->
                        depend i (n + c.Source)

                        if p >= 0 then
                            depend i (n + p)

            let ready = Queue<int>()

            for i = 0 to pending.Length - 1 do
                if pending[i] = 0 then
                    ready.Enqueue i

            let steps = ResizeArray<ConstraintStep>()

            while ready.Count > 0 do
                let i = ready.Dequeue()

                if i >= n then
                    steps.Add(ConstraintStep.UpdateWorld(i - n))
                else
                    match rules[i] with
                    | Some c -> steps.Add(ConstraintStep.Apply c)
                    | None -> ()

                for j in after[i] do
                    pending[j] <- pending[j] - 1

                    if pending[j] = 0 then
                        ready.Enqueue j

            require (Array.forall ((=) 0) pending) "Cycle in node constraints."
            steps.ToArray()

    let private geometry
        version
        (doc: Document)
        vrm
        (nodes: JsonElement array)
        (bones: Bone array)
        (skins: int array array)
        (rigid: int array)
        layout
        =
        let descriptions = array Model.maximumMaterials "materials" doc.Root
        let meshes = array 10000 "meshes" doc.Root

        let groups =
            match version with
            | Legacy ->
                array Model.maximumMorphs "blendShapeGroups" (prop "blendShapeMaster" vrm)
                |> Array.map (fun group ->
                    let preset = text "presetName" "unknown" group
                    let name = text "name" preset group

                    let key =
                        if String.Equals(preset, "unknown", StringComparison.OrdinalIgnoreCase) then
                            name
                        else
                            preset

                    name, key, group)
            | Modern ->
                let expressions = prop "expressions" vrm

                let named key =
                    properties Model.maximumMorphs (prop key expressions)

                Array.append (named "preset") (named "custom")
                |> Array.map (fun (name, group) -> name, name, group)

        require (groups.Length <= Model.maximumMorphs) "Too many expressions."

        let mutable bindsLeft = Model.maximumMorphEntries

        let readBinds key group =
            let items = array bindsLeft key group
            bindsLeft <- bindsLeft - items.Length
            items

        let materialCount = max 1 descriptions.Length
        let matcapTargets = Array.zeroCreate<bool> materialCount

        let material bind =
            let index = intProp "material" -1 bind
            require (index >= 0 && index < materialCount) "Invalid expression material."
            index

        // Parse each bind once so a zero rest factor can still have an animated matcap.
        let colorBinds =
            groups
            |> Array.map (fun (_, _, group) ->
                if version = Legacy then
                    [||]
                else
                    readBinds "materialColorBinds" group
                    |> Array.choose (fun bind ->
                        let kind =
                            match text "type" "" bind with
                            | "color" -> Some MaterialColorType.Color
                            | "shadeColor" -> Some MaterialColorType.ShadeColor
                            | "matcapColor" -> Some MaterialColorType.MatcapColor
                            | "outlineColor" -> Some MaterialColorType.OutlineColor
                            | "emissionColor"
                            | "rimColor" -> None
                            | _ -> invalid "Invalid material color bind."

                        let target = vec4 (prop "targetValue" bind)
                        require (Single.IsFinite(target.LengthSquared())) "Invalid expression color."
                        let index = material bind

                        if kind = Some MaterialColorType.MatcapColor then
                            matcapTargets[index] <- true

                        kind
                        |> Option.map (fun t ->
                            {
                                Material = index
                                BindType = t
                                TargetValue = target
                            })))

        let parts, textures, transforms, masks, maskUv, maskImages =
            materials version doc vrm descriptions matcapTargets

        let textureBinds =
            groups
            |> Array.map (fun (_, _, group) ->
                if version = Legacy then
                    [||]
                else
                    readBinds "textureTransformBinds" group
                    |> Array.map (fun bind ->
                        let scale = optional vec2 "scale" Vector2.One bind
                        let offset = optional vec2 "offset" Vector2.Zero bind

                        require
                            (Single.IsFinite(scale.LengthSquared() + offset.LengthSquared()))
                            "Invalid expression transform."

                        {
                            Material = material bind
                            Scale = scale
                            Offset = offset
                        }))

        // An expression selects an atlas rectangle in the original UVs. Baking
        // the initial KHR scale/offset into vertices would apply it twice (and
        // cannot be undone for a zero scale). Keep rotated UVs as a shared basis.
        for group in textureBinds do
            for bind in group do
                let i = bind.Material
                let t = transforms[i]

                if t <> Matrix3x2.Identity && t.M12 = 0.f && t.M21 = 0.f then
                    match parts[i].Surface with
                    | MaterialSurface.AuthoredMToon toon ->
                        let uv = Vector4(t.M11, t.M22, t.M31, t.M32)
                        require (Single.IsFinite(uv.LengthSquared())) "Invalid initial expression transform."

                        parts[i] <-
                            { parts[i] with
                                Surface = MaterialSurface.AuthoredMToon { toon with UvTransform = uv }
                            }

                        transforms[i] <- Matrix3x2.Identity
                    | MaterialSurface.PmxInferred -> invalidOp "Expected VRM material."

        let expressionRule morphIndex group colors transforms =
            let mode key =
                match (if version = Legacy then "none" else text key "none" group) with
                | "none" -> ExpressionOverride.None
                | "block" -> ExpressionOverride.Block
                | "blend" -> ExpressionOverride.Blend
                | _ -> invalid "Invalid expression override."

            {
                MorphIndex = morphIndex
                IsBinary = flag "isBinary" false group
                OverrideBlink = mode "overrideBlink"
                OverrideLookAt = mode "overrideLookAt"
                OverrideMouth = mode "overrideMouth"
                MaterialColorBinds = colors
                TextureTransformBinds = transforms
            }

        let bindings =
            groups
            |> Array.map (fun (_, _, group) ->
                let binds =
                    readBinds (if version = Legacy then "binds" else "morphTargetBinds") group

                binds
                |> Array.map (fun bind ->
                    let target = intProp "index" -1 bind
                    require (target >= 0 && target < 10000) "Invalid blend shape target."

                    match version with
                    | Legacy ->
                        let mesh = intProp "mesh" -1 bind
                        at meshes mesh |> ignore
                        struct (mesh, target, floatProp "weight" 0.f bind / 100.f)
                    | Modern ->
                        let node = intProp "node" -1 bind
                        let weight = floatProp "weight" -1.f bind

                        require
                            (weight >= 0.f && weight <= 1.f && not (missing (prop "mesh" (at nodes node))))
                            "Invalid morphTargetBind."

                        struct (node, target, weight)))

        let targets = Dictionary<struct (int * int), ResizeArray<int>>()

        for group in bindings do
            for struct (mesh, target, _) in group do
                let key = struct (mesh, target)

                if not (targets.ContainsKey key) then
                    targets.Add(key, ResizeArray())

        let vertices = ResizeArray<Vertex>()
        let ranges = Array.init parts.Length (fun _ -> ResizeArray<int>())
        let morphs = ResizeArray<Morph>()
        let mutable indicesLeft = Model.maximumIndices
        let mutable entriesLeft = Model.maximumMorphEntries
        let mutable samplesLeft = 64000000L

        let countEntry () =
            entriesLeft <- entriesLeft - 1
            require (entriesLeft >= 0) "Too many retained morph entries."

        let addVertex vertex =
            require (vertices.Count < Model.maximumVertices) "Too many vertices."
            vertices.Add vertex
            vertices.Count - 1

        let positionType (a: Accessor) =
            a.Kind = 5126 || (version = Modern && a.Kind < 5125)

        let floatOrNormalized (a: Accessor) = a.Kind = 5126 || a.Normalized

        let instance node meshIndex =
            let mesh = at meshes meshIndex
            let skin = intProp "skin" -1 nodes[node]
            let joints = if skin = -1 then [||] else at skins skin
            let targetOwner = if version = Legacy then meshIndex else node

            let offset =
                if version = Legacy && skin < 0 then
                    bones[node].Position
                else
                    Vector3.Zero

            let reflected =
                match layout with
                | BindLayout.TranslationOnly -> false
                | BindLayout.Affine bind -> skin < 0 && bind.RestWorld[node].GetDeterminant() < 0.f

            let primitives = array 10000 "primitives" mesh

            let defaults =
                let owner =
                    if missing (prop "weights" nodes[node]) then
                        mesh
                    else
                        nodes[node]

                array 10000 "weights" owner |> Array.map number

            let targetCount = (array 10000 "targets" (at primitives 0)).Length
            require (defaults.Length = 0 || defaults.Length = targetCount) "Mismatched default morph weights."

            let retained =
                ResizeArray<int * float32 * ResizeArray<struct (int * Vector3)> * ResizeArray<struct (int * Vector3)>>()

            for k = 0 to targetCount - 1 do
                let weight = if defaults.Length = 0 then 0.f else defaults[k]
                let key = struct (targetOwner, k)

                if weight <> 0.f || targets.ContainsKey key then
                    require (retained.Count + morphs.Count + groups.Length < Model.maximumMorphs) "Too many morphs."
                    retained.Add(k, weight, ResizeArray(), ResizeArray())

            let batches =
                primitives
                |> Array.groupBy (fun p ->
                    require (intProp "mode" 4 p = 4) "Only triangle primitives are supported."
                    let shape = array 10000 "targets" p
                    require (shape.Length = targetCount) "Primitive target count mismatch."
                    signature (prop "attributes" p), Array.map signature shape)

            for _, batch in batches do
                let attributes = prop "attributes" batch[0]
                let positions = doc.Accessor (integer (prop "POSITION" attributes)) "VEC3"

                require (positionType positions) "Invalid POSITION component type."

                let count = positions.Count
                require (count <= Model.maximumVertices - vertices.Count) "Too many vertices."

                let attribute key shape =
                    let index = prop key attributes

                    if missing index then
                        None
                    else
                        let a = doc.Accessor (integer index) shape
                        require (a.Count = count) "Attribute count mismatch."
                        Some a

                let normals = attribute "NORMAL" "VEC3"
                let uvs = attribute "TEXCOORD_0" "VEC2"
                let jointIds = attribute "JOINTS_0" "VEC4"
                let weights = attribute "WEIGHTS_0" "VEC4"

                require
                    (jointIds.IsSome = weights.IsSome
                     && (skin >= 0) = jointIds.IsSome
                     && missing (prop "JOINTS_1" attributes))
                    "Expected up to four skin influences."

                normals
                |> Option.iter (fun a -> require (floatOrNormalized a) "Invalid NORMAL component type.")

                weights
                |> Option.iter (fun a -> require (floatOrNormalized a) "Invalid WEIGHTS_0 component type.")

                uvs
                |> Option.iter (fun a ->
                    require (floatOrNormalized a || positionType a) "Invalid TEXCOORD_0 component type.")

                let start = vertices.Count
                let baseUV = Array.zeroCreate<Vector2> count
                let original = Array.create count -1
                let variants = Dictionary<struct (int * Matrix3x2 * int * Matrix3x2), int>()
                let copies = Dictionary<int, ResizeArray<int>>()

                let generated =
                    if normals.IsNone then
                        Array.zeroCreate<Vector3> count
                    else
                        [||]

                for i = 0 to count - 1 do
                    let pos = position version (positions.Vec3 i) + offset

                    let normal =
                        match normals with
                        | Some a ->
                            let v = mirror version (a.Vec3 i)

                            require (Single.IsFinite(v.LengthSquared())) "Invalid normal."

                            if v.LengthSquared() > 1e-16f then
                                Vector3.Normalize v
                            else
                                -Vector3.UnitZ
                        | None -> Vector3.Zero

                    match uvs with
                    | Some a -> baseUV[i] <- Vector2(a.Float(i, 0), a.Float(i, 1))
                    | None -> ()

                    let ids, influences =
                        match jointIds, weights with
                        | Some ids, Some w ->
                            require ((ids.Kind = 5121 || ids.Kind = 5123) && not ids.Normalized) "Invalid JOINTS_0."
                            let values = Array.init 4 (fun j -> w.Float(i, j))
                            let total = Array.sum values

                            require
                                (Single.IsFinite total && total > 0.f && Array.forall (fun x -> x >= 0.f) values)
                                "Invalid skin weights."

                            let bones = Array.init 4 (fun j -> at joints (ids.Index(i, j)))

                            for j = 0 to 3 do
                                values[j] <- values[j] / total

                            bones, values
                        | _ -> [| rigid[node] |], [| 1.f |]

                    addVertex
                        {
                            Position = pos
                            Normal = normal
                            UV = baseUV[i]
                            Bones = ids
                            Weights = influences
                            Sdef = None
                            EdgeScale = 1.f
                        }
                    |> ignore

                let variant material i =
                    let first = original[i]
                    let mask = masks[material]
                    let transform = transforms[material]

                    if
                        first >= 0
                        && masks[first] = mask
                        && transforms[first] = transform
                        && maskUv[first] = maskUv[material]
                    then
                        start + i
                    else
                        let key = struct (i, transform, mask, maskUv[material])

                        match variants.TryGetValue key with
                        | true, k -> k
                        | false, _ ->
                            let uv = Vector2.Transform(baseUV[i], transform)
                            require (Single.IsFinite(uv.LengthSquared())) "Invalid transformed UV."

                            let vertex =
                                { vertices[start + i] with
                                    UV = uv
                                    EdgeScale =
                                        if mask < 0 then
                                            1.f
                                        else
                                            let coord = Vector2.Transform(baseUV[i], maskUv[material])
                                            require (Single.IsFinite(coord.LengthSquared())) "Invalid mask UV."
                                            sampleMask version maskImages[mask] coord
                                }

                            if first < 0 then
                                original[i] <- material
                                vertices[start + i] <- vertex
                                start + i
                            else
                                let copy = addVertex vertex
                                variants.Add(key, copy)

                                if not (copies.ContainsKey i) then
                                    copies.Add(i, ResizeArray())

                                copies[i].Add copy
                                copy

                for p in batch do
                    let material = intProp "material" 0 p
                    let range = at ranges material

                    let n, index =
                        if missing (prop "indices" p) then
                            count, id
                        else
                            let a = doc.Accessor (integer (prop "indices" p)) "SCALAR"

                            require
                                ((a.Kind = 5121 || a.Kind = 5123 || a.Kind = 5125)
                                 && not a.Normalized
                                 && a.Stride = a.ElementSize)
                                "Invalid triangle indices."

                            a.Count, fun i -> a.Index(i, 0)

                    require (n > 0 && n % 3 = 0 && n <= indicesLeft) "Invalid triangle index count."
                    indicesLeft <- indicesLeft - n

                    for k in 0..3 .. n - 1 do
                        let a, b, c = index k, index (k + 2), index (k + 1)
                        require (a < count && b < count && c < count) "Triangle index out of bounds."

                        if normals.IsNone then
                            let origin = vertices[start + a].Position

                            let face =
                                Vector3.Cross(
                                    vertices[start + b].Position - origin,
                                    vertices[start + c].Position - origin
                                )

                            generated[a] <- generated[a] + face
                            generated[b] <- generated[b] + face
                            generated[c] <- generated[c] + face

                        range.Add(variant material a)
                        // The generated normal remains in mesh-local space even on mirrored rigid instances.
                        range.Add(variant material (if reflected then c else b))
                        range.Add(variant material (if reflected then b else c))

                let eachCopy i emit =
                    emit (start + i)

                    match copies.TryGetValue i with
                    | true, indices ->
                        for j in indices do
                            emit j
                    | false, _ -> ()

                for i = 0 to generated.Length - 1 do
                    let normal =
                        if generated[i].LengthSquared() > 1e-16f then
                            Vector3.Normalize generated[i]
                        else
                            -Vector3.UnitZ

                    eachCopy i (fun j -> vertices[j] <- { vertices[j] with Normal = normal })

                let shape = array 10000 "targets" batch[0]

                let readDelta k key isNormal (offsets: ResizeArray<struct (int * Vector3)>) =
                    let index = prop key shape[k]

                    if not (missing index) then
                        let a = doc.Accessor (integer index) "VEC3"

                        require
                            (a.Count = count && (if isNormal then floatOrNormalized a else positionType a))
                            "Invalid morph accessor."

                        let sample i =
                            let delta = a.Vec3 i

                            if delta.LengthSquared() > (if isNormal then 1e-10f else 1e-12f) then
                                let d =
                                    if isNormal then
                                        mirror version delta
                                    else
                                        position version delta

                                require (Single.IsFinite(d.LengthSquared())) "Invalid morph delta."

                                eachCopy i (fun j ->
                                    countEntry ()
                                    offsets.Add(struct (j, d)))

                        let samples = if a.Bytes.IsEmpty then a.Sparse.Length else count
                        samplesLeft <- samplesLeft - int64 samples
                        require (samplesLeft >= 0L) "Excessive morph accessor expansion."

                        if a.Bytes.IsEmpty then
                            Array.iter sample a.Sparse
                        else
                            for i = 0 to count - 1 do
                                sample i

                for k, _, offsets, normals in retained do
                    readDelta k "POSITION" false offsets
                    readDelta k "NORMAL" true normals

            let names = array 10000 "targetNames" (prop "extras" mesh)

            for k, weight, offsets, normals in retained do
                match targets.TryGetValue(struct (targetOwner, k)) with
                | true, list -> list.Add morphs.Count
                | false, _ -> ()

                let name =
                    if k < names.Length then
                        stringValue names[k]
                    else
                        $"mesh{meshIndex}.{k}"

                morphs.Add
                    {
                        Name = name
                        Data =
                            if normals.Count = 0 then
                                MorphData.Vertex(offsets.ToArray())
                            else
                                MorphData.VertexNormal(offsets.ToArray(), normals.ToArray())
                        DefaultWeight = weight
                    }

        for i = 0 to nodes.Length - 1 do
            let mesh = prop "mesh" nodes[i]

            if not (missing mesh) then
                instance i (integer mesh)

        require (vertices.Count > 0 && indicesLeft < Model.maximumIndices) "No renderable triangles."
        let indices = Array.zeroCreate<int>(Model.maximumIndices - indicesLeft)
        let mutable first = 0

        for i = 0 to parts.Length - 1 do
            let range = ranges[i]
            range.CopyTo(indices, first)

            parts[i] <-
                { parts[i] with
                    First = first
                    Count = range.Count
                }

            first <- first + range.Count

        let rules = ResizeArray<ExpressionRule>()
        let presets = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

        for i = 0 to groups.Length - 1 do
            let offsets = ResizeArray<struct (int * float32)>()

            for struct (mesh, k, weight) in bindings[i] do
                let references = targets[struct (mesh, k)]
                require (references.Count > 0) "Blend shape references a missing target."

                for m in references do
                    countEntry ()
                    offsets.Add(struct (m, weight))

            let name, key, group = groups[i]
            rules.Add(expressionRule morphs.Count group colorBinds[i] textureBinds[i])
            presets.TryAdd(key, morphs.Count) |> ignore

            morphs.Add
                {
                    Name = name
                    Data = MorphData.Group(offsets.ToArray())
                    DefaultWeight = 0.f
                }

        vertices.ToArray(), indices, parts, textures, morphs.ToArray(), presets, rules.ToArray()

    let private modernPreset =
        function
        | "blink_l" -> "blinkLeft"
        | "blink_r" -> "blinkRight"
        | "joy" -> "happy"
        | "sorrow" -> "sad"
        | "fun" -> "relaxed"
        | "surprise" -> "surprised"
        | "a" -> "aa"
        | "i" -> "ih"
        | "u" -> "ou"
        | "e" -> "ee"
        | "o" -> "oh"
        | key -> key

    let private gazeRanges mode look =
        let defaultScale = if mode = GazeMode.Expression then 1.f else 10.f

        let read key =
            let map = prop key look

            if missing map then
                None
            else
                let input = floatProp "inputMaxValue" 90.f map
                let output = floatProp "outputScale" defaultScale map
                require (input > 0.f && output >= 0.f) "Invalid lookAt range."

                Some
                    {
                        InputMaxValue = input
                        OutputScale = output
                    }

        {
            HorizontalInner = read "rangeMapHorizontalInner"
            HorizontalOuter = read "rangeMapHorizontalOuter"
            VerticalUp = read "rangeMapVerticalUp"
            VerticalDown = read "rangeMapVerticalDown"
        }

    let parse (bytes: byte array) =
        Glb.read bytes (fun root bin ->
            let extensions = prop "extensions" root
            let legacy, modern = prop "VRM" extensions, prop "VRMC_vrm" extensions

            let version, vrm =
                match missing legacy, missing modern with
                | false, true when
                    legacy.ValueKind = JsonValueKind.Object
                    && (text "specVersion" "0.0" legacy).StartsWith("0.", StringComparison.Ordinal)
                    ->
                    Legacy, legacy
                | true, false when modern.ValueKind = JsonValueKind.Object && text "specVersion" "" modern = "1.0" ->
                    Modern, modern
                | _ -> invalid "Expected exactly one VRM 0.x or VRMC_vrm 1.0 extension."

            let mutable extendedRequired = false

            for ext in array 256 "extensionsRequired" root do
                match stringValue ext with
                | "VRM" when version = Legacy -> ()
                | "KHR_texture_transform"
                | "KHR_materials_unlit" -> ()
                | "VRMC_springBone_extended_collider" when version = Modern -> extendedRequired <- true
                | "VRMC_vrm"
                | "VRMC_materials_mtoon"
                | "VRMC_springBone"
                | "VRMC_springBone_limit"
                | "VRMC_node_constraint"
                | "KHR_mesh_quantization" when version = Modern -> ()
                | name -> invalid $"Unsupported required extension: {name}."

            let doc = Glb.document root bin
            let nodes = array Model.maximumBones "nodes" root
            let slots = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            let humanoid = prop "humanoid" vrm

            let add key binding =
                let index = intProp "node" -1 binding
                at nodes index |> ignore
                slots[key] <- index

            match version with
            | Legacy ->
                for binding in array 10000 "humanBones" humanoid do
                    add (text "bone" "" binding) binding
            | Modern ->
                for key, binding in properties 10000 (prop "humanBones" humanoid) do
                    add key binding

            let bones, children, skins, rigid, layout, negative =
                skeleton version doc nodes slots

            let vertices, indices, parts, images, morphs, presets, rules =
                geometry version doc vrm nodes bones skins rigid layout

            let look = prop "lookAt" vrm

            let gaze, secondary =
                match version with
                | Legacy ->
                    let mode =
                        match text "lookAtTypeName" "Bone" (prop "firstPerson" vrm) with
                        | "Bone" -> GazeMode.Bone
                        | "BlendShape" -> GazeMode.Expression
                        | _ -> invalid "Unknown VRM gaze mode."

                    mode, springs bones children (prop "secondaryAnimation" vrm)
                | Modern ->
                    let mode =
                        match text "type" "bone" look with
                        | "bone" -> GazeMode.Bone
                        | "expression" -> GazeMode.Expression
                        | _ -> invalid "Unknown VRM gaze mode."

                    mode, modernSprings bones negative extendedRequired (prop "VRMC_springBone" extensions)

            let resolved =
                RigBindings.resolve
                    (fun key _ -> slots.GetValueOrDefault(key, -1))
                    (fun key _ -> presets.GetValueOrDefault((if version = Modern then modernPreset key else key), -1))
                    gaze
                    secondary

            let rig =
                { resolved with
                    ExpressionRules = rules
                    Constraints =
                        if version = Modern then
                            constraints nodes bones negative
                        else
                            [||]
                    Ranges =
                        if version = Modern then
                            gazeRanges gaze look
                        else
                            resolved.Ranges
                }

            let struct (low, high) = BindLayout.restBounds layout vertices
            let height = high.Y - low.Y
            require (Single.IsFinite height && height > 0.f) "Invalid model height."

            {
                Name = text (if version = Modern then "name" else "title") "VRM" (prop "meta" vrm)
                SourceSha256 = Some(Convert.ToHexString(SHA256.HashData bytes))
                Portrait = PortraitRig.ofHumanoid bones height rig.Humanoid
                Rig = rig
                BindLayout = layout
                Bones = bones
                Height = height
                Vertices = vertices
                Indices = indices
                Materials = parts
                Textures = images
                Morphs = morphs
                RigidBodies = [||]
                Joints = [||]
            })
